# TerraTech Mod Manager

Turns personal TerraTech code mods on and off with one double-click. It builds each mod (DLL + the `_bundle` file TerraTech needs, without Unity) and copies it into `TerraTech\LocalMods`. It only ever removes files it installed itself.

| Part | Tech |
|---|---|
| Manager | PowerShell 5.1 (`ModManager.ps1`, ships with Windows) |
| Mods | C# 5, compiled with the `csc.exe` built into Windows |
| Bundle writer | `tools/TTBundle.cs`, loaded with `Add-Type` |

## Run

Double-click **`Mod Manager.bat`**, type a mod's number to turn it ON or OFF, `U` to rebuild changed mods. Quit the game first.

From a terminal:

```bash
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action List
```

```bash
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Enable -Name FabricatorRefresh
```

States: `ON` installed and up to date · `OFF` not installed · `OUTDATED` source changed, `U` reinstalls · `MODIFIED` installed files were edited in the game · `BROKEN` compile error or bad `mod.json` (reason shown) · `CONFLICT` a folder the manager didn't install is in the way.

## Mods

- **FabricatorRefresh** (`mods/FabricatorRefresh`): when a fabricator with a recipe has been waiting with no progress for 12 s, it resets that tech's item routes and the fabricators' cached conveyor paths, then makes them ask for their items again. This automates the "re-add the fabricator" workaround. It treats the symptom, not the cause.

New mod: copy `mods/_template` to `mods/<ModName>`, edit `mod.json` and `src/`.

How TerraTech modding works here, and what has been checked: [docs/modding-terratech.md](docs/modding-terratech.md).
