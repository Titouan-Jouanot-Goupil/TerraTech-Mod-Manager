// One router per tech. Design: docs/routing-design.md.
//
// Items are dumb (0.4.0-dev, player's rule): they only follow the conveyors, moved by the
// game itself. The mod never pushes or steers an item. Instead, a requester PULLS what it
// misses from the stacks directly connected to its input stacks. (0.3.0-dev pushed items
// along its own route map, and some went backwards against the conveyor direction.)
// No item belongs to anyone either (no tags, since 0.3.0-dev).
//
//   requester : a ModuleItemConsume (fabricator, refinery...) with a recipe and missing inputs.
//   pull      : each heartbeat, a requester takes items of a type it misses from any stack
//               connected to one of its input stacks (conveyor, silo, a machine's finished
//               output), up to its missing count. Never from another requester's input stacks.
//   job       : if nothing in reach can cover a need, the nearest machine that can make the item
//               is asked to (MakeRecipeRequest). It then has its own missing inputs and becomes a
//               requester itself: the recursion. A machine with a job only accepts its recipe's inputs.
//
// The one-way route map (distance per demanded type) is now only used by the asks: to count
// what is in reach and to pick the nearest machine. Graph: Stack.connectedNeighbourStacks,
// made one-way with the conveyors' m_InputStacks (m_OutputStacks is always empty in game).

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

public class TechRouter
{
    // ---- tuning
    const float RetrySeconds = 60f;        // a requester asks again after this long without progress
    const float RetrySoonSeconds = 5f;     // ...or after this long when a machine was busy or a job ended
    const float JobGraceSeconds = 5f;      // a machine may take this long to show the requested recipe
    const float GraphRefreshSeconds = 20f; // safety rebuild of the stack graph
    const int ScoreMake = 20;              // extra hops a "machine must make it" counts as

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_InputStacks = typeof(ModuleItemConsume).GetField("m_InputStacks", Any);
    static readonly FieldInfo s_Output = typeof(ModuleItemConsume).GetField("m_Output", Any);
    static readonly FieldInfo s_ConvInputs = typeof(ModuleItemConveyor).GetField("m_InputStacks", Any);

    // Filters stay on a block for the whole game session (no public remove).
    static readonly HashSet<int> s_FilteredHolders = new HashSet<int>();

    enum Kind { Conveyor, Other, Silo, Machine }

    class Node
    {
        public ModuleItemHolder.Stack Stack;
        public ModuleItemHolder Holder;
        public Kind Kind;
        public ModuleItemConsume Machine;
        public bool IsMachineOutput;
        public List<ModuleItemHolder.Stack> Out = new List<ModuleItemHolder.Stack>();
        public List<ModuleItemHolder.Stack> In = new List<ModuleItemHolder.Stack>();
    }

    class Requester
    {
        public ModuleItemConsume Fab;
        public ModuleItemHolder Holder;
        public HashSet<ModuleItemHolder.Stack> Inputs = new HashSet<ModuleItemHolder.Stack>();
        public Dictionary<ItemTypeInfo, int> Missing = new Dictionary<ItemTypeInfo, int>();
        public int MissingTotal;
        public float LastAsk = -1000f;
        public int LastAskNeed;
        public float LastSeen;
        public bool RetrySoon;        // a need was left uncovered (machines busy) or a job ended
        public string LastReport;     // last ask line, so identical repeats are not logged
    }

    class Field   // distance map for one item type
    {
        public Dictionary<ModuleItemHolder.Stack, int> Dist = new Dictionary<ModuleItemHolder.Stack, int>();
        public int Missing;    // total missing over all requesters
        public int Moving;     // items of this type on pass-through stacks inside the map
    }

    class Job
    {
        public ModuleItemConsume Machine;
        public Requester Req;
        public ItemTypeInfo Type;
        public float Since;
        public bool SawRecipe;   // the machine did take the recipe at some point
    }

