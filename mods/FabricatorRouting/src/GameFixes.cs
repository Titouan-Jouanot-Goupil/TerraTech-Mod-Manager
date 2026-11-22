// 1.2.5-dev: small fixes to the game's own code (Harmony).
//
// Tech Manager thumbnails. Opening the Tech Manager (UITechManagerHUD.Show) renders every tech:
// ManScreenshot.CreateRenderableTech spawns a copy of the tech from its saved data. For each
// item held in a silo or on a belt, ModuleItemHolder.OnSerialize looks the item up
// (ManSaveGame.LookupSerializedVisible), fails (the copy has no items), and logs an error with a
// full stack trace: ~1,800 errors per opening on the player's base, a long freeze. The picture
// doesn't show held items anyway, so the game's log is muted while the copy is built.

using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

public static class GameFixes
{
    static object s_Harmony;   // a Harmony, typed object so this class loads even without 0Harmony.dll
    public static int Muted;

    public static void Install(Action<string> log)
    {
        if (s_Harmony != null) return;
        var harmony = new Harmony("fabricatorrouting.fixes");
        s_Harmony = harmony;
        MethodInfo target = typeof(ManScreenshot).GetMethod("CreateRenderableTech", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (target == null) { log("fix: ManScreenshot.CreateRenderableTech not found, thumbnail log not muted."); return; }
        harmony.Patch(target,
            new HarmonyMethod(typeof(GameFixes).GetMethod("MutePre", BindingFlags.Static | BindingFlags.NonPublic)),
            null, null,
            new HarmonyMethod(typeof(GameFixes).GetMethod("MuteFinalizer", BindingFlags.Static | BindingFlags.NonPublic)));
        log("fix: tech thumbnails (Tech Manager) no longer log an error per held item.");
    }

    public static void Uninstall()
    {
        if (s_Harmony == null) return;
        try { ((Harmony)s_Harmony).UnpatchAll("fabricatorrouting.fixes"); } catch { }
        s_Harmony = null;
    }

    // Autosave every 5 minutes instead of every minute (player's choice, 2026-11-22).
    // The 1.2.4-dev profiler: a ~135 ms spike every 60.1 s was ManSaveGame.Save (autosave), and it
    // made 25-32 MB of garbage each time: ~80% of the heap growth (112 vs 28 MB/min), i.e. most
    // of the 300-800 ms garbage collections. The game has no menu option for it:
    // ManGameMode.SetAutoSaveTime exists but nothing calls it, so the interval stays at the
    // default. Set once per game session, as soon as ManGameMode exists.
    public const float AutoSaveSeconds = 300f;
    static bool s_AutoSaveSet;
    static float s_OriginalAutoSave = -1f;
    static readonly FieldInfo s_AutoSaveField = typeof(ManGameMode).GetField("m_AutoSaveTimeSec", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static void Tick(Action<string> log)
    {
        if (s_AutoSaveSet) return;
        ManGameMode gm = Singleton.Manager<ManGameMode>.inst;
        if (gm == null) return;
        s_AutoSaveSet = true;
        if (s_AutoSaveField != null) s_OriginalAutoSave = (float)s_AutoSaveField.GetValue(gm);
        gm.SetAutoSaveTime(AutoSaveSeconds);
        log("fix: autosave every " + (int)(AutoSaveSeconds / 60f) + " minutes instead of every minute (each autosave is a ~135 ms spike and ~30 MB of garbage).");
    }

    public static void RestoreAutoSave()
    {
        ManGameMode gm = Singleton.Manager<ManGameMode>.inst;
        if (s_AutoSaveSet && gm != null && s_OriginalAutoSave >= 0f) gm.SetAutoSaveTime(s_OriginalAutoSave);
        s_AutoSaveSet = false;
    }

    static void MutePre(out bool __state)
    {
        __state = Debug.unityLogger.logEnabled;
        Debug.unityLogger.logEnabled = false;
        Muted++;
    }

    // runs even if the game's method throws, so the log always comes back
    static Exception MuteFinalizer(Exception __exception, bool __state)
    {
        Debug.unityLogger.logEnabled = __state;
        return __exception;
    }
}
