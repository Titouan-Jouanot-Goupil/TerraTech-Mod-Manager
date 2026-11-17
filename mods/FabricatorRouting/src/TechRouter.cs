// One router per tech. See docs/routing-design.md for the design agreed with the player.
//
// Vocabulary
//   requester : a fabricator/refinery (ModuleItemConsume) with a recipe and missing inputs.
//   claim     : a concrete item we reserved for one requester; we walk it there hop by hop.
//   job       : a machine we asked to make an item for a requester (MakeRecipeRequest).
//               The machine then has a recipe and missing inputs, so it becomes a requester
//               itself: that is the recursion.
//   frozen    : a machine with a job only accepts that recipe's inputs and keeps its output
//               for claims; a silo keeps any item some requester is still missing.
//
// Search: breadth-first over the stack graph (Stack.connectedNeighbourStacks) from the
// requester's input stacks. Every stack is visited at most once, so loops cannot recurse
// forever (the game's own search fails exactly there). Conveyor-like stacks are walked
// through; silos and machines are end points (sources), never walked through.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

public class TechRouter
{
    // ---- tuning
    const float RetrySeconds = 60f;        // ask again if nothing arrived after this long
    const float ClaimStuckSeconds = 15f;   // a claimed item that cannot move for this long is let go
    const float GraphRefreshSeconds = 20f; // safety rebuild of the stack graph
    const int ScoreConveyor = 0;           // item already on a conveyor: easiest
    const int ScoreOther = 1;              // drill, filter, other holder
    const int ScoreMachineOutput = 1;      // finished item waiting in a machine
    const int ScoreSilo = 3;               // item in a silo
    const int ScoreMake = 20;              // a machine must make it first

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_InputStacks = typeof(ModuleItemConsume).GetField("m_InputStacks", Any);
    static readonly FieldInfo s_Output = typeof(ModuleItemConsume).GetField("m_Output", Any);

    // Filters stay on a block for the whole game session (no public remove), so remember
    // which holders already have ours, across routers and mod reloads.
    static readonly HashSet<int> s_FilteredHolders = new HashSet<int>();

    enum Kind { Conveyor, Other, Silo, Machine }

    class Node
    {
        public ModuleItemHolder.Stack Stack;
        public ModuleItemHolder Holder;
        public Kind Kind;
        public ModuleItemConsume Machine;   // for Kind.Machine
        public bool IsMachineOutput;
    }

    class Requester
    {
        public ModuleItemConsume Fab;
        public ModuleItemHolder Holder;
        public HashSet<ModuleItemHolder.Stack> Inputs = new HashSet<ModuleItemHolder.Stack>();
        public Dictionary<ModuleItemHolder.Stack, int> Dist;
        public int DistGraphVersion = -1;
        public float LastAsk = -1000f;
        public int LastAskNeed;
        public float LastSeen;
    }

    class Claim
    {
        public Visible Item;
        public ItemTypeInfo Type;
        public Requester Req;
        public float LastMove;
    }

    class Job
    {
        public ModuleItemConsume Machine;
        public Requester Req;
        public ItemTypeInfo Type;
        public int Remaining;    // how many of Type this job still owes
        public float Since;
    }

    class Candidate
    {
        public int Score;
        public Visible Item;                 // concrete item, or
        public ModuleItemConsume Maker;      // a machine that can make it
    }

    readonly FabricatorRoutingMod m_Mod;
    readonly Tank m_Tech;
    readonly Dictionary<ModuleItemHolder.Stack, Node> m_Nodes = new Dictionary<ModuleItemHolder.Stack, Node>();
    readonly Dictionary<int, Requester> m_Reqs = new Dictionary<int, Requester>();  // by fabricator instance ID
    readonly Dictionary<int, Claim> m_Claims = new Dictionary<int, Claim>();        // by item ID
    readonly List<Job> m_Jobs = new List<Job>();
    readonly HashSet<int> m_FrozenMachines = new HashSet<int>();                    // machine instance IDs with a job
    readonly HashSet<ItemTypeInfo> m_Demand = new HashSet<ItemTypeInfo>();          // types some requester still misses
    int m_GraphVersion;
    int m_GraphSignature = -1;
    float m_LastGraphBuild = -1000f;
    int m_LastHeartbeat = -1;
    int m_Delivered, m_MoveFails;
    float m_NextSummary;

