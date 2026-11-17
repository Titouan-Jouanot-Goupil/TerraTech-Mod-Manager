// One router per tech. Design: docs/routing-design.md.
//
// Items are dumb (player's rule since 0.4.0-dev): they only follow the conveyors, moved by
// the game itself. The mod never pushes or steers an item. Machines and silos PULL from the
// stacks directly next to them.
// No reservations at all (0.6.0-dev): no item belongs to anyone (no tags since 0.3.0-dev),
// machines are no longer "frozen" by an accept filter, and pulls are FORCED past the game's
// own accept/release filters. Only a full stack or a wrong item type stops a pull.
//
//   requester : a ModuleItemConsume (fabricator, factory, refinery...) with missing inputs.
//   pull      : each heartbeat, a requester force-pulls what it misses from the stacks connected
//               to its input stacks (conveyor, silo, a machine's finished output), up to its
//               missing count. Never from another requester's input stacks.
//   silo pull : a silo pulls (not forced), from any conveyor next to it, any item no requester wants
//               and no machine further along that conveyor would take (refineries take ore unasked).
//   job       : if nothing in reach covers a need, a machine that can make the item is asked
//               (MakeRecipeRequest). If it does not take the recipe, the mod starts it directly
//               (RequestBeginCraftingRecipe); if it still does not, the mod feeds it the recipe's
//               inputs itself (refineries pick their recipe from what comes in). A machine with a
//               recipe has its own missing inputs and becomes a requester: the recursion.
//
// The one-way route map (distance per demanded type) is only used by the asks: to count what
// is in reach and to sort the machines by distance. Graph: Stack.connectedNeighbourStacks, made
// one-way with the conveyors' m_InputStacks (m_OutputStacks is always empty in game).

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
    const float JobGraceSeconds = 5f;      // a machine may take this long per step to take a recipe
    const float JobGiveUpSeconds = 60f;    // a job whose machine never took the recipe ends after this
    const float GraphRefreshSeconds = 20f; // safety rebuild of the stack graph
    const float SiloCooldownSeconds = 60f; // a silo won't take back an item it stored this recently
    const int ScoreMake = 20;             // extra hops a "machine must make it" counts as

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_InputStacks = typeof(ModuleItemConsume).GetField("m_InputStacks", Any);
    static readonly FieldInfo s_Output = typeof(ModuleItemConsume).GetField("m_Output", Any);
    static readonly FieldInfo s_ConvInputs = typeof(ModuleItemConveyor).GetField("m_InputStacks", Any);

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
        public Job Feeding;           // set when the mod feeds this machine a job's inputs itself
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
        public RecipeTable.Recipe Recipe;
        public Requester Req;
        public ItemTypeInfo Type;
        public float Since;
        public bool SawRecipe;   // the machine did take the recipe at some point
        public int Stage;        // 0 asked, 1 started directly, 2 fed directly by the mod
        public Dictionary<ItemTypeInfo, int> FeedLeft;   // stage 2: inputs still to pull into it
    }

    readonly FabricatorRoutingMod m_Mod;
    readonly Tank m_Tech;
    readonly Dictionary<ModuleItemHolder.Stack, Node> m_Nodes = new Dictionary<ModuleItemHolder.Stack, Node>();
    readonly Dictionary<int, Requester> m_Reqs = new Dictionary<int, Requester>();
    readonly Dictionary<ItemTypeInfo, Field> m_Fields = new Dictionary<ItemTypeInfo, Field>();
    readonly Dictionary<ModuleItemHolder.Stack, Requester> m_InputOwner = new Dictionary<ModuleItemHolder.Stack, Requester>();
    readonly List<Job> m_Jobs = new List<Job>();
    int m_GraphSignature = -1;
    float m_LastGraphBuild = -1000f;
    int m_LastHeartbeat = -1;
    int m_Delivered, m_Stored, m_Forced, m_MoveFails, m_SiloRepeats;
    readonly Dictionary<int, float> m_StoredAt = new Dictionary<int, float>();   // item ID -> when a silo stored it
    float m_NextStoredPrune;
    readonly Dictionary<string, int> m_RefusalReasons = new Dictionary<string, int>();
    float m_NextSummary;
    bool m_ShapeLogged;
    string m_LastCensus;

    // scratch
    readonly Queue<ModuleItemHolder.Stack> m_Queue = new Queue<ModuleItemHolder.Stack>();
    readonly List<int> m_Gone = new List<int>();
    readonly List<Visible> m_Items = new List<Visible>();
    readonly List<ItemTypeInfo> m_Types = new List<ItemTypeInfo>();
    readonly Dictionary<ModuleItemHolder.Stack, List<ModuleItemHolder.Stack>> m_Downstream = new Dictionary<ModuleItemHolder.Stack, List<ModuleItemHolder.Stack>>();

    public TechRouter(FabricatorRoutingMod mod, Tank tech)
    {
        m_Mod = mod;
        m_Tech = tech;
    }

    public bool IsValid { get { return m_Tech != null && m_Tech.blockman != null && m_Tech.Holders != null; } }

    public void Shutdown()
    {
        m_Reqs.Clear(); m_Fields.Clear(); m_InputOwner.Clear(); m_Jobs.Clear(); m_Nodes.Clear();
    }

    // ------------------------------------------------------------------ main loop
    public void Tick(float now)
    {
        if (!IsValid) return;
        int hb = m_Tech.Holders.HeartbeatCount;   // work in step with the game's item passing
        if (hb == m_LastHeartbeat) return;
        m_LastHeartbeat = hb;

        bool graphChanged = RefreshGraph(now);
        UpdateJobs(now);
        RefreshRequesters(now);
        RefreshFields(graphChanged);
        PullItems();
        SiloPull(now);
        AskWhereNeeded(now);

        if (now >= m_NextSummary)
        {
            m_NextSummary = now + 30f;
            Census();
            if (m_Reqs.Count > 0 || m_Stored > 0)
            {
                var sb = new StringBuilder();
                sb.Append("tech '").Append(m_Tech.name).Append("': ").Append(m_Reqs.Count).Append(" requester(s), wanted:");
                foreach (KeyValuePair<ItemTypeInfo, Field> kv in m_Fields)
                    sb.Append(' ').Append(kv.Key).Append(" (missing ").Append(kv.Value.Missing).Append(", moving ").Append(kv.Value.Moving)
                      .Append(", map ").Append(kv.Value.Dist.Count).Append(')');
                sb.Append(". Last 30s: pulled ").Append(m_Delivered).Append(" (forced ").Append(m_Forced).Append(")")
                  .Append(", stored in silos ").Append(m_Stored).Append(" (skipped re-stores ").Append(m_SiloRepeats).Append(')').Append(", failed pulls ").Append(m_MoveFails);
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
                    sb.Append(']');
                }
                sb.Append(", machine jobs ").Append(m_Jobs.Count).Append('.');
                m_Mod.Log(sb.ToString());
            }
            m_Delivered = m_Stored = m_Forced = m_MoveFails = m_SiloRepeats = 0;
            m_RefusalReasons.Clear();
        }
    }

    // One line per machine, logged when it changes: to see why a machine does not pull
    // (no recipe, nothing missing, or input not connected to anything).
    void Census()
    {
        var sb = new StringBuilder("machines:");
        foreach (ModuleItemConsume m in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (m == null) continue;
            List<ItemTypeInfo> rem = m.Recipe != null ? m.InputsRemaining : null;
            int links = 0;
            ModuleItemHolder.Stack[] inputs = s_InputStacks != null ? s_InputStacks.GetValue(m) as ModuleItemHolder.Stack[] : null;
            if (inputs != null)
                foreach (ModuleItemHolder.Stack s in inputs)
                    if (s != null && s.connectedNeighbourStacks != null)
                        foreach (ModuleItemHolder.Stack nb in s.connectedNeighbourStacks) if (nb != null) links++;
            sb.Append(' ').Append(BlockName(m)).Append(" [recipe ").Append(m.Recipe != null ? "yes" : "no")
              .Append(", needs ").Append(rem != null ? rem.Count : 0).Append(", input links ").Append(links).Append(']');
        }
        string line = sb.ToString();
        if (line == m_LastCensus) return;
        m_LastCensus = line;
        m_Mod.Log(line);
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
        m_Downstream.Clear();
        foreach (ModuleItemHolder h in m_Tech.blockman.IterateBlockComponents<ModuleItemHolder>())
        {
            if (h == null) continue;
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

    static ModuleItemHolder.Stack OutputStack(ModuleItemConsume m)
    {
        if (s_Output == null) return null;
        ModuleItemHolder.StackHandle h = s_Output.GetValue(m) as ModuleItemHolder.StackHandle;
        return h != null ? h.stack : null;
    }

    static bool IsPassThrough(Node n) { return n.Kind == Kind.Conveyor || n.Kind == Kind.Other; }

    // ------------------------------------------------------------------ jobs
    // A job follows one order given to one machine:
    //  stage 0: asked with MakeRecipeRequest (the game's own way);
    //  stage 1: after JobGraceSeconds without the recipe, started directly (RequestBeginCraftingRecipe);
    //  stage 2: after another JobGraceSeconds, the mod pulls the recipe's inputs into it itself.
    // It ends when the machine finished the recipe, when the order is no longer needed, or
    // after JobGiveUpSeconds if the machine never took it.
    void UpdateJobs(float now)
    {
        for (int i = m_Jobs.Count - 1; i >= 0; i--)
        {
            Job j = m_Jobs[i];
            ModuleItemConsume m = j.Machine;
            if (m == null) { EndJob(i, null); continue; }
            if (m.Recipe != null)
            {
                if (SameRecipe(m.Recipe, j.Recipe)) { j.SawRecipe = true; j.FeedLeft = null; }
                else if (j.SawRecipe) EndJob(i, null);   // finished ours, now on something else
                continue;
            }
            if (j.SawRecipe) { EndJob(i, null); continue; }   // finished
            int need;
            if (!j.Req.Missing.TryGetValue(j.Type, out need) || need <= 0) { EndJob(i, null); continue; }
            float age = now - j.Since;
            if (age >= JobGiveUpSeconds)
            {
                EndJob(i, "job: " + BlockName(m) + " never made " + j.Type + " in " + (int)JobGiveUpSeconds + " s; trying again.");
                continue;
            }
            if (j.Stage == 0 && age >= JobGraceSeconds)
            {
                j.Stage = 1;
                try
                {
                    m.RequestBeginCraftingRecipe(j.Recipe);
                    m.RequestSetRecipeRepeating(false);
                    m_Mod.Log("job: " + BlockName(m) + " ignored the request for " + j.Type + " (CanHonourRequests=" + m.CanHonourRequests + "); started the recipe directly.");
                }
                catch (Exception e) { m_Mod.LogError("begin crafting", e); }
            }
            else if (j.Stage == 1 && age >= 2 * JobGraceSeconds)
            {
                j.Stage = 2;
                j.FeedLeft = new Dictionary<ItemTypeInfo, int>();
                int batches = Math.Max(1, (need + OutputQuantity(j.Recipe, j.Type) - 1) / OutputQuantity(j.Recipe, j.Type));
                if (j.Recipe.m_InputItems != null)
                    foreach (RecipeTable.Recipe.ItemSpec spec in j.Recipe.m_InputItems)
                    {
                        if (spec == null || spec.m_Item == null) continue;
                        int c; j.FeedLeft.TryGetValue(spec.m_Item, out c);
                        j.FeedLeft[spec.m_Item] = c + Math.Max(1, spec.m_Quantity) * batches;
                    }
                m_Mod.Log("job: " + BlockName(m) + " still has no recipe for " + j.Type + "; feeding it the inputs directly (" + batches + " batch(es)).");
            }
        }
    }

    void EndJob(int index, string log)
    {
        Job j = m_Jobs[index];
        m_Jobs.RemoveAt(index);
        j.Req.RetrySoon = true;
        if (log != null) m_Mod.Log(log);
    }

    static bool SameRecipe(RecipeTable.Recipe a, RecipeTable.Recipe b)
    {
        return a != null && b != null && (a == b || a.Equals(b));
    }

    static int OutputQuantity(RecipeTable.Recipe r, ItemTypeInfo type)
    {
        if (r.m_OutputItems != null)
            foreach (RecipeTable.Recipe.ItemSpec spec in r.m_OutputItems)
                if (spec != null && spec.m_Item == type) return Math.Max(1, spec.m_Quantity);
        return 1;
    }

    Job FeedingJobFor(ModuleItemConsume m)
    {
        foreach (Job j in m_Jobs)
            if (j.Machine == m && j.Stage == 2 && j.FeedLeft != null) return j;
        return null;
    }

    bool MachineBusyWithOtherJob(ModuleItemConsume m, RecipeTable.Recipe recipe)
    {
        foreach (Job j in m_Jobs)
            if (j.Machine == m && !SameRecipe(j.Recipe, recipe)) return true;
        return false;
    }

    // ------------------------------------------------------------------ requesters and demand
    void RefreshRequesters(float now)
    {
        foreach (ModuleItemConsume fab in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (fab == null) continue;
            Job feeding = fab.Recipe == null ? FeedingJobFor(fab) : null;
            List<ItemTypeInfo> remaining = fab.Recipe != null ? fab.InputsRemaining : null;
            bool hasNeed = feeding != null || (remaining != null && remaining.Count > 0);
            if (!hasNeed) continue;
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
            r.Feeding = feeding;
            r.Missing.Clear();
            if (feeding != null)
            {
                // fed by the mod: what is left to pull into it
                foreach (KeyValuePair<ItemTypeInfo, int> kv in feeding.FeedLeft)
                    if (kv.Value > 0) r.Missing[kv.Key] = kv.Value;
            }
            else
            {
                // missing = remaining inputs minus what already sits in its input stacks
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
    // Each requester force-pulls what it misses from the stacks directly connected to its
    // input stacks. Items are never moved anywhere else by the mod.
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
                        if (!Pull(input, v, nb, n, true)) continue;
                        r.Missing[v.m_ItemType] = c - 1;
                        r.MissingTotal--;
                        m_Delivered++;
                        if (r.Feeding != null)
                        {
                            int left;
                            if (r.Feeding.FeedLeft.TryGetValue(v.m_ItemType, out left)) r.Feeding.FeedLeft[v.m_ItemType] = left - 1;
                        }
                    }
                }
            }
        }
    }

    // Silos keep what nobody wants: each silo pulls, from any conveyor next to it (facing it or
    // just passing alongside), the items no requester is missing.
    // 0.6.3-dev, after items got stuck (589 "stored" per 30 s: the same items going round):
    //  - never from a conveyor that receives from this same silo (what it just let out);
    //  - never an item a silo stored in the last SiloCooldownSeconds (no ping-pong);
    //  - not forced: a silo's own "no" is respected (forcing into a refusing silo left items stuck).
    void SiloPull(float now)
    {
        if (now >= m_NextStoredPrune)
        {
            m_NextStoredPrune = now + SiloCooldownSeconds;
            m_Gone.Clear();
            foreach (KeyValuePair<int, float> kv in m_StoredAt) if (now - kv.Value >= SiloCooldownSeconds) m_Gone.Add(kv.Key);
            foreach (int id in m_Gone) m_StoredAt.Remove(id);
        }
        foreach (Node silo in m_Nodes.Values)
        {
            if (silo.Kind != Kind.Silo) continue;
            ModuleItemHolder.Stack[] nbs = silo.Stack.connectedNeighbourStacks;
            if (nbs == null) continue;
            foreach (ModuleItemHolder.Stack p in nbs)
            {
                Node pn;
                if (p == null || p.myHolder == silo.Holder || !m_Nodes.TryGetValue(p, out pn) || !IsPassThrough(pn)) continue;
                if (ReceivesFrom(pn, silo.Holder)) continue;
                m_Items.Clear();
                foreach (Visible v in p.items)
                {
                    if (v == null || !v.isActive || v.m_ItemType == null || m_Fields.ContainsKey(v.m_ItemType)) continue;
                    float at;
                    if (m_StoredAt.TryGetValue(v.ID, out at) && now - at < SiloCooldownSeconds) { m_SiloRepeats++; continue; }
                    if (!WantedDownstream(p, v)) m_Items.Add(v);
                }
                foreach (Visible v in m_Items)
                    if (Pull(silo.Stack, v, p, pn, false)) { m_Stored++; m_StoredAt[v.ID] = now; }
            }
        }
    }

    static bool ReceivesFrom(Node n, ModuleItemHolder holder)
    {
        foreach (ModuleItemHolder.Stack s in n.In)
            if (s != null && s.myHolder == holder) return true;
        List<ModuleItemHolder.Stack> ins = ConvInputs(n.Holder.Conveyor);
        if (ins != null)
            foreach (ModuleItemHolder.Stack s in ins)
                if (s != null && s.myHolder == holder) return true;
        return false;
    }

    // Is a machine further along this conveyor willing to take the item right now? A refinery
    // takes ore on its own, without a recipe or a request, so it never shows up as a requester:
    // ask the game itself (CanAccept with PassType.Test) on the input stacks of every machine
    // the conveyor leads to. A machine whose input is full of that same type also counts.
    bool WantedDownstream(ModuleItemHolder.Stack from, Visible v)
    {
        foreach (ModuleItemHolder.Stack input in DownstreamMachineInputs(from))
        {
            try
            {
                ModuleItemHolder.AcceptResult res = input.CanAccept(v, input, ModuleItemHolder.PassType.Test);
                if (res.IsSuccess) return true;
                if (res.FailReason == ModuleItemHolder.ResultCode.HolderIsFull)
                    foreach (Visible held in input.items)
                        if (held != null && held.m_ItemType == v.m_ItemType) return true;
            }
            catch (Exception e) { m_Mod.LogError("downstream test", e); return true; }
        }
        return false;
    }

    // Input stacks of the machines a conveyor stack leads to, following the conveyor direction
    // (silos and machines end the search). Cached until the graph is rebuilt.
    List<ModuleItemHolder.Stack> DownstreamMachineInputs(ModuleItemHolder.Stack start)
    {
        List<ModuleItemHolder.Stack> list;
        if (m_Downstream.TryGetValue(start, out list)) return list;
        list = new List<ModuleItemHolder.Stack>();
        var seen = new HashSet<ModuleItemHolder.Stack>();
        m_Queue.Clear();
        seen.Add(start); m_Queue.Enqueue(start);
        while (m_Queue.Count > 0)
        {
            Node n;
            if (!m_Nodes.TryGetValue(m_Queue.Dequeue(), out n)) continue;
            foreach (ModuleItemHolder.Stack o in n.Out)
            {
                Node on;
                if (!seen.Add(o) || !m_Nodes.TryGetValue(o, out on)) continue;
                if (on.Kind == Kind.Machine) { if (!on.IsMachineOutput) list.Add(o); }
                else if (IsPassThrough(on)) m_Queue.Enqueue(o);
            }
        }
        m_Downstream[start] = list;
        return list;
    }

    // Take `v` into `to`. For machines (force = true), if the game's filters refuse it, take it
    // anyway (no reservations). Only real limits stop it: full stack, wrong type, player holds it,
    // item still moving (ItemHoldBlocked: retried next heartbeat; forcing it could leave it stuck).
    bool Pull(ModuleItemHolder.Stack to, Visible v, ModuleItemHolder.Stack from, Node fromNode, bool force)
    {
        ModuleItemHolder.AcceptResult res = to.CanAccept(v, from, ModuleItemHolder.PassType.Pass);
        if (res.IsSuccess)
        {
            res = to.Take(v, false, false);
            if (res.IsSuccess) return true;
        }
        if (force && Forceable(res.FailReason))
        {
            ModuleItemHolder.AcceptResult forced = to.Take(v, true, false);
            if (forced.IsSuccess) { m_Forced++; return true; }
            res = forced;
        }
        if (to.myHolder != null && to.myHolder.ItemStore != null)
            return false;   // a silo saying no (full, other type, its own filter) is normal, not worth reporting
        RecordRefusal(res, fromNode);
        return false;
    }

    static bool Forceable(ModuleItemHolder.ResultCode code)
    {
        return code == ModuleItemHolder.ResultCode.AcceptFilterFail
            || code == ModuleItemHolder.ResultCode.ReleaseFilterFail;
    }

    void RecordRefusal(ModuleItemHolder.AcceptResult res, Node from)
    {
        m_MoveFails++;
        string key = res.FailReason.ToString() + " from " + from.Kind;
        int c; m_RefusalReasons.TryGetValue(key, out c); m_RefusalReasons[key] = c + 1;
    }

    // ------------------------------------------------------------------ asking machines (recursion)
    // Once when a need appears or grows, then every RetrySeconds (RetrySoonSeconds after a busy
    // machine or a finished job): if the conveyors and silos in reach can't cover a type, ask
    // the nearest free machine that can make it.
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
        report.Append("ask: ").Append(BlockName(r.Fab)).Append(r.Feeding != null ? " (fed by the mod)" : "").Append(" needs");
        m_Types.Clear();
        m_Types.AddRange(r.Missing.Keys);
        foreach (ItemTypeInfo type in m_Types)
        {
            int need = r.Missing[type];
            if (need <= 0) continue;
            Field f;
            if (!m_Fields.TryGetValue(type, out f)) continue;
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
                        if (v != null && v.m_ItemType == type) available++;
                if (n.Kind == Kind.Machine && n.Machine != null && n.Machine != r.Fab
                    && seenMakers.Add(n.Machine.GetInstanceID()) && n.Machine.ConvertsToType(type))
                    makers.Add(new KeyValuePair<int, ModuleItemConsume>(d.Value + ScoreMake, n.Machine));
            }
            makers.Sort(delegate (KeyValuePair<int, ModuleItemConsume> a, KeyValuePair<int, ModuleItemConsume> b) { return a.Key.CompareTo(b.Key); });
            bool jobAlready = m_Jobs.Exists(delegate (Job j) { return j.Req == r && j.Type == type; });
            string made = "";
            if (jobAlready)
                made = ", a machine is making it";
            else if (available < need)
            {
                if (makers.Count == 0) made = ", no machine can make it";
                else
                {
                    ModuleItemConsume taken = null;
                    foreach (KeyValuePair<int, ModuleItemConsume> mk in makers)
                        if (StartJob(mk.Value, r, type, now)) { taken = mk.Value; break; }
                    if (taken != null) made = ", asked " + BlockName(taken) + " to make it";
                    else { made = ", all " + makers.Count + " machine(s) that can make it are busy"; r.RetrySoon = true; }
                }
            }
            report.Append(' ').Append(type).Append(" x").Append(need).Append(" (").Append(available).Append(" in reach").Append(made).Append(')');
        }
        report.Append('.');
        string line = report.ToString();
        if (line != r.LastReport)   // re-asks every 5 s while machines are busy: only log changes
        {
            r.LastReport = line;
            m_Mod.Log(line);
        }
    }

    // A machine is free if it has no recipe of its own and no job for another recipe. Several
    // requesters may share a machine making the same recipe.
    bool StartJob(ModuleItemConsume machine, Requester r, ItemTypeInfo type, float now)
    {
        RecipeTable.Recipe recipe = machine.GetRecipeProducing(type);
        if (recipe == null) return false;
        if (MachineBusyWithOtherJob(machine, recipe)) return false;
        bool already = SameRecipe(machine.Recipe, recipe);
        bool sharing = m_Jobs.Exists(delegate (Job j) { return j.Machine == machine; });
        var job = new Job(); job.Machine = machine; job.Recipe = recipe; job.Req = r; job.Type = type; job.Since = now;
        if (!already)
        {
            if (machine.Recipe != null) return false;   // busy with its own work
            if (!sharing)
            {
                if (machine.CanAcceptRecipeRequest(recipe))
                    machine.MakeRecipeRequest(recipe, r.Fab.WantedItemWarningBitfield);
                else
                    job.Since = now - JobGraceSeconds;   // won't take requests: start it directly next heartbeat
            }
        }
        m_Jobs.Add(job);
        return true;
    }

    // ------------------------------------------------------------------ filters
    // No reservations since 0.6.0-dev: the mod never vetoes an item. Filters registered by
    // earlier builds in this game session stay on the blocks, so both just say yes.
    public bool AllowAccept(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        return true;
    }

    public bool AllowRelease(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        return true;
    }

    // Block names are per type ("GSO_ComponentFactory_323"), so add the position on the tech.
    static string BlockName(ModuleItemConsume m)
    {
        if (m == null || m.block == null) return "?";
        Vector3 p = m.block.transform.localPosition;
        return "'" + m.block.name + "' at (" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z) + ")";
    }
}
