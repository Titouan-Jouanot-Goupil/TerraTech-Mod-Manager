# TerraTech Mod Manager: full documentation

Personal TerraTech code mods and a one-double-click manager that turns them on and off. The manager builds each mod (DLL, plus the `_bundle` file TerraTech needs, without Unity) and copies it into `TerraTech\LocalMods`. It only ever removes files it installed itself.

## Technologies

| Category | Technology |
|---|---|
| Manager | PowerShell 5.1 (`ModManager.ps1`, ships with Windows) |
| Mods | C# 5, compiled with the `csc.exe` built into Windows, against the game's Unity 2018.4 assemblies |
| Game patching | Harmony 2.4.3 (net472, `mods/_lib/0Harmony.dll`), used by Fabricator Routing and Indestructible Resources |
| Bundle writer | `tools/TTBundle.cs`, loaded with `Add-Type` |
| Code reading | `tools/IlDump.cs`, a small IL disassembler for reading game methods |

Nothing to install: PowerShell and `csc.exe` come with Windows, and Harmony is in the repo.

## Mods

| Mod | Version | What it does |
|---|---|---|
| **Fabricator Routing** (`mods/FabricatorRouting`) | 1.3.0 | Keeps fabricators fed on big bases, and fixes some game lag. |
| **Indestructible Resources** (`mods/IndestructibleResources`) | 1.0.0 | Loose resource chunks (on the ground, on belts, in silos) can't be destroyed by shooting them. Rocks, trees and crystal nodes still break and drop chunks. |
| **Fabricator Resource Panel** (`mods/FabricatorResourcePanel`) | 1.0.0 | In a fabricator's "FABRICATION DE BLOC" screen (and a component factory's), the description of the selected item lists every raw resource one craft needs, as "name: have / need" with the resource's icon, in green or red, and whether the base has enough. |
| Fabricator Refresh (`mods/FabricatorRefresh`) | 0.3.0 | Old workaround, replaced by Fabricator Routing. Keep it OFF. |

### Fabricator Routing details

- **Force-pull:** a machine missing inputs pulls them from the conveyors connected to it.
- **Nudge:** a machine stuck on the same missing inputs gets an idle factory ordered to make them. The log explains each stall: where the items are, and what each factory is doing.
- **Lighter item search:** the game's item search no longer re-walks the same conveyors until its 1,000,000-step cap (the old 3+ s freezes). It also skips factories that can never help.
- **No needless rebuilds:** placing or removing a plain block (no storage, no recipe) no longer rebuilds every machine's item search.
- **Crafts after a reload:** crafts whose timer was lost when the base reloaded get finished.
- **Game fixes** (`GameFixes.cs`, Harmony):
  - the autosave runs every 5 minutes instead of every minute;
  - opening the Tech Manager no longer logs ~1,800 errors.

Design notes and measurements: [docs/routing-design.md](docs/routing-design.md). The other two mods: [docs/indestructible-resources.md](docs/indestructible-resources.md), [docs/fabricator-resource-panel.md](docs/fabricator-resource-panel.md).

### Known issues

- A few small lag spikes remain: one autosave every 5 minutes (about 135 to 360 ms in tests), and an occasional memory cleanup. They don't get in the way of playing.
- In the resource panel, the list sits in the game's small description box: scroll it to see every line.

## How to run

Quit the game before changing mods; the manager refuses to install while TerraTech runs.

### Menu

Double-click **`Mod Manager.bat`**:
- type a mod's number to turn it ON or OFF;
- `U` rebuilds and reinstalls mods whose source changed;
- `R` refreshes the list;
- `Q` quits.

### Command line

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action List
```

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Enable -Name FabricatorRouting
```

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Disable -Name FabricatorRouting
```

```powershell
powershell -ExecutionPolicy Bypass -File ModManager.ps1 -Action Update
```

`-Action Update -Name <Mod>` updates just one mod.

### States

| State | Meaning |
|---|---|
| `ON` | installed and up to date |
| `OFF` | not installed |
| `OUTDATED` | source changed since install; `U` reinstalls it |
| `MODIFIED` | installed files were edited in the game folder |
| `BROKEN` | compile error or bad `mod.json` (reason shown) |
| `CONFLICT` | a folder the manager didn't install is in the way |

## Testing

There is no automated test suite; mods are tested in game:

1. Rebuild with `-Action Update` while the game is closed.
2. Start TerraTech and load a test save. The author uses a save named ClaudeSandbox with a stress test running. Pick the save itself, not its "Sauvegarde automatique" autosave.
3. Read the mod lines in the game log, `%USERPROFILE%\AppData\LocalLow\Payload\TerraTech\output_log.txt`. They are tagged `[FabricatorRouting]`, `[IndestructibleResources]` and `[FabricatorResourcePanel]`.
4. Quit without saving.

## Folder structure

```
Mod Manager.bat          double-click entry point (opens the menu)
ModManager.ps1           the manager: build, install, remove, state
modmanager.json          game-specific settings (paths, compile references)
mods/<Mod>/mod.json      display name, version, optional "references"
mods/<Mod>/src/*.cs      mod code (C# 5)
mods/_lib/0Harmony.dll   shared library, shipped with the mods that reference it
mods/_template/          starter mod (folders starting with _ are never installed)
tools/TTBundle.cs        writes the _bundle file without Unity
tools/IlDump.cs          IL disassembler for reading the game's code
docs/                    modding guide and per-mod design notes
```

## Configuration

### `modmanager.json`

| Key | Meaning |
|---|---|
| `search_paths` / `game_dir` | where the game is installed (found automatically under Steam) |
| `mods_dir` | install folder inside the game (`LocalMods`) |
| `managed_dir` | the game's `Managed` folder with its assemblies |
| `code_references` | game assemblies every mod compiles against: Assembly-CSharp, UnityEngine modules, UnityEngine.UI, Unity.TextMeshPro |
| `bundle_template` | game file used as the template for `_bundle` files |
| `csc` | path to the C# compiler |
| `exclude` | files not copied to the game (`mod.json`, `*.md`, `src/*`) |

### `mods/<Mod>/mod.json`

| Key | Meaning |
|---|---|
| `display` | name shown in the menu |
| `version` | `x.y.z` for a release, `x.y.z-dev` while in development. The build puts it into the code wherever it finds `__MOD_VERSION__`. |
| `references` | optional extra DLLs, with paths relative to the mod folder, for example `["../_lib/0Harmony.dll"]`. The mod compiles against them, and they're copied next to the mod DLL when installed. |

## Making a new mod

1. Copy `mods/_template` to `mods/<ModName>`, with no spaces in the name.
2. Edit `mod.json` and the code in `src/`.
3. Turn the mod ON in the menu.

Read [docs/modding-terratech.md](docs/modding-terratech.md) first: it covers how the game loads mods, its C# 5 limits, the game hooks that work, and the dead ends.

## How the manager stays safe

- Every file the manager installs is recorded in `.installed.json`, and it only ever deletes files listed there. Game files and other people's mods are never touched.
- Build results are cached in `.build/<Mod>/`, keyed by a hash of the sources, version, references and bundle writer. The same source always gives the same files.
- `.build/`, `.installed.json` and `Journal de bord.md` (a personal logbook) are gitignored.
