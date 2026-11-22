// FabricatorRouting 1.3.0: helps the game's own item routing on big bases.
//  - Machines missing inputs force-pull them from the conveyors next to them (TechRouter).
//  - Machines stuck on the same missing inputs get an idle factory ordered to make them.
//  - The game's item search no longer re-walks the same conveyors until its 1,000,000-step cap
//    ("Recursion error in item list request search", 3+ s frames): see SearchDedup.cs.
//  - 1.2.0: one search branch per factory/filter, crafts finished after a reload, searches rebuilt once the mod starts.
//  - 1.2.1-dev: plain blocks no longer rebuild every search; factory branches that can never be used are cut.
//  - 1.2.2-dev: no factory cut at the root (it stopped orders after a reload); stuck lines show each factory's state.
//  - 1.2.5-dev: GameFixes (Harmony): autosave every 5 minutes, Tech Manager thumbnails no longer log ~1,800 errors.
//  - 1.2.6-dev: dev tools removed (spike recorder, profiler).
//  - 1.3.0: release of the above (lighter search rebuilds, 5 min autosave, quiet Tech Manager).
// Design: docs/routing-design.md. Routing uses public game hooks and reflection; Harmony only for GameFixes.
// C# 5 only (the compiler built into Windows): no $"", no ?., no => members.

using System;
using System.Collections.Generic;
using UnityEngine;

public class FabricatorRoutingMod : ModBase
{
    // Filled in from mod.json by the mod manager's build step.
    public const string Version = "__MOD_VERSION__";
    public const string Tag = "[FabricatorRouting] ";

    // The active instance, used by the item filters registered on blocks. Filters stay
    // registered on blocks for the whole game session (there is no public "remove"), so
    // they look this up and do nothing while the mod is not active.
    public static FabricatorRoutingMod Current;

    readonly Dictionary<int, TechRouter> m_Routers = new Dictionary<int, TechRouter>();
    readonly List<int> m_Gone = new List<int>();
    readonly HashSet<int> m_Seen = new HashSet<int>();
    float m_NextScan;
    int m_ErrorCount;
    int m_LogCount;
    const int MaxLogs = 400;

    public override void Init()
    {
        Current = this;
        DedupSearchHandler.Enabled = true;
        Debug.Log(Tag + "v" + Version + " loaded (" + (Version.Contains("-dev") ? "development build" : "release") + ").");
        HarmonyLoader.Hook();
        try { StartFixes(); }
        catch (Exception e) { Debug.LogError(Tag + "game fixes could not start (0Harmony.dll missing?): " + e.GetType().Name + ": " + e.Message); }
    }

    // separate method: if 0Harmony.dll can't load, only this call fails (when it is compiled)
    void StartFixes() { GameFixes.Install(Log); }
    void StopFixes() { GameFixes.Uninstall(); }

    public override void DeInit()
    {
        try { StopFixes(); } catch { }
        GameFixes.RestoreAutoSave();
        DedupSearchHandler.Enabled = false;   // wrapped handlers stay on blocks and just pass through
        foreach (TechRouter r in m_Routers.Values)
            r.Shutdown();
        m_Routers.Clear();
        if (Current == this)
            Current = null;
        Debug.Log(Tag + "v" + Version + " unloaded.");
    }

    public void Log(string msg)
    {
        if (m_LogCount >= MaxLogs)
            return;
        m_LogCount++;
        Debug.Log(Tag + msg + (m_LogCount == MaxLogs ? " (log limit reached, further lines dropped)" : ""));
    }

    public void LogError(string where, Exception e)
    {
        if (m_ErrorCount++ < 10)
            Debug.LogError(Tag + where + ": " + e);
    }

    static bool IsClientOnly()
    {
        ManNetwork net = Singleton.Manager<ManNetwork>.inst;
        return net != null && net.IsMultiplayer() && !net.IsServer;
    }

    public override void Update()
    {
        try
        {
            if (IsClientOnly())
                return;
            GameFixes.Tick(Log);
            float now = Time.unscaledTime;
            if (now >= m_NextScan)
            {
                m_NextScan = now + 2f;
                ScanTechs();
            }
            foreach (TechRouter r in m_Routers.Values)
                r.Tick(now);
        }
        catch (Exception e)
        {
            LogError("update", e);
        }
    }

    // Keep one router per tech of the player's team that has at least one fabricator.
    void ScanTechs()
    {
        ManTechs techs = Singleton.Manager<ManTechs>.inst;
        ManPlayer player = Singleton.Manager<ManPlayer>.inst;
        if (techs == null || player == null)
            return;
        int team = player.PlayerTeam;
        m_Seen.Clear();
        foreach (Tank tech in techs.CurrentTechs)
        {
            if (tech == null || tech.Team != team || tech.blockman == null || tech.Holders == null)
                continue;
            bool hasConsumer = false;
            foreach (ModuleItemConsume c in tech.blockman.IterateBlockComponents<ModuleItemConsume>())
            {
                if (c != null) { hasConsumer = true; break; }
            }
            if (!hasConsumer)
                continue;
            int id = tech.GetInstanceID();
            m_Seen.Add(id);
            if (!m_Routers.ContainsKey(id))
            {
                m_Routers[id] = new TechRouter(this, tech);
                Log("routing tech '" + tech.name + "'.");
            }
        }
        m_Gone.Clear();
        foreach (KeyValuePair<int, TechRouter> kv in m_Routers)
            if (!m_Seen.Contains(kv.Key) || !kv.Value.IsValid)
                m_Gone.Add(kv.Key);
        foreach (int id in m_Gone)
        {
            m_Routers[id].Shutdown();
            m_Routers.Remove(id);
        }
    }

    // ---- filters (called by the game for every block we registered on)

    public static bool AcceptFilter(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        FabricatorRoutingMod mod = Current;
        if (mod == null || to == null || to.myHolder == null)
            return true;
        try
        {
            TechRouter r = mod.RouterFor(to.myHolder);
            return r == null || r.AllowAccept(item, from, to, pass);
        }
        catch (Exception e)
        {
            mod.LogError("accept filter", e);
            return true;
        }
    }

    public static bool ReleaseFilter(Visible item, ModuleItemHolder.Stack from, ModuleItemHolder.Stack to, ModuleItemHolder.PassType pass)
    {
        FabricatorRoutingMod mod = Current;
        if (mod == null || from == null || from.myHolder == null)
            return true;
        try
        {
            TechRouter r = mod.RouterFor(from.myHolder);
            return r == null || r.AllowRelease(item, from, to, pass);
        }
        catch (Exception e)
        {
            mod.LogError("release filter", e);
            return true;
        }
    }

    TechRouter RouterFor(ModuleItemHolder holder)
    {
        Tank tech = holder.block != null ? holder.block.tank : null;
        if (tech == null)
            return null;
        TechRouter r;
        return m_Routers.TryGetValue(tech.GetInstanceID(), out r) ? r : null;
    }
}