    // scratch
    readonly List<int> m_ToRemove = new List<int>();
    readonly Queue<ModuleItemHolder.Stack> m_Queue = new Queue<ModuleItemHolder.Stack>();

    public TechRouter(FabricatorRoutingMod mod, Tank tech)
    {
        m_Mod = mod;
        m_Tech = tech;
    }

    public bool IsValid { get { return m_Tech != null && m_Tech.blockman != null && m_Tech.Holders != null; } }

    public void Shutdown()
    {
        m_Claims.Clear();
        m_Jobs.Clear();
        m_FrozenMachines.Clear();
        m_Demand.Clear();
        m_Reqs.Clear();
        m_Nodes.Clear();
    }

    // ------------------------------------------------------------------ main loop
    public void Tick(float now)
    {
        if (!IsValid)
            return;
        // Work in step with the tech's own heartbeat (when the game passes items).
        int hb = m_Tech.Holders.HeartbeatCount;
        if (hb == m_LastHeartbeat)
            return;
        m_LastHeartbeat = hb;

        RefreshGraph(now);
        RefreshRequesters(now);
        WatchJobs(now);
        MoveClaims(now);
        AskWhereNeeded(now);

        if (now >= m_NextSummary)
        {
            m_NextSummary = now + 30f;
            if (m_Claims.Count > 0 || m_Jobs.Count > 0 || m_Delivered > 0 || m_MoveFails > 0)
                m_Mod.Log("tech '" + m_Tech.name + "': " + m_Reqs.Count + " requester(s), " + m_Claims.Count + " item(s) on the way, "
                    + m_Jobs.Count + " machine job(s), delivered " + m_Delivered + " in the last 30s, " + m_MoveFails + " refused move(s).");
            m_Delivered = 0;
            m_MoveFails = 0;
        }
    }

    // ------------------------------------------------------------------ graph
    void RefreshGraph(float now)
    {
        int sig = 17, holders = 0;
        foreach (ModuleItemHolder h in m_Tech.blockman.IterateBlockComponents<ModuleItemHolder>())
        {
            if (h == null) continue;
            holders++;
            sig = sig * 31 + h.GetInstanceID();
        }
        if (sig == m_GraphSignature && now - m_LastGraphBuild < GraphRefreshSeconds)
            return;
        m_GraphSignature = sig;
        m_LastGraphBuild = now;
        m_GraphVersion++;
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
    }

    static void AddFilters(ModuleItemHolder h)
    {
        int id = h.GetInstanceID();
        if (s_FilteredHolders.Contains(id))
            return;
        s_FilteredHolders.Add(id);
        h.SetAcceptFilterCallback(FabricatorRoutingMod.AcceptFilter, true);
        h.SetReleaseFilterCallback(FabricatorRoutingMod.ReleaseFilter, true);
    }

    static ModuleItemHolder.Stack OutputStack(ModuleItemConsume m)
    {
        if (s_Output == null) return null;
        ModuleItemHolder.StackHandle h = s_Output.GetValue(m) as ModuleItemHolder.StackHandle;
        return h != null ? h.stack : null;
    }

    static ModuleItemHolder.Stack[] InputStacks(ModuleItemConsume m)
    {
        return s_InputStacks != null ? s_InputStacks.GetValue(m) as ModuleItemHolder.Stack[] : null;
    }

    static bool IsPassThrough(Node n)
    {
        return n.Kind == Kind.Conveyor || n.Kind == Kind.Other;
    }

