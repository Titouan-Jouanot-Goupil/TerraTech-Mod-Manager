// FabricatorRefresh: unsticks fabricators whose resources circle on the conveyors without
// ever going in. It does automatically what removing and re-adding the fabricator does.
//
// When a working fabricator (recipe selected, items missing, not running) makes no progress
// for StuckSeconds, its whole tech is reset:
//   1. every item route on that tech is forgotten (TechHolders.m_RequestedItems: item ID ->
//      next conveyor hop). Items keep a stale route and loop past a fabricator that wants them.
//   2. each working fabricator's cached map of conveyor paths (ItemListRequest) is flagged
//      dirty, so it is rebuilt from the current layout,
//   3. each working fabricator asks for its items again (UpdateItemRequests).
// v0.1 only did step 3 every 3 s: tested in game, it did not help (see docs/modding-terratech.md).
//
// Plain ModBase mod, no Harmony. Private game members are reached by reflection; if a game
// update renames them, the mod logs which one is missing and skips that step.
// C# 5 only (the compiler built into Windows): no $"", no ?.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

public class FabricatorRefreshMod : ModBase
{
    // Filled in from mod.json by the mod manager's build step.
    public const string Version = "__MOD_VERSION__";

    const float CheckIntervalSeconds = 3f;   // how often fabricators are checked
    const float StuckSeconds = 12f;          // no progress for this long = stuck
    const float TechCooldownSeconds = 15f;   // minimum time between two resets of one tech
    const int MaxResetLogs = 30;             // reset lines written to the log (then silent)

    const string Tag = "[FabricatorRefresh] ";
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static readonly MethodInfo s_UpdateItemRequests = typeof(ModuleItemConsume).GetMethod("UpdateItemRequests", Any);
    static readonly FieldInfo s_ItemListRequest = typeof(ModuleItemConsume).GetField("m_ItemListRequest", Any);
    static readonly FieldInfo s_RequestedItems = typeof(TechHolders).GetField("m_RequestedItems", Any);

    class FabState
    {
        public int LastRemaining = -1;
        public float SinceTime;
        public float LastSeen;
    }

    readonly Dictionary<int, FabState> m_Fabs = new Dictionary<int, FabState>();   // by fabricator instance ID
    readonly Dictionary<int, float> m_LastTechReset = new Dictionary<int, float>(); // by tech instance ID
    readonly List<ModuleItemConsume> m_Working = new List<ModuleItemConsume>();
    readonly List<int> m_ToForget = new List<int>();
    float m_NextCheck;
    int m_ResetLogs;
    int m_ErrorCount;

    public override void Init()
    {
        Debug.Log(Tag + "v" + Version + " loaded. Check every " + CheckIntervalSeconds + "s, stuck after " + StuckSeconds + "s. Found: UpdateItemRequests="
            + (s_UpdateItemRequests != null) + " m_ItemListRequest=" + (s_ItemListRequest != null) + " m_RequestedItems=" + (s_RequestedItems != null));
    }

    public override void DeInit()
    {
        m_Fabs.Clear();
        m_LastTechReset.Clear();
        Debug.Log(Tag + "v" + Version + " unloaded.");
    }

    public override void Update()
    {
        if (Time.unscaledTime < m_NextCheck)
            return;
        m_NextCheck = Time.unscaledTime + CheckIntervalSeconds;
        try
        {
            CheckAll();
        }
        catch (Exception e)
        {
            // Never let an error spam the log or break the game: report the first few, then stay quiet.
            if (m_ErrorCount++ < 5)
                Debug.LogError(Tag + "check failed: " + e);
        }
    }

    static bool IsClientOnly()
    {
        ManNetwork net = Singleton.Manager<ManNetwork>.inst;
        return net != null && net.IsMultiplayer() && !net.IsServer;
    }

    void CheckAll()
    {
        ManTechs techs = Singleton.Manager<ManTechs>.inst;
        ManPlayer player = Singleton.Manager<ManPlayer>.inst;
        if (techs == null || player == null || IsClientOnly())
            return;

        float now = Time.unscaledTime;
        int team = player.PlayerTeam;
        foreach (Tank tech in techs.CurrentTechs)
        {
            if (tech == null || tech.Team != team || tech.blockman == null)
                continue;

            m_Working.Clear();
            int stuck = 0;
            foreach (ModuleItemConsume fab in tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                if (fab == null || fab.Recipe == null)
                    continue; // idle fabricators are left alone
                m_Working.Add(fab);
                if (IsStuck(fab, now))
                    stuck++;
            }
            if (stuck == 0)
                continue;

            int techId = tech.GetInstanceID();
            float last;
            if (m_LastTechReset.TryGetValue(techId, out last) && now - last < TechCooldownSeconds)
                continue;
            m_LastTechReset[techId] = now;
            ResetTech(tech, stuck, now);
        }
        ForgetOldFabricators(now);
    }

    // Stuck = waiting for items, not running, and the number of missing inputs has not
    // gone down for StuckSeconds.
    bool IsStuck(ModuleItemConsume fab, float now)
    {
        int id = fab.GetInstanceID();
        FabState st;
        if (!m_Fabs.TryGetValue(id, out st))
        {
            st = new FabState();
            m_Fabs[id] = st;
        }
        st.LastSeen = now;

        List<ItemTypeInfo> remaining = fab.InputsRemaining;
        int count = remaining != null ? remaining.Count : 0;
        bool waiting = fab.HasWantedItems && !fab.IsOperating && count > 0;
        if (!waiting || count != st.LastRemaining)
        {
            st.LastRemaining = waiting ? count : -1;
            st.SinceTime = now;
            return false;
        }
        return now - st.SinceTime >= StuckSeconds;
    }

    void ResetTech(Tank tech, int stuck, float now)
    {
        // 1. forget every item route on this tech
        int routes = -1;
        TechHolders holders = tech.Holders;
        if (holders != null && s_RequestedItems != null)
        {
            IDictionary requested = s_RequestedItems.GetValue(holders) as IDictionary;
            if (requested != null)
            {
                routes = requested.Count;
                requested.Clear();
            }
        }

        // 2 + 3. rebuild each working fabricator's path map and its requests
        int rebuilt = 0;
        foreach (ModuleItemConsume fab in m_Working)
        {
            if (s_ItemListRequest != null)
            {
                ItemListRequest req = s_ItemListRequest.GetValue(fab) as ItemListRequest;
                if (req != null)
                    req.FlagStructureAsDirty();
            }
            if (s_UpdateItemRequests != null)
                s_UpdateItemRequests.Invoke(fab, null);
            rebuilt++;

            FabState st;
            if (m_Fabs.TryGetValue(fab.GetInstanceID(), out st))
                st.SinceTime = now; // give it a fresh StuckSeconds before judging again
        }

        if (m_ResetLogs < MaxResetLogs)
        {
            m_ResetLogs++;
            Debug.Log(Tag + "reset tech '" + tech.name + "': " + stuck + " stuck fabricator(s), cleared "
                + (routes >= 0 ? routes.ToString() : "?") + " item route(s), rebuilt " + rebuilt + " fabricator(s)."
                + (m_ResetLogs == MaxResetLogs ? " (further resets not logged)" : ""));
        }
    }

    void ForgetOldFabricators(float now)
    {
        m_ToForget.Clear();
        foreach (KeyValuePair<int, FabState> kv in m_Fabs)
            if (now - kv.Value.LastSeen > 60f)
                m_ToForget.Add(kv.Key);
        foreach (int id in m_ToForget)
            m_Fabs.Remove(id);
    }
}
