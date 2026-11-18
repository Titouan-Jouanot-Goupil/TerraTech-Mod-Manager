// One router per tech. Design: docs/routing-design.md.
//
// 0.7.0-dev, player's rule: everything else is removed, the game's own workflow does the rest.
// The mod does one thing only: a machine (fabricator, component factory, refinery...) that has
// a recipe and misses inputs FORCE-PULLS the items it misses from the conveyors directly
// connected to its input stacks, up to its missing count. No jobs, no silo logic, no filters,
// no route map, no reservations.
// 0.7.1-dev adds one nudge: a machine stuck on the same missing inputs for 20 s gets its game
// search refreshed, and an idle factory is asked for any missing type nobody is making.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

public class TechRouter
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly FieldInfo s_InputStacks = typeof(ModuleItemConsume).GetField("m_InputStacks", Any);

    readonly FabricatorRoutingMod m_Mod;
    readonly Tank m_Tech;
    int m_LastHeartbeat = -1;
    int m_Pulled, m_Forced, m_Failed;
    readonly Dictionary<string, int> m_FailReasons = new Dictionary<string, int>();
    float m_NextSummary;

    // scratch
    readonly Dictionary<ItemTypeInfo, int> m_Missing = new Dictionary<ItemTypeInfo, int>();
    readonly List<Visible> m_Items = new List<Visible>();

    public TechRouter(FabricatorRoutingMod mod, Tank tech)
    {
        m_Mod = mod;
        m_Tech = tech;
    }

    public bool IsValid { get { return m_Tech != null && m_Tech.blockman != null && m_Tech.Holders != null; } }

    public void Shutdown() { }

    public void Tick(float now)
    {
        if (!IsValid) return;
        int hb = m_Tech.Holders.HeartbeatCount;   // work in step with the game's item passing
        if (hb == m_LastHeartbeat) return;
        m_LastHeartbeat = hb;

        foreach (ModuleItemConsume m in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            if (m != null) { PullFor(m); WatchProgress(m, now); }

        if (now >= m_NextSummary)
        {
            m_NextSummary = now + 30f;
            if (m_Pulled > 0 || m_Failed > 0)
            {
                var sb = new StringBuilder();
                sb.Append("tech '").Append(m_Tech.name).Append("', last 30s: pulled ").Append(m_Pulled)
                  .Append(" (forced ").Append(m_Forced).Append("), failed ").Append(m_Failed);
                if (m_Failed > 0)
                {
                    sb.Append(" [");
                    bool first = true;
                    foreach (KeyValuePair<string, int> kv in m_FailReasons)
                    {
                        if (!first) sb.Append(", ");
                        sb.Append(kv.Key).Append(" x").Append(kv.Value);
                        first = false;
                    }
                    sb.Append(']');
                }
                m_Mod.Log(sb.Append('.').ToString());
            }
            m_Pulled = m_Forced = m_Failed = 0;
            m_FailReasons.Clear();
        }
    }

    void PullFor(ModuleItemConsume m)
    {
        if (m.Recipe == null) return;
        List<ItemTypeInfo> remaining = m.InputsRemaining;
        if (remaining == null || remaining.Count == 0) return;
        ModuleItemHolder.Stack[] inputs = s_InputStacks != null ? s_InputStacks.GetValue(m) as ModuleItemHolder.Stack[] : null;
        if (inputs == null) return;

        // missing = remaining inputs minus what already sits in its input stacks
        m_Missing.Clear();
        foreach (ItemTypeInfo t in remaining)
        {
            int c; m_Missing.TryGetValue(t, out c); m_Missing[t] = c + 1;
        }
        foreach (ModuleItemHolder.Stack s in inputs)
            if (s != null)
                foreach (Visible v in s.items)
                {
                    int c;
                    if (v != null && v.m_ItemType != null && m_Missing.TryGetValue(v.m_ItemType, out c)) m_Missing[v.m_ItemType] = c - 1;
                }

        foreach (ModuleItemHolder.Stack input in inputs)
        {
            if (input == null || input.connectedNeighbourStacks == null) continue;
            foreach (ModuleItemHolder.Stack nb in input.connectedNeighbourStacks)
            {
                // only conveyors next to the machine
                if (nb == null || nb.myHolder == null || nb.myHolder == input.myHolder || nb.myHolder.Conveyor == null) continue;
                m_Items.Clear();
                foreach (Visible v in nb.items)
                {
                    int c;
                    if (v != null && v.isActive && v.m_ItemType != null && m_Missing.TryGetValue(v.m_ItemType, out c) && c > 0)
                        m_Items.Add(v);
                }
                foreach (Visible v in m_Items)
                {
                    int c;
                    if (!m_Missing.TryGetValue(v.m_ItemType, out c) || c <= 0) continue;
                    if (!ForcePull(input, v, nb)) continue;
                    m_Missing[v.m_ItemType] = c - 1;
                    m_Pulled++;
                }
            }
        }
    }

    // ------------------------------------------------------------------ nudging stalled machines
    // 0.7.1-dev: the game's search for what to ask the factories fails on big bases ("Recursion
    // error in item list request search"), so a fabricator can get its first components and
    // never ask for the last one. When a machine with a recipe has made no progress (same
    // missing inputs) for StallSeconds, nudge the game, at most once per NudgeEverySeconds:
    //  1. flag that machine's search as dirty, so the game rebuilds it on its next heartbeat;
    //  2. for each missing type no machine on the tech is making, ask one idle machine that can
    //     make it (MakeRecipeRequest, the game's own order).
    const float StallSeconds = 20f;
    const float NudgeEverySeconds = 60f;
    static readonly FieldInfo s_ItemListRequest = typeof(ModuleItemConsume).GetField("m_ItemListRequest", Any);

    class Watch { public string Need; public float Since; public float LastNudge = -1000f; }
    readonly Dictionary<int, Watch> m_Watches = new Dictionary<int, Watch>();

    void WatchProgress(ModuleItemConsume m, float now)
    {
        int id = m.GetInstanceID();
        List<ItemTypeInfo> remaining = m.Recipe != null ? m.InputsRemaining : null;
        if (remaining == null || remaining.Count == 0) { m_Watches.Remove(id); return; }
        var sb = new StringBuilder();
        foreach (ItemTypeInfo t in remaining) sb.Append(t).Append(';');
        string need = sb.ToString();
        Watch w;
        if (!m_Watches.TryGetValue(id, out w)) { w = new Watch(); m_Watches[id] = w; }
        if (w.Need != need) { w.Need = need; w.Since = now; return; }   // progress: restart the clock
        if (now - w.Since < StallSeconds || now - w.LastNudge < NudgeEverySeconds) return;
        w.LastNudge = now;
        Nudge(m, remaining);
    }

    void Nudge(ModuleItemConsume m, List<ItemTypeInfo> remaining)
    {
        var report = new StringBuilder("nudge: ").Append(BlockName(m)).Append(" stuck missing");
        try
        {
            ItemListRequest req = s_ItemListRequest != null ? s_ItemListRequest.GetValue(m) as ItemListRequest : null;
            if (req != null) req.FlagStructureAsDirty();
        }
        catch (Exception e) { m_Mod.LogError("refresh search", e); }

        var done = new HashSet<ItemTypeInfo>();
        foreach (ItemTypeInfo type in remaining)
        {
            if (!done.Add(type)) continue;
            report.Append(' ').Append(type);
            if (SomeoneMakes(type)) { report.Append(" (being made)"); continue; }
            ModuleItemConsume maker = null;
            foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                if (f == null || f == m || f.Recipe != null || !f.ConvertsToType(type)) continue;
                RecipeTable.Recipe recipe = f.GetRecipeProducing(type);
                if (recipe == null || !f.CanAcceptRecipeRequest(recipe)) continue;
                try { f.MakeRecipeRequest(recipe, m.WantedItemWarningBitfield); maker = f; break; }
                catch (Exception e) { m_Mod.LogError("make recipe request", e); }
            }
            report.Append(maker != null ? " (asked " + BlockName(maker) + ")" : " (no idle machine can make it)");
        }
        m_Mod.Log(report.Append("; search refreshed.").ToString());
    }

    bool SomeoneMakes(ItemTypeInfo type)
    {
        foreach (ModuleItemConsume f in m_Tech.blockman.IterateBlockComponents<ModuleItemConsume>())
        {
            if (f == null || f.Recipe == null || f.Recipe.m_OutputItems == null) continue;
            foreach (RecipeTable.Recipe.ItemSpec spec in f.Recipe.m_OutputItems)
                if (spec != null && spec.m_Item == type) return true;
        }
        return false;
    }

    // Block names are per type ("GSO_ComponentFactory_323"), so add the position on the tech.
    static string BlockName(ModuleItemConsume m)
    {
        if (m == null || m.block == null) return "?";
        Vector3 p = m.block.transform.localPosition;
        return "'" + m.block.name + "' at (" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z) + ")";
    }

    // Take `v` into `to`; if the game's filters refuse it, take it anyway. Only real limits
    // stop it: full stack, wrong type, player holds it, item still moving (retried next heartbeat).
    bool ForcePull(ModuleItemHolder.Stack to, Visible v, ModuleItemHolder.Stack from)
    {
        ModuleItemHolder.AcceptResult res = to.CanAccept(v, from, ModuleItemHolder.PassType.Pass);
        if (res.IsSuccess)
        {
            res = to.Take(v, false, false);
            if (res.IsSuccess) return true;
        }
        if (res.FailReason == ModuleItemHolder.ResultCode.AcceptFilterFail || res.FailReason == ModuleItemHolder.ResultCode.ReleaseFilterFail)
        {
            ModuleItemHolder.AcceptResult forced = to.Take(v, true, false);
            if (forced.IsSuccess) { m_Forced++; return true; }
            res = forced;
        }
        if (res.FailReason == ModuleItemHolder.ResultCode.ItemHoldBlocked) return false;   // still moving: next heartbeat
        m_Failed++;
        string key = res.FailReason.ToString();
        int n; m_FailReasons.TryGetValue(key, out n); m_FailReasons[key] = n + 1;
        return false;
    }

    // Filters registered by earlier builds in this game session stay on the blocks: just say yes.
    public bool AllowAccept(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass) { return true; }
    public bool AllowRelease(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass) { return true; }
}