    // Distance (in hops) from every reachable stack to the requester's inputs.
    void EnsureDistances(Requester r)
    {
        if (r.DistGraphVersion == m_GraphVersion && r.Dist != null)
            return;
        r.DistGraphVersion = m_GraphVersion;
        r.Dist = new Dictionary<ModuleItemHolder.Stack, int>();
        m_Queue.Clear();
        foreach (ModuleItemHolder.Stack s in r.Inputs)
        {
            r.Dist[s] = 0;
            m_Queue.Enqueue(s);
        }
        while (m_Queue.Count > 0)
        {
            ModuleItemHolder.Stack s = m_Queue.Dequeue();
            int d = r.Dist[s];
            Node n;
            bool isStart = r.Inputs.Contains(s);
            if (!isStart && (!m_Nodes.TryGetValue(s, out n) || !IsPassThrough(n)))
                continue; // silos and machines are end points
            ModuleItemHolder.Stack[] nbs = s.connectedNeighbourStacks;
            if (nbs == null) continue;
            foreach (ModuleItemHolder.Stack nb in nbs)
            {
                if (nb == null || r.Dist.ContainsKey(nb) || !m_Nodes.ContainsKey(nb))
                    continue;
                if (nb.myHolder == r.Holder)
                    continue; // never route through the requester itself
                r.Dist[nb] = d + 1;
                m_Queue.Enqueue(nb);
            }
        }
    }

    // ------------------------------------------------------------------ requesters
    void RefreshRequesters(float now)
    {
        foreach (ModuleItemConsume fab in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (fab == null || fab.Recipe == null) continue;
            List<ItemTypeInfo> remaining = fab.InputsRemaining;
            if (remaining == null || remaining.Count == 0) continue;
            int id = fab.GetInstanceID();
            Requester r;
            if (!m_Reqs.TryGetValue(id, out r))
            {
                r = new Requester();
                r.Fab = fab;
                ModuleItemHolder.Stack[] inputs = InputStacks(fab);
                if (inputs != null)
                    foreach (ModuleItemHolder.Stack s in inputs)
                        if (s != null) r.Inputs.Add(s);
                r.Holder = r.Inputs.Count > 0 ? FirstHolder(r.Inputs) : fab.GetComponent<ModuleItemHolder>();
                m_Reqs[id] = r;
            }
            r.LastSeen = now;
        }

        // forget requesters that are done or gone, and their claims
        m_ToRemove.Clear();
        foreach (KeyValuePair<int, Requester> kv in m_Reqs)
            if (kv.Value.LastSeen != now) // not seen in this pass: recipe done, cleared or block gone
                m_ToRemove.Add(kv.Key);
        foreach (int id in m_ToRemove)
        {
            Requester gone = m_Reqs[id];
            m_Reqs.Remove(id);
            DropClaimsOf(gone);
            m_Jobs.RemoveAll(delegate (Job j) { return j.Req == gone; });
        }
        RebuildFrozen();

        m_Demand.Clear();
        foreach (Requester r in m_Reqs.Values)
        {
            Dictionary<ItemTypeInfo, int> missing = Missing(r);
            foreach (KeyValuePair<ItemTypeInfo, int> kv in missing)
                if (kv.Value > 0) m_Demand.Add(kv.Key);
        }
    }

    static ModuleItemHolder FirstHolder(HashSet<ModuleItemHolder.Stack> stacks)
    {
        foreach (ModuleItemHolder.Stack s in stacks)
            if (s.myHolder != null) return s.myHolder;
        return null;
    }

    // What a requester still needs that is neither in its input stacks, nor claimed, nor owed by a job.
    Dictionary<ItemTypeInfo, int> Missing(Requester r)
    {
        var need = new Dictionary<ItemTypeInfo, int>();
        List<ItemTypeInfo> remaining = r.Fab.InputsRemaining;
        if (remaining == null) return need;
        foreach (ItemTypeInfo t in remaining)
        {
            int c; need.TryGetValue(t, out c); need[t] = c + 1;
        }
        foreach (ModuleItemHolder.Stack s in r.Inputs)
            foreach (Visible v in s.items)
                Cover(need, v != null ? v.m_ItemType : null, 1);
        foreach (Claim c in m_Claims.Values)
            if (c.Req == r) Cover(need, c.Type, 1);
        foreach (Job j in m_Jobs)
            if (j.Req == r) Cover(need, j.Type, j.Remaining);
        return need;
    }

