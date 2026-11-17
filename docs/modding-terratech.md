# Modding TerraTech: what works

A living guide to modding TerraTech, built from real checks. Read it before writing a mod; add to it whenever a test teaches something.

Status: ✅ works (tested) · ❌ doesn't work (tested) · ⚠️ works with a catch · ❓ not verified yet

Game checked: Steam build on Unity **2018.4.13f1**, app id 285920 (2026-11-17).

## Existing tools and resources

| What | Used? Why / why not |
|---|---|
| Official mod support (`ManMods`, `LocalMods/` folder, Steam Workshop) | ✅ Used. Code mods are a `ModBase` subclass in a DLL next to a `<Mod>_bundle`. |
| Official TerraTech Mod Tools (Unity 2018.4 editor project) | Not used. It needs a Unity 2018.4 install just to produce the bundle; `tools/TTBundle.cs` writes that bundle directly. |
| Community: TTSMM (TerraTech Steam Mod Manager), 0ModManager, Harmony mods | Not used. Fine for Workshop mods, but this project needs no downloads and no Harmony. ❓ Not yet checked whether they get in the way of local mods. |

## How the game loads mods

- **Where mods go**: `<game>\LocalMods\<ModName>\`. ✅ Checked in `output_log.txt` (`[Mods] Could not find local mods directory at ...\TerraTech\LocalMods` when the folder was missing).
- **What a mod must contain**: a file whose name ends in `_bundle` (a Unity AssetBundle whose `Contents.asset` is a `ModContents`), plus optional `.dll` files. ✅ Checked by reading strings in the game's DLL: `" doesn't end with _bundle"`, `"Load AssetBundle Contents.asset failed for mod "`. The bundle is required.
- **Code**: the game scans the mod's DLLs for a class deriving from `ModBase` (`"Multiple 'ModBase' classes found inside '{0}'"`). `ModBase` has abstract `Init()` and `DeInit()`, and virtual `EarlyInit()`, `HasEarlyInit()`, `Update()` (every frame) and `FixedUpdate()`.
- **When**: at startup (`CheckForLocalMods`). There is also a file watcher and `RequestReloadAllMods`. ❓ Unknown whether a changed DLL hot-reloads; restart the game to be safe.
- ❓ **Whether local mods are active in every save**: the game has `m_AutoAddModsToAuthoritativeSessions` and the `Switching mod session` log lines. The first in-game test will tell.
- **How to turn a mod off**: remove its folder (the manager does this).

## Logging and debugging

- Log: `%USERPROFILE%\AppData\LocalLow\Payload\TerraTech\output_log.txt`, overwritten each launch.
- Mod loading lines start with `[Mods]`. `Debug.Log` from a mod goes to the same file.
- FabricatorRefresh logs `[FabricatorRefresh] vX loaded ...` from `Init()` and `[FabricatorRefresh] first refresh: N working fabricator(s) ...` the first time it does any work.

## Building the asset bundle without Unity

`tools/TTBundle.cs` (loaded by the manager with `Add-Type`) writes an uncompressed UnityFS v6 bundle holding one serialized file (format 17) with 3 objects:

1. `AssetBundle` (pathID 1): container `assets/mods/<mod>/contents.asset` → object 3, preload table [3, 2], `m_PathFlags = 7`, `m_RuntimeCompatibility = 1` (the same values as the game's own bundles).
2. `MonoScript` (pathID 2): class `ModContents`, namespace empty, assembly `Assembly-CSharp.dll`.
3. `MonoBehaviour` `ModContents` (pathID 3): `m_Name = "Contents"`, `ModName = <mod>`, empty lists.

Type trees are on. The trees for AssetBundle, MonoScript and the MonoBehaviour base fields are **copied at build time from `StreamingAssets/population.default`**, so they match the game's Unity version exactly. The ModContents fields are written by hand, and Unity matches fields by name when a type hash differs. `ModContents.Script` (type `ModBase`, not serializable) is not part of the serialized data.

Status: ✅ the output parses back correctly with an independent reader (metadata size, objects, type trees) and is identical from one build to the next. ❓ Not yet loaded by the game. If it fails, the log line to look for is `Load AssetBundle failed` or `Load AssetBundle Contents.asset failed`.

## Traps

- **Windows app control blocks freshly compiled `.exe` files** on this PC ("Une stratégie de contrôle d'application a bloqué ce fichier"). Tools are C# source loaded with `Add-Type` instead. ❓ Not yet known whether it also blocks the game from loading the mod DLL (Mono reads managed DLLs itself, so probably not).
- `csc.exe` (built into Windows, `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319`) only knows **C# 5**: no `$"..."`, no `?.`, no `=>` members. It needs `/noconfig /nostdlib+` and references to the game's own `mscorlib/System/System.Core`, otherwise it fails with error CS1703 (duplicate assemblies).
- Many useful game methods are `private`. Without Harmony, call them by reflection (`GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)`) and check for `null` in case a game update renames them.

## API and hooks

- `Singleton.Manager<T>.inst`: manager instances (`ManTechs`, `ManPlayer`, `ManNetwork`, `ManMods`...). ✅ Compiles.
- `ManTechs.CurrentTechs` (`IEnumerable<Tank>`), `ManPlayer.PlayerTeam`, `Tank.Team`, `Tank.blockman.IterateBlockComponents<T>()` (works with `foreach`), `Singleton.playerTank`. ✅ Compiles.
- `ManNetwork.IsMultiplayer()`, `ManNetwork.IsServer`. ✅ Compiles.
- **Fabricators** are `ModuleItemConsume`: `Recipe` (null when idle), `IsOperating`, `WantedItems`, private `UpdateItemRequests()`, which rebuilds the item requests. ✅ Found by reflection. ❓ Whether calling it on a timer fixes stuck fabricators: that is what FabricatorRefresh tests.

## Dead ends

- None tested yet.

## Test workflow that works

1. Quit the game. Run `Mod Manager.bat` and turn the mod ON (or `ModManager.ps1 -Action Enable -Name <Mod>`).
2. Launch, load a save, then search `output_log.txt` for `[Mods]` and your mod's `[Tag]` lines.
3. Change the code → the manager shows `OUTDATED` → `U` rebuilds and reinstalls it.

## Ideas not tested yet

- ❓ FabricatorRefresh in game (does the bundle load, does the refresh unstick fabricators, any frame-time cost at 3 s).