    readonly FabricatorRoutingMod m_Mod;
    readonly Tank m_Tech;
    readonly Dictionary<ModuleItemHolder.Stack, Node> m_Nodes = new Dictionary<ModuleItemHolder.Stack, Node>();
    readonly Dictionary<int, Requester> m_Reqs = new Dictionary<int, Requester>();
    readonly Dictionary<ItemTypeInfo, Field> m_Fields = new Dictionary<ItemTypeInfo, Field>();
    readonly Dictionary<ModuleItemHolder.Stack, Requester> m_InputOwner = new Dictionary<ModuleItemHolder.Stack, Requester>();
    readonly List<Job> m_Jobs = new List<Job>();
    readonly HashSet<int> m_FrozenMachines = new HashSet<int>();
    int m_GraphSignature = -1;
    float m_LastGraphBuild = -1000f;
    int m_LastHeartbeat = -1;
    int m_Delivered, m_MoveFails, m_RefusedReserved;
    readonly Dictionary<string, int> m_RefusalReasons = new Dictionary<string, int>();
    float m_NextSummary;
    bool m_ShapeLogged;

    // scratch
    readonly Queue<ModuleItemHolder.Stack> m_Queue = new Queue<ModuleItemHolder.Stack>();
    readonly List<int> m_Gone = new List<int>();
    readonly List<Visible> m_Items = new List<Visible>();

    public TechRouter(FabricatorRoutingMod mod, Tank tech)
    {
        m_Mod = mod;
        m_Tech = tech;
    }

    public bool IsValid { get { return m_Tech != null && m_Tech.blockman != null && m_Tech.Holders != null; } }

    public void Shutdown()
    {
        m_Reqs.Clear(); m_Fields.Clear(); m_InputOwner.Clear(); m_Jobs.Clear();
        m_FrozenMachines.Clear(); m_Nodes.Clear();
    }

    // ------------------------------------------------------------------ main loop
    public void Tick(float now)
    {
        if (!IsValid) return;
        int hb = m_Tech.Holders.HeartbeatCount;   // work in step with the game's item passing
        if (hb == m_LastHeartbeat) return;
        m_LastHeartbeat = hb;

        bool graphChanged = RefreshGraph(now);
        RefreshRequesters(now);
        RefreshFields(graphChanged);
        PullItems();
        AskWhereNeeded(now);

        if (now >= m_NextSummary)
        {
            m_NextSummary = now + 30f;
            if (m_Reqs.Count > 0)
            {
                var sb = new StringBuilder();
                sb.Append("tech '").Append(m_Tech.name).Append("': ").Append(m_Reqs.Count).Append(" requester(s), wanted:");
                foreach (KeyValuePair<ItemTypeInfo, Field> kv in m_Fields)
                    sb.Append(' ').Append(kv.Key).Append(" (missing ").Append(kv.Value.Missing).Append(", moving ").Append(kv.Value.Moving)
                      .Append(", map ").Append(kv.Value.Dist.Count).Append(')');
                sb.Append(". Last 30s: pulled ").Append(m_Delivered).Append(", refused pulls ").Append(m_MoveFails);
                if (m_MoveFails > 0)
                {
                    sb.Append(" [");
                    bool first = true;
                    foreach (KeyValuePair<string, int> kv in m_RefusalReasons)
                    {
                        if (!first) sb.Append(", ");
                        sb.Append(kv.Key).Append(" x").Append(kv.Value);
                        first = false;
                    }
                    sb.Append("; reserved by the game: ").Append(m_RefusedReserved).Append(']');
                }
                sb.Append(", machine jobs ").Append(m_Jobs.Count).Append('.');
                m_Mod.Log(sb.ToString());
            }
            m_Delivered = m_MoveFails = m_RefusedReserved = 0;
            m_RefusalReasons.Clear();
        }
    }

