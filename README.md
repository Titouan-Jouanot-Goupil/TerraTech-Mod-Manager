# TerraTech Mod Manager

Personal TerraTech code mods and a one-double-click manager that turns them on and off. The manager builds each mod (DLL, plus the `_bundle` file TerraTech needs, without Unity) and copies it into `TerraTech\LocalMods`. It only ever removes files it installed itself.

Mods: **Fabricator Routing** 1.3.0 (fabricator item delivery and lag fixes), **Indestructible Resources** 1.0.0 (loose chunks survive gunfire), **Fabricator Resource Panel** 1.0.0 (base resources needed per craft, shown in the fabricator screen).

## Technologies

| Category | Technology |
|---|---|
| Manager | PowerShell 5.1 (`ModManager.ps1`, ships with Windows) |
| Mods | C# 5, compiled with the `csc.exe` built into Windows, against the game's Unity 2018.4 assemblies |
| Game patching | Harmony 2.4.3 (net472, `mods/_lib/0Harmony.dll`) |
| Bundle writer | `tools/TTBundle.cs`, loaded with `Add-Type` |

## How to run

Quit the game before changing mods.

### Dev

Double-click **`Mod Manager.bat`**: type a mod's number to turn it ON or OFF, `U` to rebuild and reinstall mods whose source changed.

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Update
```

### Prod

Turn a mod on (builds and installs it into the game):

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Enable -Name FabricatorRouting
```

### Test

No automated tests: mods are tested in game (see README-LARGE.md). Check build state with:

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action List
```

Full documentation: [README-LARGE.md](README-LARGE.md).
