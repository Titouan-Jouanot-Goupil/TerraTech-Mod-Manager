// FabricatorRouting 1.0.0: helps the game's own item routing, whose search fails
// on big bases ("Recursion error in item list request search"). Since 0.7.0-dev the only thing
// it does: machines missing inputs force-pull them from the conveyors next to them.
// Design: docs/routing-design.md. No Harmony: only public game hooks (Stack.CanAccept/Take).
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

    // ---- lag spike detector (1.0.2-dev): a slow frame is logged with how long the mod took
    // in it and whether the game's own search failed ("Recursion error…") around it.
    const float SpikeSeconds = 0.1f;
    const int MaxSpikeLogs = 60;
    readonly System.Diagnostics.Stopwatch m_Watch = new System.Diagnostics.Stopwatch();
    double m_ModMsLastFrame, m_ModMsThisFrame;
    int m_SearchErrorFrame = -10, m_SearchErrorsRecent, m_SpikeLogs;
    int m_LastUpdateFrame = -1;

    void OnLogMessage(string text, string stackTrace, LogType type)
    {
        if (text != null && text.StartsWith("Recursion error in item list request search"))
        {
            if (Time.frameCount - m_SearchErrorFrame > 1) m_SearchErrorsRecent = 0;
            m_SearchErrorFrame = Time.frameCount;
            m_SearchErrorsRecent++;
        }
    }

    void CheckSpike()
    {
        int frame = Time.frameCount;
        if (frame == m_LastUpdateFrame) return;
        m_LastUpdateFrame = frame;
        m_ModMsLastFrame = m_ModMsThisFrame;
        m_ModMsThisFrame = 0;
        float dt = Time.unscaledDeltaTime;   // length of the previous frame
        if (dt < SpikeSeconds || m_SpikeLogs >= MaxSpikeLogs || Time.unscaledTime < 20f) return;
        m_SpikeLogs++;
        bool search = frame - m_SearchErrorFrame <= 1;
        Log("lag spike: frame took " + Mathf.RoundToInt(dt * 1000f) + " ms; mod used " + m_ModMsLastFrame.ToString("0.0") + " ms; game search failures around it: "
            + (search ? m_SearchErrorsRecent.ToString() : "0") + (m_SpikeLogs == MaxSpikeLogs ? " (spike log limit reached)" : "") + ".");
    }

    // Ctrl+Shift+D (1.1.2-dev): turn the search fix (DedupSearchHandler) off or on in game, and
    // make every machine search again, to see whether a problem comes from the fix.
    void CheckTestSwitch()
    {
        bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        if (!ctrl || !shift || !Input.GetKeyDown(KeyCode.D)) return;
        DedupSearchHandler.Enabled = !DedupSearchHandler.Enabled;
        int n = 0;
        foreach (TechRouter r in m_Routers.Values) n += r.RebuildAllSearches();
        Log("test switch (Ctrl+Shift+D): search fix " + (DedupSearchHandler.Enabled ? "ON" : "OFF") + "; " + n + " machine search(es) will rebuild.");
    }

    public override void Init()
    {
        Current = this;
        DedupSearchHandler.Enabled = true;
        Application.logMessageReceived -= OnLogMessage;
        Application.logMessageReceived += OnLogMessage;
        Debug.Log(Tag + "v" + Version + " loaded (" + (Version.Contains("-dev") ? "development build" : "release") + ").");
    }

    public override void DeInit()
    {
        Application.logMessageReceived -= OnLogMessage;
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
            CheckSpike();
            if (IsClientOnly())
                return;
            CheckTestSwitch();
            m_Watch.Reset();
            m_Watch.Start();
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
        finally
        {
            if (m_Watch.IsRunning) { m_Watch.Stop(); m_ModMsThisFrame += m_Watch.Elapsed.TotalMilliseconds; }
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
