// FabricatorRefresh: every few seconds, makes each working fabricator on your techs
// rebuild its item requests, the same thing that removing and re-adding the fabricator does.
// Plain ModBase mod: no Harmony. UpdateItemRequests is private, so it is called by reflection.
// Written for the old C# 5 compiler that ships with Windows (no $"", no ?.).

using System;
using System.Reflection;
using UnityEngine;

public class FabricatorRefreshMod : ModBase
{
    // Filled in from mod.json by the mod manager's build step.
    public const string Version = "__MOD_VERSION__";

    // Seconds between two refreshes.
    const float IntervalSeconds = 3f;

    const string Tag = "[FabricatorRefresh] ";

    static readonly MethodInfo s_UpdateItemRequests = typeof(ModuleItemConsume).GetMethod(
        "UpdateItemRequests", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    float m_NextRefresh;
    bool m_ReportedFirstRefresh;
    int m_ErrorCount;

    public override void Init()
    {
        Debug.Log(Tag + "v" + Version + " loaded. Refresh every " + IntervalSeconds + "s. UpdateItemRequests found: " + (s_UpdateItemRequests != null));
    }

    public override void DeInit()
    {
        Debug.Log(Tag + "v" + Version + " unloaded.");
    }

    public override void Update()
    {
        if (s_UpdateItemRequests == null || Time.unscaledTime < m_NextRefresh)
            return;
        m_NextRefresh = Time.unscaledTime + IntervalSeconds;

        try
        {
            RefreshAll();
        }
        catch (Exception e)
        {
            // Never let an error spam the log or break the game: report the first few, then stay quiet.
            if (m_ErrorCount++ < 5)
                Debug.LogError(Tag + "refresh failed: " + e);
        }
    }

    static bool IsClientOnly()
    {
        ManNetwork net = Singleton.Manager<ManNetwork>.inst;
        return net != null && net.IsMultiplayer() && !net.IsServer;
    }

    void RefreshAll()
    {
        ManTechs techs = Singleton.Manager<ManTechs>.inst;
        ManPlayer player = Singleton.Manager<ManPlayer>.inst;
        if (techs == null || player == null || IsClientOnly())
            return;

        int team = player.PlayerTeam;
        int refreshed = 0;
        int techCount = 0;
        foreach (Tank tech in techs.CurrentTechs)
        {
            if (tech == null || tech.Team != team || tech.blockman == null)
                continue;
            bool any = false;
            foreach (ModuleItemConsume fab in tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                // "Working" = a recipe is selected. Idle fabricators are left alone.
                if (fab == null || fab.Recipe == null)
                    continue;
                s_UpdateItemRequests.Invoke(fab, null);
                refreshed++;
                any = true;
            }
            if (any)
                techCount++;
        }

        if (!m_ReportedFirstRefresh && refreshed > 0)
        {
            m_ReportedFirstRefresh = true;
            Debug.Log(Tag + "first refresh: " + refreshed + " working fabricator(s) on " + techCount + " tech(s).");
        }
    }
}