    // ------------------------------------------------------------------ graph
    bool RefreshGraph(float now)
    {
        int sig = 17;
        foreach (ModuleItemHolder h in m_Tech.blockman.IterateBlockComponents<ModuleItemHolder>())
            if (h != null) sig = sig * 31 + h.GetInstanceID();
        if (sig == m_GraphSignature && now - m_LastGraphBuild < GraphRefreshSeconds)
            return false;
        m_GraphSignature = sig;
        m_LastGraphBuild = now;
        m_Nodes.Clear();
        foreach (ModuleItemHolder h in m_Tech.blockman.IterateBlockComponents<ModuleItemHolder>())
        {
            if (h == null) continue;
            AddFilters(h);
            ModuleItemConsume machine = h.GetComponent<ModuleItemConsume>();
            Kind kind = machine != null ? Kind.Machine : h.ItemStore != null ? Kind.Silo : h.Conveyor != null ? Kind.Conveyor : Kind.Other;
            ModuleItemHolder.Stack output = machine != null ? OutputStack(machine) : null;
            for (int i = 0; i < h.NumStacks; i++)
            {
                ModuleItemHolder.Stack s = h.GetStack(i);
                if (s == null) continue;
                var n = new Node();
                n.Stack = s; n.Holder = h; n.Kind = kind; n.Machine = machine;
                n.IsMachineOutput = output != null && s == output;
                m_Nodes[s] = n;
            }
        }
        int edges = 0;
        foreach (Node n in m_Nodes.Values)
        {
            ModuleItemHolder.Stack[] nbs = n.Stack.connectedNeighbourStacks;
            if (nbs == null) continue;
            foreach (ModuleItemHolder.Stack nbStack in nbs)
            {
                Node nb;
                if (nbStack == null || !m_Nodes.TryGetValue(nbStack, out nb)) continue;
                if (!CanFlow(n, nb)) continue;
                n.Out.Add(nb.Stack);
                nb.In.Add(n.Stack);
                edges++;
            }
        }
        if (!m_ShapeLogged)
        {
            m_ShapeLogged = true;
            m_Mod.Log("graph: " + m_Nodes.Count + " stacks, " + edges + " one-way connections.");
        }
        return true;
    }

    static List<ModuleItemHolder.Stack> ConvInputs(ModuleItemConveyor c)
    {
        return s_ConvInputs != null && c != null ? s_ConvInputs.GetValue(c) as List<ModuleItemHolder.Stack> : null;
    }

    // Can an item go from `from` to `to`?
    //  - same block: yes;
    //  - into a conveyor that lists where it receives from: only from those stacks;
    //  - out of a conveyor: anywhere except the stacks it receives from;
    //  - otherwise (silo next to a machine, conveyor with an empty list): yes.
    static bool CanFlow(Node from, Node to)
    {
        if (from.Holder == to.Holder) return true;
        List<ModuleItemHolder.Stack> toIns = ConvInputs(to.Holder.Conveyor);
        if (toIns != null && toIns.Count > 0 && !toIns.Contains(from.Stack)) return false;
        List<ModuleItemHolder.Stack> fromIns = ConvInputs(from.Holder.Conveyor);
        if (fromIns != null && fromIns.Contains(to.Stack)) return false;
        return true;
    }

    static void AddFilters(ModuleItemHolder h)
    {
        if (!s_FilteredHolders.Add(h.GetInstanceID())) return;
        // accept filter only: machines with a job take only their recipe's inputs.
        // No release filter since 0.4.0-dev: items follow the conveyors untouched.
        h.SetAcceptFilterCallback(FabricatorRoutingMod.AcceptFilter, true);
    }

    static ModuleItemHolder.Stack OutputStack(ModuleItemConsume m)
    {
        if (s_Output == null) return null;
        ModuleItemHolder.StackHandle h = s_Output.GetValue(m) as ModuleItemHolder.StackHandle;
        return h != null ? h.stack : null;
    }

    static bool IsPassThrough(Node n) { return n.Kind == Kind.Conveyor || n.Kind == Kind.Other; }

