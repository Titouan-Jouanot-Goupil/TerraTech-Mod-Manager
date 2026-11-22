// IndestructibleResources 1.0.0: loose resource chunks (ore, refined chunks, crystals lying on the
// ground, on belts or in silos) can't be destroyed by shooting them. Rocks, trees and crystal
// nodes still break and drop chunks, so mining works as usual.
//
// From the game's IL: every hit goes through Damageable.TryToDamage. A chunk is a Visible with a
// ResourcePickup component, and its Damageable destroys it on death (ResourcePickup.OnPool sets
// destroyOnDeath and subscribes OnFatalDamage). A Harmony prefix answers "0 damage" for those.
// C# 5 only (the compiler built into Windows).

using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IndestructibleResources
{
    public class IndestructibleResourcesMod : ModBase
    {
        public const string Version = "__MOD_VERSION__";
        public const string Tag = "[IndestructibleResources] ";
        public static bool Active;
        public static int Blocked;
        float m_NextReport;

        public override void Init()
        {
            Active = true;
            HarmonyLoader.Hook();
            try { Patch(); }
            catch (Exception e) { Debug.LogError(Tag + "could not patch the game (0Harmony.dll missing?): " + e.GetType().Name + ": " + e.Message); }
            Debug.Log(Tag + "v" + Version + " loaded: loose chunks can't be destroyed.");
        }

        public override void DeInit()
        {
            Active = false;   // the patch stays but lets everything through
            try { Unpatch(); } catch { }
            Debug.Log(Tag + "v" + Version + " unloaded.");
        }

        public override void Update()
        {
            if (Blocked > 0 && Time.unscaledTime >= m_NextReport)
            {
                m_NextReport = Time.unscaledTime + 60f;
                Debug.Log(Tag + "blocked " + Blocked + " hits on loose chunks in the last minute.");
                Blocked = 0;
            }
        }

        static object s_Harmony;

        static void Patch()
        {
            if (s_Harmony != null) return;
            var harmony = new Harmony("indestructibleresources");
            s_Harmony = harmony;
            MethodInfo target = typeof(Damageable).GetMethod("TryToDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (target == null) { Debug.LogError(Tag + "Damageable.TryToDamage not found; chunks stay destructible."); return; }
            harmony.Patch(target, new HarmonyMethod(typeof(IndestructibleResourcesMod).GetMethod("TryToDamagePrefix", BindingFlags.Static | BindingFlags.NonPublic)));
        }

        static void Unpatch()
        {
            if (s_Harmony == null) return;
            ((Harmony)s_Harmony).UnpatchAll("indestructibleresources");
            s_Harmony = null;
        }

        // false = skip the game's method; the hit does 0 damage
        static bool TryToDamagePrefix(Damageable __instance, ref float __result)
        {
            if (!Active || __instance == null) return true;
            if (__instance.GetComponent<ResourcePickup>() == null) return true;
            __result = 0f;
            Blocked++;
            return false;
        }
    }
}
