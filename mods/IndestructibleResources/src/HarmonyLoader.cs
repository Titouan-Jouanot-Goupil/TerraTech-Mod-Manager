// Makes 0Harmony.dll (shipped next to this mod's DLL, see "references" in mod.json) loadable:
// the game loads the mod DLL but may not look in the mod folder for its dependencies.

using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace IndestructibleResources
{
public static class HarmonyLoader
{
    static bool s_Hooked;
    public static string FoundAt;

    public static void Hook()
    {
        if (s_Hooked) return;
        s_Hooked = true;
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    public static void Unhook()
    {
        if (!s_Hooked) return;
        s_Hooked = false;
        AppDomain.CurrentDomain.AssemblyResolve -= Resolve;
    }

    static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        if (!args.Name.StartsWith("0Harmony")) return null;
        foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name == "0Harmony") return a;
        foreach (string dir in Candidates())
        {
            try
            {
                string p = Path.Combine(dir, "0Harmony.dll");
                if (File.Exists(p)) { FoundAt = p; return Assembly.LoadFrom(p); }
            }
            catch { }
        }
        return null;
    }

    static string[] Candidates()
    {
        string own = null;
        try { own = Path.GetDirectoryName(typeof(HarmonyLoader).Assembly.Location); } catch { }
        string game = Path.GetDirectoryName(Application.dataPath);
        return new[]
        {
            own ?? "",
            Path.Combine(Path.Combine(game, "LocalMods"), "IndestructibleResources"),
            Path.Combine(game, "LocalMods"),
        };
    }
}
}
