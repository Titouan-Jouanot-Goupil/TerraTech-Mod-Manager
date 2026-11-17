// Starter TerraTech code mod. C# 5 only (the compiler built into Windows).
using UnityEngine;

public class MyMod : ModBase
{
    public const string Version = "__MOD_VERSION__";

    public override void Init()
    {
        Debug.Log("[MyMod] v" + Version + " loaded.");
    }

    public override void DeInit()
    {
        Debug.Log("[MyMod] v" + Version + " unloaded.");
    }

    // Called every frame while the mod is active.
    public override void Update()
    {
    }
}