    // ------------------------------------------------------------------ requesters and demand
    void RefreshRequesters(float now)
    {
        foreach (ModuleItemConsume fab in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (fab == null || fab.Recipe == null) continue;
            List<ItemTypeInfo> remaining = fab.InputsRemaining;
            if (remaining == null || remaining.Count == 0) continue;
            Requester r;
            if (!m_Reqs.TryGetValue(fab.GetInstanceID(), out r))
            {
                r = new Requester();
                r.Fab = fab;
                ModuleItemHolder.Stack[] inputs = s_InputStacks != null ? s_InputStacks.GetValue(fab) as ModuleItemHolder.Stack[] : null;
                if (inputs != null)
                    foreach (ModuleItemHolder.Stack s in inputs)
                        if (s != null) { r.Inputs.Add(s); if (r.Holder == null) r.Holder = s.myHolder; }
                m_Reqs[fab.GetInstanceID()] = r;
            }
            r.LastSeen = now;

            // missing = remaining inputs minus what already sits in its input stacks
            r.Missing.Clear();
            foreach (ItemTypeInfo t in remaining)
            {
                int c; r.Missing.TryGetValue(t, out c); r.Missing[t] = c + 1;
            }
            foreach (ModuleItemHolder.Stack s in r.Inputs)
                foreach (Visible v in s.items)
                {
                    int c;
                    if (v != null && v.m_ItemType != null && r.Missing.TryGetValue(v.m_ItemType, out c)) r.Missing[v.m_ItemType] = c - 1;
                }
            r.MissingTotal = 0;
            foreach (int c in r.Missing.Values) if (c > 0) r.MissingTotal += c;
        }

        m_Gone.Clear();
        foreach (KeyValuePair<int, Requester> kv in m_Reqs)
            if (kv.Value.LastSeen != now) m_Gone.Add(kv.Key);
        foreach (int id in m_Gone)
        {
            Requester gone = m_Reqs[id];
            m_Reqs.Remove(id);
            m_Jobs.RemoveAll(delegate (Job j) { return j.Req == gone; });
        }
        // End jobs whose machine no longer has the recipe: it finished it, or never took it.
        // (0.4.0-dev dropped them on the next heartbeat, maybe before the machine started.)
        for (int i = m_Jobs.Count - 1; i >= 0; i--)
        {
            Job j = m_Jobs[i];
            if (j.Machine != null && j.Machine.Recipe != null) { j.SawRecipe = true; continue; }
            if (j.Machine != null && !j.SawRecipe && now - j.Since < JobGraceSeconds) continue;
            m_Jobs.RemoveAt(i);
            j.Req.RetrySoon = true;
            if (j.Machine != null && !j.SawRecipe)
                m_Mod.Log("job: '" + BlockName(j.Machine) + "' never took the recipe for " + j.Type + " (CanHonourRequests=" + j.Machine.CanHonourRequests + "); trying another machine.");
        }
        m_FrozenMachines.Clear();
        foreach (Job j in m_Jobs) m_FrozenMachines.Add(j.Machine.GetInstanceID());

        m_InputOwner.Clear();
        foreach (Requester r in m_Reqs.Values)
            foreach (ModuleItemHolder.Stack s in r.Inputs) m_InputOwner[s] = r;
    }

    // One distance map per demanded type, from the input stacks of every requester missing it.
    void RefreshFields(bool graphChanged)
    {
        var demand = new Dictionary<ItemTypeInfo, int>();
        foreach (Requester r in m_Reqs.Values)
            foreach (KeyValuePair<ItemTypeInfo, int> kv in r.Missing)
                if (kv.Value > 0) { int c; demand.TryGetValue(kv.Key, out c); demand[kv.Key] = c + kv.Value; }

        var stale = new List<ItemTypeInfo>();
        foreach (ItemTypeInfo t in m_Fields.Keys) if (!demand.ContainsKey(t)) stale.Add(t);
        foreach (ItemTypeInfo t in stale) m_Fields.Remove(t);

        foreach (KeyValuePair<ItemTypeInfo, int> kv in demand)
        {
            Field f;
            bool rebuild = graphChanged || !m_Fields.TryGetValue(kv.Key, out f);
            if (!m_Fields.TryGetValue(kv.Key, out f)) { f = new Field(); m_Fields[kv.Key] = f; }
            // the set of requesters missing this type may have changed: rebuild (cheap, ~1 ms for ~800 stacks)
            if (rebuild || f.Missing != kv.Value) BuildField(kv.Key, f);
            f.Missing = kv.Value;
            f.Moving = 0;
            foreach (KeyValuePair<ModuleItemHolder.Stack, int> d in f.Dist)
            {
                Node n;
                if (!m_Nodes.TryGetValue(d.Key, out n) || !IsPassThrough(n)) continue;
                foreach (Visible v in d.Key.items)
                    if (v != null && v.m_ItemType == kv.Key) f.Moving++;
            }
        }
    }

