// One router per tech. Design: docs/routing-design.md.
//
// 0.7.0-dev, player's rule: everything else is removed, the game's own workflow does the rest.
// The mod does one thing only: a machine (fabricator, component factory, refinery...) that has
// a recipe and misses inputs FORCE-PULLS the items it misses from the conveyors directly
// connected to its input stacks, up to its missing count. No jobs, no silo logic, no filters,
// no route map, no reservations.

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
            if (m != null) PullFor(m);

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
