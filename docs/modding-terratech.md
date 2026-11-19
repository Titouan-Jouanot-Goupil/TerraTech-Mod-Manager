# Modding TerraTech: what works

A living guide to modding TerraTech, built from real checks. Read it before writing a mod; add to it whenever a test teaches something.

Status: ✅ works (tested) · ❌ doesn't work (tested) · ⚠️ works with a catch · ❓ not verified yet

Game checked: Steam build on Unity **2018.4.13f1**, app id 285920 (2026-11-17).

## Existing tools and resources

| What | Used? Why / why not |
|---|---|
| Official mod support (`ManMods`, `LocalMods/` folder, Steam Workshop) | ✅ Used. Code mods are a `ModBase` subclass in a DLL next to a `<Mod>_bundle`. |
| Official TerraTech Mod Tools (Unity 2018.4 editor project) | Not used. It needs a Unity 2018.4 install just to produce the bundle; `tools/TTBundle.cs` writes that bundle directly. |
| Community: TTSMM (TerraTech Steam Mod Manager), 0ModManager | Not used. Fine for Workshop mods; ❓ not yet checked whether they get in the way of local mods. |
| Harmony (`0Harmony.dll`) | Not used yet. **Approved by the player (2026-11-17) for the routing rewrite**, to switch off the game's failing fabricator search. Download only from the official release, after the player OKs the download. |

## How the game loads mods