    static void Cover(Dictionary<ItemTypeInfo, int> need, ItemTypeInfo t, int n)
    {
        if (t == null) return;
        int c;
        if (need.TryGetValue(t, out c)) need[t] = c - n;
    }

    // ------------------------------------------------------------------ asking (search + choose)
    void AskWhereNeeded(float now)
    {
        foreach (Requester r in m_Reqs.Values)
        {
            Dictionary<ItemTypeInfo, int> missing = Missing(r);
            int total = 0;
            foreach (int c in missing.Values) if (c > 0) total += c;
            if (total == 0) continue;
            // Ask once; ask again only after RetrySeconds, or at once if the need grew
            // (e.g. the fabricator started its next repeat).
            bool grew = total > r.LastAskNeed;
            if (!grew && now - r.LastAsk < RetrySeconds) continue;
            if (!grew)
            {
                // a retry: forget machine jobs for this requester that produced nothing
                m_Jobs.RemoveAll(delegate (Job j) { return j.Req == r && now - j.Since >= RetrySeconds; });
                RebuildFrozen();
                missing = Missing(r);
            }
            r.LastAsk = now;
            r.LastAskNeed = total;
            Ask(r, missing, now);
        }
    }

    void Ask(Requester r, Dictionary<ItemTypeInfo, int> missing, float now)
    {
        EnsureDistances(r);
        var cands = new Dictionary<ItemTypeInfo, List<Candidate>>();
        foreach (KeyValuePair<ItemTypeInfo, int> kv in missing)
            if (kv.Value > 0) cands[kv.Key] = new List<Candidate>();
        var makersSeen = new HashSet<int>();

        foreach (KeyValuePair<ModuleItemHolder.Stack, int> kv in r.Dist)
        {
            Node n;
            if (!m_Nodes.TryGetValue(kv.Key, out n) || n.Holder == r.Holder) continue;
            int d = kv.Value;
            // concrete items
            bool itemsCount = n.Kind != Kind.Machine || n.IsMachineOutput;
            if (itemsCount)
            {
                int bonus = n.Kind == Kind.Conveyor ? ScoreConveyor : n.Kind == Kind.Silo ? ScoreSilo : n.Kind == Kind.Machine ? ScoreMachineOutput : ScoreOther;
                foreach (Visible v in n.Stack.items)
                {
                    if (v == null || !v.isActive || m_Claims.ContainsKey(v.ID)) continue;
                    List<Candidate> list;
                    if (v.m_ItemType == null || !cands.TryGetValue(v.m_ItemType, out list)) continue;
                    var c = new Candidate(); c.Score = d + bonus; c.Item = v; list.Add(c);
                }
            }
            // machines that could make it
            if (n.Kind == Kind.Machine && n.Machine != null && n.Machine != r.Fab && makersSeen.Add(n.Machine.GetInstanceID()))
            {
                foreach (KeyValuePair<ItemTypeInfo, List<Candidate>> ck in cands)
                {
                    if (!n.Machine.ConvertsToType(ck.Key)) continue;
                    var c = new Candidate(); c.Score = d + ScoreMake; c.Maker = n.Machine; ck.Value.Add(c);
                }
            }
        }

        var report = new StringBuilder();
        report.Append("ask: '").Append(BlockName(r.Fab)).Append("' needs");
        foreach (KeyValuePair<ItemTypeInfo, List<Candidate>> ck in cands)
        {
            int want = missing[ck.Key];
            List<Candidate> list = ck.Value;
            list.Sort(delegate (Candidate a, Candidate b) { return a.Score.CompareTo(b.Score); });
            int claimed = 0, made = 0;
            foreach (Candidate c in list)
            {
                if (want <= 0) break;
                if (c.Item != null)
                {
                    var cl = new Claim(); cl.Item = c.Item; cl.Type = ck.Key; cl.Req = r; cl.LastMove = now;
                    m_Claims[c.Item.ID] = cl;
                    want--; claimed++;
                }
                else if (c.Maker != null)
                {
                    int got = StartJob(c.Maker, r, ck.Key, want, now);
                    if (got > 0) { want -= got; made += got; }
                }
            }
            report.Append(' ').Append(ck.Key).Append(" x").Append(missing[ck.Key])
                  .Append(" (").Append(claimed).Append(" found, ").Append(made).Append(" to make, ").Append(want > 0 ? want : 0).Append(" no source)");
        }
        report.Append(". Searched ").Append(r.Dist.Count).Append(" stack(s).");
        m_Mod.Log(report.ToString());
    }