    void BuildField(ItemTypeInfo type, Field f)
    {
        f.Dist.Clear();
        m_Queue.Clear();
        foreach (Requester r in m_Reqs.Values)
        {
            int c;
            if (!r.Missing.TryGetValue(type, out c) || c <= 0) continue;
            foreach (ModuleItemHolder.Stack s in r.Inputs)
                if (!f.Dist.ContainsKey(s)) { f.Dist[s] = 0; m_Queue.Enqueue(s); }
        }
        while (m_Queue.Count > 0)
        {
            ModuleItemHolder.Stack s = m_Queue.Dequeue();
            Node n;
            if (!m_Nodes.TryGetValue(s, out n)) continue;
            if (f.Dist[s] > 0 && !IsPassThrough(n)) continue; // silos and machines are end points
            int d = f.Dist[s];
            foreach (ModuleItemHolder.Stack p in n.In)
            {
                if (f.Dist.ContainsKey(p)) continue;
                Requester owner;
                if (m_InputOwner.TryGetValue(p, out owner)) continue; // never route through another requester's inputs
                f.Dist[p] = d + 1;
                m_Queue.Enqueue(p);
            }
        }
    }

    // ------------------------------------------------------------------ pulling items
    // Each requester takes what it misses from the stacks directly connected to its input
    // stacks. Items are never moved anywhere else by the mod.
    void PullItems()
    {
        foreach (Requester r in m_Reqs.Values)
        {
            if (r.MissingTotal <= 0) continue;
            foreach (ModuleItemHolder.Stack input in r.Inputs)
            {
                ModuleItemHolder.Stack[] nbs = input.connectedNeighbourStacks;
                if (nbs == null) continue;
                foreach (ModuleItemHolder.Stack nb in nbs)
                {
                    if (nb == null || nb.myHolder == r.Holder || m_InputOwner.ContainsKey(nb)) continue;
                    Node n;
                    if (!m_Nodes.TryGetValue(nb, out n)) continue;
                    // a machine's inputs are not a source; its finished output is
                    if (n.Kind == Kind.Machine && !n.IsMachineOutput) continue;
                    m_Items.Clear();
                    foreach (Visible v in nb.items)
                    {
                        int c;
                        if (v != null && v.isActive && v.m_ItemType != null && r.Missing.TryGetValue(v.m_ItemType, out c) && c > 0)
                            m_Items.Add(v);
                    }
                    foreach (Visible v in m_Items)
                    {
                        int c;
                        if (!r.Missing.TryGetValue(v.m_ItemType, out c) || c <= 0) continue;
                        ModuleItemHolder.AcceptResult res = input.CanAccept(v, nb, ModuleItemHolder.PassType.Pass);
                        if (res.IsSuccess) res = input.Take(v, false, false);
                        if (res.IsSuccess)
                        {
                            r.Missing[v.m_ItemType] = c - 1;
                            r.MissingTotal--;
                            m_Delivered++;
                        }
                        else RecordRefusal(res, v, n);
                    }
                }
            }
        }
    }

    // Why pulls fail (the game's own reason codes), and whether the game itself had reserved
    // the item for somewhere else (TechHolders.IsItemRequested: the game's own "tags").
    void RecordRefusal(ModuleItemHolder.AcceptResult res, Visible v, Node from)
    {
        m_MoveFails++;
        string key = res.FailReason.ToString() + " from " + from.Kind;
        int c; m_RefusalReasons.TryGetValue(key, out c); m_RefusalReasons[key] = c + 1;
        if (m_Tech.Holders.IsItemRequested(v)) m_RefusedReserved++;
    }

    // ------------------------------------------------------------------ asking machines (recursion)
    // Once when a need appears or grows, then every RetrySeconds: if the conveyors and
    // silos in reach can't cover a type, ask the nearest machine that can make it.
    void AskWhereNeeded(float now)
    {
        foreach (Requester r in m_Reqs.Values)
        {
            if (r.MissingTotal == 0) continue;
            bool grew = r.MissingTotal > r.LastAskNeed;
            float wait = r.RetrySoon ? RetrySoonSeconds : RetrySeconds;
            if (!grew && now - r.LastAsk < wait) continue;
            r.LastAsk = now;
            r.LastAskNeed = r.MissingTotal;
            r.RetrySoon = false;
            Ask(r, now);
        }
    }