- **Where mods go**: `<game>\LocalMods\<ModName>\`. ✅ Checked in `output_log.txt` (`[Mods] Could not find local mods directory at ...\TerraTech\LocalMods` when the folder was missing).
- **What a mod must contain**: a file whose name ends in `_bundle` (a Unity AssetBundle whose `Contents.asset` is a `ModContents`), plus optional `.dll` files. ✅ Checked by reading strings in the game's DLL: `" doesn't end with _bundle"`, `"Load AssetBundle Contents.asset failed for mod "`. The bundle is required.
- **Code**: the game scans the mod's DLLs for a class deriving from `ModBase` (`"Multiple 'ModBase' classes found inside '{0}'"`). `ModBase` has abstract `Init()` and `DeInit()`, and virtual `EarlyInit()`, `HasEarlyInit()`, `Update()` (every frame) and `FixedUpdate()`.
- **When**: at startup (`CheckForLocalMods`). There is also a file watcher and `RequestReloadAllMods`. ❓ Unknown whether a changed DLL hot-reloads; restart the game to be safe.
- ✅ **Local mods load automatically** (tested in game 2026-11-17). The loading screen shows "loading FabricatorRefresh" at 0% for about a second, and the log shows `[Mods] Found mod in LocalMods\FabricatorRefresh. Resolved name as FabricatorRefresh` … `Finished pre-loading mod FabricatorRefresh - LOADED`.
- ✅ `Init()`/`DeInit()` run again on each mod-session switch (menu ↔ save), so a mod must cope with being initialised several times.
- **How to turn a mod off**: remove its folder (the manager does this).

## Logging and debugging

- Log: `%USERPROFILE%\AppData\LocalLow\Payload\TerraTech\output_log.txt`, overwritten each launch.
- Mod loading lines start with `[Mods]`. `Debug.Log` from a mod goes to the same file.
- FabricatorRefresh logs `[FabricatorRefresh] vX loaded ...` from `Init()` (with which private members it found) and `[FabricatorRefresh] reset tech '...': ...` each time it unsticks a tech (the first 30 times).

## Building the asset bundle without Unity

`tools/TTBundle.cs` (loaded by the manager with `Add-Type`) writes an uncompressed UnityFS v6 bundle holding one serialized file (format 17) with 3 objects:

1. `AssetBundle` (pathID 1): container `assets/mods/<mod>/contents.asset` → object 3, preload table [3, 2], `m_PathFlags = 7`, `m_RuntimeCompatibility = 1` (the same values as the game's own bundles).
2. `MonoScript` (pathID 2): class `ModContents`, namespace empty, assembly `Assembly-CSharp.dll`.
3. `MonoBehaviour` `ModContents` (pathID 3): `m_Name = "Contents"`, `ModName = <mod>`, empty lists.

Type trees are on. The trees for AssetBundle, MonoScript and the MonoBehaviour base fields are **copied at build time from `StreamingAssets/population.default`**, so they match the game's Unity version exactly. The ModContents fields are written by hand, and Unity matches fields by name when a type hash differs. `ModContents.Script` (type `ModBase`, not serializable) is not part of the serialized data.

Status: ✅ **the game loads it** (tested in game 2026-11-17: `LOADED`, then `Init()` ran). It also parses back with an independent reader and is identical from one build to the next. If a later game version breaks it, look for `Load AssetBundle failed` or `Load AssetBundle Contents.asset failed` in the log.

## Traps

- **Windows app control blocks freshly compiled `.exe` files** on this PC ("Une stratégie de contrôle d'application a bloqué ce fichier"). Tools are C# source loaded with `Add-Type` instead. ✅ It does **not** stop the game from loading the mod DLL (tested in game).
- `csc.exe` (built into Windows, `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319`) only knows **C# 5**: no `$"..."`, no `?.`, no `=>` members. It needs `/noconfig /nostdlib+` and references to the game's own `mscorlib/System/System.Core`, otherwise it fails with error CS1703 (duplicate assemblies). Using `Module.block` also needs `UnityEngine.Networking.dll` (error CS0012 about `MessageBase`). It's now in `code_references`. `UnityEngine.Input`/`KeyCode` are in `UnityEngine.CoreModule`.
- Many useful game methods are `private`. Without Harmony, call them by reflection (`GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)`) and check for `null` in case a game update renames them.

## API and hooks

- `Singleton.Manager<T>.inst`: manager instances (`ManTechs`, `ManPlayer`, `ManNetwork`, `ManMods`...). ✅ Compiles.
- `ManTechs.CurrentTechs` (`IEnumerable<Tank>`), `ManPlayer.PlayerTeam`, `Tank.Team`, `Tank.blockman.IterateBlockComponents<T>()` (works with `foreach`), `Singleton.playerTank`. ✅ Compiles.
- `ManNetwork.IsMultiplayer()`, `ManNetwork.IsServer`. ✅ Compiles.
- **Fabricators** are `ModuleItemConsume`: `Recipe` (null when idle), `IsOperating`, `HasWantedItems`, `InputsRemaining` (missing inputs), private `UpdateItemRequests()`. ✅ Called by reflection in game, no errors.

### How items find a fabricator

Worked out from member names and types, not from reading the game's code:

- Each fabricator has a private `ItemListRequest m_ItemListRequest`. It caches a tree of `ItemPipe`s from the fabricator back to the item sources (`m_StructureDirty`, `BuildSearchStructure`). Public `FlagStructureAsDirty()` forces a rebuild.
- Each tech has `Tank.Holders` (`TechHolders`) with private `Dictionary<int, Stack> m_RequestedItems`: item `Visible.ID` → next conveyor hop. The public calls are `IsItemRequested(Visible)`, `GetRequestedItemNextHop(Visible)` and `SetItemRequested(Visible, Stack)`. ❓ Presumably a tagged item follows its route and can't be claimed by another requester.
- `TechHolders.OnBlockAddedOrRemoved` exists, which is presumably why re-adding a fabricator resets things.

## Dead ends

- ❌ **Calling `UpdateItemRequests()` on every working fabricator every 3 s** (FabricatorRefresh v0.1.0) does not unstick fabricators. Tested in game 2026-11-17: the log showed it refreshing 2 fabricators, yet orange chunks kept circling the conveyor loop past the first fabricator (wanting 0/2), while the second one (same input, 3/3) had been served. Asking again along the cached path map, with items still tagged with their old routes, changes nothing.

## Test workflow that works

1. Quit the game. Run `Mod Manager.bat` and turn the mod ON (or `ModManager.ps1 -Action Enable -Name <Mod>`).
2. Launch, load a save, then search `output_log.txt` for `[Mods]` and your mod's `[Tag]` lines.
3. Change the code → the manager shows `OUTDATED` → `U` rebuilds and reinstalls it.

## Ideas not tested yet

- ❌ FabricatorRefresh v0.2.0's stuck rule (`HasWantedItems && !IsOperating`, with `InputsRemaining` unchanged for 12 s) **never fired** in game (2026-11-17): no `reset tech` line at all while items were looping. So the reset itself was not tested. At least one of those flags does not mean what its name suggests.
- ✅ Removing and re-adding a fabricator unsticks the loop in that same save (player test, 2026-11-17). So the jam can be cleared from the tech's side.
- ✅ **Root cause found (log, 2026-11-17)**: the game itself logs `Recursion error in item list request search`. Stack: `ItemListRequest.BuildSearchStructure` ← `LookForItems` ← `ModuleItemConsume.UpdateItemRequests` ← `OnHeartbeat` ← `TechHolders.DoHeartbeat`. It shows up right after loading the save, with no mod involved. The fabricator's search for its inputs fails, so it never claims the chunks looping past it. ❓ Suspected trigger: the conveyor loop in the base (player is testing by breaking it).
- ✅ Real values in that save (v0.3.0 `diag`): `HasWantedItems` and `WantedItems.Count` are **always false/0**, even on starved fabricators. That's why v0.2.0's rule never fired. `IsOperating`/`IsProducingItem` are false while waiting. `InputsRemaining.Count` is the useful signal. `TechHolders.m_RequestedItems` was **always empty (0)**, so clearing it does nothing: the item-route theory was wrong.
- ❌ FabricatorRefresh v0.3.0 reset (dirty `ItemListRequest` + `UpdateItemRequests` on all 5 fabricators): it just re-runs the failing search (one recursion error each), and Ctrl+Shift+R **freezes the game for over a second**. Too expensive, and it doesn't fix anything. The mod is turned OFF.
- ❌ **The conveyor loop is not the trigger** (player test, 2026-11-17, mod OFF): without the loop the machines still never got the fabricator's request, and the log still showed `Recursion error in item list request search` (twice). The game's search fails on this base whatever the layout, probably from its size or depth.
- Next: a replacement routing system that never runs the game's search, see [routing-design.md](routing-design.md).

### Public hooks for item flow (found by reflection, 2026-11-17)

- `ModuleItemHolder` (every conveyor, silo, refinery, fabricator has one):
  - `Stacks`, `GetStack(i)`, `NumStacks`;
  - **public `SetAcceptFilterCallback(AllowAcceptItemFunc, addFirst)` and `SetReleaseFilterCallback(AllowReleaseItemFunc, addFirst)`**. Both callbacks take `bool (Visible item, Stack from, Stack to, PassType)`. These let a mod veto what a block takes or lets go of, with no Harmony.
  - `PassType` values: `Pick, Pass, Drop, Test, External`.
- `ModuleItemHolder.Stack`:
  - `ConnectedStacks` (neighbour stacks, i.e. the conveyor graph), `connectedNeighbourStacks`, `myHolder`;
  - `items`, `NumItems`, `FirstItem`, `IsFull`, `IsEmpty`;
  - `CanAccept(item, from, PassType)`, `Take(item, ...)`, `Release(item, toStack)`, `TryTakeOnHeartbeat(item)`.
- Block kinds: conveyors `ModuleItemConveyor` (`m_InputStacks`/`m_OutputStacks`, `FlipLoopDirection`); silos `ModuleItemStore` (`m_Capacity`, `m_SingleType`, `m_CurrentItemType`); refineries and fabricators `ModuleItemConsume` (`Recipe`, `InputsRemaining`, `AllRecipes`); also `ModuleItemProducer` (mining), `ModuleItemFilter`, `ModuleItemDispenser`, `ModuleItemHolderBeam`/`Magnet`.
- ❓ FabricatorRefresh v0.3.0:
  - stuck = inputs still missing and (`InputsRemaining`, `WantedItems`) counts unchanged for 12 s;
  - **Ctrl+Shift+R** forces the reset (clear `m_RequestedItems`, flag each `ItemListRequest` dirty, `UpdateItemRequests()`);
  - every 30 s (10 times) it logs `diag #n`, the real `operating/producing/hasWanted/wanted/inputsRemaining` values of each working fabricator.
  
  If Ctrl+Shift+R does not clear a loop that re-adding the fabricator does clear, the reset is missing something that `OnBlockAddedOrRemoved` does.

## The item search, from the IL (2026-11-19)

- `tools/IlDump.cs` is a small IL disassembler: `Add-Type -Path tools\IlDump.cs; [IlDump]::Dump($methodInfo)`. It reads game methods with no decompiler download.
- `ItemListRequest.BuildSearchStructure`: a breadth-first search, capped at 1,000,000 expansions. The cap logs "Recursion error in item list request search", and costs about 3.5 s per search on a big base.
- `PushNode` only rejects an already-visited block when it is on the current path. Other routes re-expand it: exponential on conveyor meshes. ✅ Found as the cause of the lag spikes.
- `ModuleItemHolder.ItemRequestHandler` (an `ItemSearchHandler` interface, a public field, set in `OnPool`) can be wrapped by a mod. FabricatorRouting 1.1.0-dev does this to expand each stack once per search and item pipe.
- `LookForItems` rebuilds the search only when `m_StructureDirty` is set. Placing any block sets it on every machine. ❌ Clearing it (1.0.3-dev) keeps old searches, and a fabricator stopped asking the network.