    // Ask a machine to make `type` for `r`. Returns how many units the job will produce.
    int StartJob(ModuleItemConsume machine, Requester r, ItemTypeInfo type, int want, float now)
    {
        RecipeTable.Recipe recipe = machine.GetRecipeProducing(type);
        if (recipe == null) return 0;
        bool alreadyOnIt = machine.Recipe != null && machine.Recipe.Equals(recipe);
        if (!alreadyOnIt)
        {
            if (machine.Recipe != null) return 0;               // busy with something else: leave it
            if (!machine.CanAcceptRecipeRequest(recipe)) return 0;
            machine.MakeRecipeRequest(recipe, r.Fab.WantedItemWarningBitfield);
        }
        int perRun = 1;
        if (recipe.m_OutputItems != null)
            foreach (RecipeTable.Recipe.ItemSpec spec in recipe.m_OutputItems)
                if (spec.m_Item == type) perRun = Math.Max(1, spec.m_Quantity);
        var j = new Job(); j.Machine = machine; j.Req = r; j.Type = type; j.Remaining = Math.Min(want, perRun); j.Since = now;
        m_Jobs.Add(j);
        m_FrozenMachines.Add(machine.GetInstanceID());
        m_Mod.Log("job: '" + BlockName(machine) + "' makes " + type + " x" + j.Remaining + " for '" + BlockName(r.Fab) + "'" + (alreadyOnIt ? " (was already making it)" : "") + ".");
        return j.Remaining;
    }

    void RebuildFrozen()
    {
        m_FrozenMachines.Clear();
        foreach (Job j in m_Jobs)
            if (j.Machine != null) m_FrozenMachines.Add(j.Machine.GetInstanceID());
    }

    // A machine finished an item for a job: claim it for the job's requester.
    void WatchJobs(float now)
    {
        bool changed = false;
        for (int i = m_Jobs.Count - 1; i >= 0; i--)
        {
            Job j = m_Jobs[i];
            if (j.Machine == null || !m_Reqs.ContainsValue(j.Req)) { m_Jobs.RemoveAt(i); changed = true; continue; }
            ModuleItemHolder.Stack output = OutputStack(j.Machine);
            if (output == null) continue;
            foreach (Visible v in output.items)
            {
                if (j.Remaining <= 0) break;
                if (v == null || !v.isActive || m_Claims.ContainsKey(v.ID) || v.m_ItemType != j.Type) continue;
                var cl = new Claim(); cl.Item = v; cl.Type = j.Type; cl.Req = j.Req; cl.LastMove = now;
                m_Claims[v.ID] = cl;
                j.Remaining--;
            }
            if (j.Remaining <= 0) { m_Jobs.RemoveAt(i); changed = true; }
        }
        if (changed) RebuildFrozen();
    }