    void Ask(Requester r, float now)
    {
        var report = new StringBuilder();
        report.Append("ask: '").Append(BlockName(r.Fab)).Append("' needs");
        foreach (KeyValuePair<ItemTypeInfo, int> kv in r.Missing)
        {
            if (kv.Value <= 0) continue;
            Field f;
            if (!m_Fields.TryGetValue(kv.Key, out f)) continue;
            int available = 0;
            // every machine in reach that can make it, nearest first
            var makers = new List<KeyValuePair<int, ModuleItemConsume>>();
            var seenMakers = new HashSet<int>();
            foreach (KeyValuePair<ModuleItemHolder.Stack, int> d in f.Dist)
            {
                if (d.Value == 0) continue;
                Node n;
                if (!m_Nodes.TryGetValue(d.Key, out n)) continue;
                if (n.Kind != Kind.Machine || n.IsMachineOutput)
                    foreach (Visible v in d.Key.items)
                        if (v != null && v.m_ItemType == kv.Key) available++;
                if (n.Kind == Kind.Machine && n.Machine != null && n.Machine != r.Fab
                    && seenMakers.Add(n.Machine.GetInstanceID()) && n.Machine.ConvertsToType(kv.Key))
                    makers.Add(new KeyValuePair<int, ModuleItemConsume>(d.Value + ScoreMake, n.Machine));
            }
            makers.Sort(delegate (KeyValuePair<int, ModuleItemConsume> a, KeyValuePair<int, ModuleItemConsume> b) { return a.Key.CompareTo(b.Key); });
            bool jobAlready = m_Jobs.Exists(delegate (Job j) { return j.Req == r && j.Type == kv.Key; });
            string made = "";
            if (jobAlready)
                made = ", a machine is making it";
            else if (available < kv.Value)
            {
                if (makers.Count == 0) made = ", no machine can make it";
                else
                {
                    ModuleItemConsume taken = null;
                    foreach (KeyValuePair<int, ModuleItemConsume> mk in makers)
                        if (StartJob(mk.Value, r, kv.Key, now)) { taken = mk.Value; break; }
                    if (taken != null) made = ", asked '" + BlockName(taken) + "' to make it";
                    else { made = ", all " + makers.Count + " machine(s) that can make it are busy"; r.RetrySoon = true; }
                }
            }
            report.Append(' ').Append(kv.Key).Append(" x").Append(kv.Value).Append(" (").Append(available).Append(" in reach").Append(made).Append(')');
        }
        report.Append('.');
        string line = report.ToString();
        if (line != r.LastReport)   // re-asks every 5 s while machines are busy: only log changes
        {
            r.LastReport = line;
            m_Mod.Log(line);
        }
    }

    bool StartJob(ModuleItemConsume machine, Requester r, ItemTypeInfo type, float now)
    {
        RecipeTable.Recipe recipe = machine.GetRecipeProducing(type);
        if (recipe == null) return false;
        bool already = machine.Recipe != null && machine.Recipe.Equals(recipe);
        if (!already)
        {
            if (machine.Recipe != null || !machine.CanAcceptRecipeRequest(recipe)) return false;
            machine.MakeRecipeRequest(recipe, r.Fab.WantedItemWarningBitfield);
        }
        var j = new Job(); j.Machine = machine; j.Req = r; j.Type = type; j.Since = now;
        m_Jobs.Add(j);
        m_FrozenMachines.Add(machine.GetInstanceID());
        return true;
    }

    // ------------------------------------------------------------------ filters
    // A machine with a job only takes the inputs its recipe still misses.
    public bool AllowAccept(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        if (item == null) return true;
        Node n;
        if (!m_Nodes.TryGetValue(to, out n) || n.Kind != Kind.Machine || n.Machine == null || n.IsMachineOutput) return true;
        if (!m_FrozenMachines.Contains(n.Machine.GetInstanceID())) return true;
        List<ItemTypeInfo> remaining = n.Machine.InputsRemaining;
        return remaining != null && item.m_ItemType != null && remaining.Contains(item.m_ItemType);
    }

    // Items follow the conveyors as the game moves them: the mod never blocks a release.
    // (Kept so filters registered by earlier builds in this game session stay harmless.)
    public bool AllowRelease(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        return true;
    }

    static string BlockName(ModuleItemConsume m)
    {
        return m != null && m.block != null ? m.block.name : "?";
    }
}
