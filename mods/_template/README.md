# Starter code mod

1. Copy this folder to `mods/<ModName>` (no spaces). The folder name becomes the DLL name, the bundle name and the folder name in `TerraTech\LocalMods\`.
2. Set `display` and `version` in `mod.json`. The build puts that version into the code wherever it finds `__MOD_VERSION__`.
3. Write your code in `src/*.cs` (C# 5 only, see the traps section of the guide).
4. Run `Mod Manager.bat` and turn the mod ON. It compiles the DLL and writes the `_bundle` file for you.

Folders starting with `_` are ignored by the manager, so this one is never installed.

Read [the modding guide](../../docs/modding-terratech.md) first.