    // ------------------------------------------------------------------ moving claimed items
    void MoveClaims(float now)
    {
        m_ToRemove.Clear();
        foreach (KeyValuePair<int, Claim> kv in m_Claims)
        {
            Claim c = kv.Value;
            Visible item = c.Item;
            if (item == null || !item.isActive || !m_Reqs.ContainsValue(c.Req)) { m_ToRemove.Add(kv.Key); continue; }
            ModuleItemHolder.Stack s = item.holderStack;
            if (s == null)
            {
                if (now - c.LastMove > ClaimStuckSeconds) m_ToRemove.Add(kv.Key);
                continue; // between two stacks
            }
            if (c.Req.Inputs.Contains(s))
            {
                m_ToRemove.Add(kv.Key);
                m_Delivered++;
                continue;
            }
            EnsureDistances(c.Req);
            int d;
            if (!c.Req.Dist.TryGetValue(s, out d)) { m_ToRemove.Add(kv.Key); continue; } // left our map
            ModuleItemHolder.Stack next = NextHop(c.Req, s, d, item);
            if (next != null)
            {
                ModuleItemHolder.AcceptResult res = next.Take(item, false, false);
                if (res.IsSuccess) { c.LastMove = now; continue; }
                m_MoveFails++;
            }
            if (now - c.LastMove > ClaimStuckSeconds) m_ToRemove.Add(kv.Key);
        }
        foreach (int id in m_ToRemove)
            m_Claims.Remove(id);
    }

    ModuleItemHolder.Stack NextHop(Requester r, ModuleItemHolder.Stack s, int d, Visible item)
    {
        ModuleItemHolder.Stack[] nbs = s.connectedNeighbourStacks;
        if (nbs == null) return null;
        foreach (ModuleItemHolder.Stack nb in nbs)
        {
            if (nb == null) continue;
            int nd;
            if (!r.Dist.TryGetValue(nb, out nd) || nd >= d) continue;
            Node n;
            bool ok = r.Inputs.Contains(nb) || (m_Nodes.TryGetValue(nb, out n) && IsPassThrough(n));
            if (!ok) continue;
            if (nb.CanAccept(item, s, ModuleItemHolder.PassType.Pass).IsSuccess)
                return nb;
        }
        return null;
    }

    void DropClaimsOf(Requester r)
    {
        m_ToRemove.Clear();
        foreach (KeyValuePair<int, Claim> kv in m_Claims)
            if (kv.Value.Req == r) m_ToRemove.Add(kv.Key);
        foreach (int id in m_ToRemove)
            m_Claims.Remove(id);
    }

    // ------------------------------------------------------------------ filters
    // Frozen machine: only takes the inputs its recipe still misses.
    public bool AllowAccept(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        if (item == null) return true;
        Node n;
        if (!m_Nodes.TryGetValue(to, out n) || n.Kind != Kind.Machine || n.Machine == null) return true;
        if (!m_FrozenMachines.Contains(n.Machine.GetInstanceID())) return true;
        if (n.IsMachineOutput) return true;
        List<ItemTypeInfo> remaining = n.Machine.InputsRemaining;
        return remaining != null && item.m_ItemType != null && remaining.Contains(item.m_ItemType);
    }

    // Claimed items only move closer to their requester. Silos and frozen machines keep
    // unclaimed items that some requester is still missing (they get claimed on the next ask).
    public bool AllowRelease(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        if (item == null) return true;
        if (pass != ModuleItemHolder.PassType.Pass && pass != ModuleItemHolder.PassType.Test) return true;
        Claim c;
        if (m_Claims.TryGetValue(item.ID, out c))
        {
            if (to == null) return true;
            if (c.Req.Inputs.Contains(to)) return true;
            if (c.Req.Dist == null) return true;
            int df, dt;
            if (!c.Req.Dist.TryGetValue(from, out df) || !c.Req.Dist.TryGetValue(to, out dt)) return false;
            return dt < df;
        }
        Node n;
        if (!m_Nodes.TryGetValue(from, out n)) return true;
        bool keeper = n.Kind == Kind.Silo
            || (n.Kind == Kind.Machine && n.IsMachineOutput && n.Machine != null && m_FrozenMachines.Contains(n.Machine.GetInstanceID()));
        if (!keeper) return true;
        return item.m_ItemType == null || !m_Demand.Contains(item.m_ItemType);
    }

    static string BlockName(ModuleItemConsume m)
    {
        return m != null && m.block != null ? m.block.name : "?";
    }
}
