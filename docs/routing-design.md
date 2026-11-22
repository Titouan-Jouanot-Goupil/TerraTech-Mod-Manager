# New fabricator routing: design

Status: **agreed with the player, not built yet** (2026-11-17). Waiting on the loop test (see the end).

## Why

TerraTech's own search for a fabricator's inputs fails on looped conveyor layouts. The log shows `Recursion error in item list request search` from `ItemListRequest.BuildSearchStructure`, called by `ModuleItemConsume.UpdateItemRequests` on the normal heartbeat, without any mod. The starved fabricator never finds the chunks circling right past it. Details: [modding-terratech.md](modding-terratech.md).

## Decisions

- **Harmony is allowed.** It switches the game's fabricator search off and runs ours instead, so the two never fight. `0Harmony.dll` is downloaded from its official GitHub release only after the player approves that download.
- **Orders, not continuous polling.** Every requester (fabricator or machine) knows exactly which items it needs and how many. It asks **once** along the conveyor tree, and asks **again only if nothing arrived after a while (~1 minute)**.

## How a request works

1. **A fabricator needs items.** It knows the exact list and counts (its recipe's missing inputs).
2. **Freeze.** Every machine in its conveyor tree (refineries and silos mainly) that hasn't already received a freeze order from this request gets one. A frozen machine:
   - **accepts and makes only what is requested**, and only in the requested quantities;
   - if several fabricators freeze it, **adds up the counts** of what it must accept and make;
   - **stops accepting** once the counts are reached;
   - if it must make something, **asks for its own inputs along the conveyor tree the same way** (recursion);
   - if its order still isn't filled after ~1 minute, **asks again**.
3. **Search.** The request walks the whole conveyor tree. Each conveyor or machine that can give or make a wanted item is remembered, and the walk continues until every conveyor has been reached. Each conveyor is visited once, so loops are harmless (this is exactly where the game's search fails).
4. **Score.** Every source found for an item gets a score, and the easiest one is chosen. Item already sitting on a conveyor < silo holding it < machine that must make it first (then distance).
5. **Recursion.** If a machine is chosen, it requests its own inputs the same way.
6. **No source anywhere** (e.g. no ore left): machines **stay frozen** with what they need, accept only that, and ask again after a while.

## Open points to settle while building

- Exact scoring weights (distance vs. source type).
- Order lifetime: what cancels an order (recipe changed, fabricator removed, tech split).
- Which game classes are "machines" (refinery = `ModuleItemConsume` too? silo = `ModuleItemHolder` with storage?), found by reflection.
- How items are physically sent along our chosen path once Harmony is in (the game's `TechHolders.SetItemRequested(Visible, Stack nextHop)` looks like the hook).

## Loop test: done

Without the loop, it still fails (requests never reach the machines, recursion error still logged), so the rewrite is needed.

## Harmony may not be needed

The game has public hooks for most of this (see "Public hooks for item flow" in the guide):

- **freeze** = add an accept filter to the machine's `ModuleItemHolder` that only lets in what its orders still need (`SetAcceptFilterCallback`);
- **steer** = release filters on conveyors and silos so an ordered item only leaves toward the next stack on its chosen path (`SetReleaseFilterCallback`), plus `Stack.Release(item, nextStack)` to push it along;
- **search** = our own walk over `Stack.ConnectedStacks`, visiting each stack once.

The game's own search only errored twice in a whole session, so leaving it running is cheap. Plan: the development build uses these public hooks only, and add Harmony (approved) only if the game's own passing logic fights ours.

## Development build 0.1.0-dev (mods/FabricatorRouting)

Built 2026-11-17, **not tested in game yet**. FabricatorRefresh stays OFF while this one is ON.

What it does, per tech of the player's team, on each tech heartbeat:

- **Requesters**: every `ModuleItemConsume` with a recipe and `InputsRemaining`. Missing = remaining − items already in its input stacks − items claimed for it − items owed by machine jobs.
- **Ask**: once when a need appears or grows, then again only after **60 s** without delivery. It walks the stack graph breadth-first from the requester's input stacks, visiting **each stack once**. Conveyors and other holders are walked through; silos and machines are end points.
- **Score** (lower is easier): hops + 0 conveyor, +1 machine output or other holder, +3 silo, **+20 a machine must make it** (`ConvertsToType`).
- **Claim** the best concrete items. If only a machine can make it, give the machine a job with `MakeRecipeRequest`. It then has its own recipe and missing inputs, so it becomes a requester and asks the same way (**recursion**). When it outputs the item, the item is claimed for the original requester.
- **Move**: each heartbeat, a claimed item is `Take`n by the neighbour stack one hop closer to its requester. If it can't move for 15 s, the claim is dropped and the next ask finds it again.
- **Filters** (public `SetAccept/ReleaseFilterCallback`, added once per block):
  - a claimed item may only leave toward its requester;
  - a machine with a job only accepts inputs its recipe still misses, and keeps its unclaimed output;
  - a silo keeps unclaimed items some requester is still missing.
- **Log**: `[FabricatorRouting] ask: ...`, `job: ...`, and a 30 s summary per tech (`... delivered N ..., M refused move(s)`), capped at 200 lines per session.

Not done yet, versus the design above:

- Freezing applies only to machines with a job and to silos, **not to every refinery in the tree**.
- A machine busy with another recipe is skipped, not queued, so there is no adding up of counts across fabricators on one machine.
- The score weights are guesses.
- ❓ Whether `Stack.Take` moves items properly between conveyor stacks (direction, animation). The summary's "refused move(s)" count tells.

## 0.1.0-dev test (2026-11-17) → 0.2.0-dev

What the player saw: items sometimes stopped on conveyors, with the front one stuck and the rest queued behind it, and the fabricator never got its orange.

What the log showed:

- Searches worked: about 305 stacks visited, no recursion error from our side. Jobs were sent to `GSO_ComponentFactory_323` and `GC_Refinery_223` (the recursion works).
- `GSO_ComponentFactory_323 needs Chunk 1 x2 (2 found …)` repeated every minute (Chunk 1 is probably the orange). Items were claimed, then let go: "0 item(s) on the way". `delivered 2` only once.
- **Cause: distances ignored conveyor direction** (an undirected graph). The "shorter" route ran backwards, so the release filter refused the conveyor's real forward move. The front item froze for 15 s, then the claim was dropped.
- Also a crash, `Collection was modified` in `RefreshRequesters`: a scratch list was reused inside its own loop.

Changes in 0.2.0-dev:

- **One-way graph**. From a conveyor, items only go to the stacks in its `m_OutputStacks`; into a conveyor, only from stacks in its `m_InputStacks`. Moves inside one block, and between two non-conveyors, are allowed. A conveyor with empty lists is treated as two-way. Distances are computed backwards along these one-way connections.
- **The game carries items**. The mod only `Take`s an item itself for the last hop into the requester, or when the game hasn't moved it for 2 heartbeats.
- The release filter never blocks a move inside one block, or of an item that isn't on the requester's map.
- Crash fixed.
- New log lines:
  - a one-time `graph: … Conveyor samples:` showing whether a conveyor's input/output lists hold its own stacks or its neighbours'. ❓ The direction rule assumes neighbours'; if the log says "own", the rule must change.
  - the summary now counts `item(s) let go after 15s stuck`.

## 0.2.0-dev test (2026-11-17) → 0.3.0-dev: no tags

Log facts:

- Every sampled `GSO_Conveyor_111`: own stacks=1, `m_InputStacks` = 1 neighbour, **`m_OutputStacks` = 0**. The game only records where a conveyor receives from. 0.2.0-dev's rule ("from a conveyor, only to its outputs") cut every route: searches covered 2–3 stacks instead of ~300, so every result was "no source".
- Graph size on the player's base: 778 stacks, 806 one-way connections.

**Player decision: no tags.** Items must not belong to a requester or a machine. That drops 0.1/0.2-dev's claims, and silos and machine outputs no longer hold items for a requester. This replaces the "remember the count per machine / accept only the count" parts above with counting:

- For each item type some requester misses, a **distance map** goes backwards from the input stacks of every requester missing it. Each stack is visited once.
- **Junction rule** (release filter): an item of a demanded type may leave a pass-through stack only toward a closer stack, and only when one of the exits is closer. Straight conveyors are never blocked.
- **Last hop**: an item next to a requester missing its type is `Take`n in by the mod. An item stalled 2 heartbeats at a junction is pushed to the best exit.
- **Sources**: silos and finished machine outputs push items out only while `missing − moving > 0`, where `moving` is the number of items of that type on conveyors inside the map.
- **Machines (recursion)** stay. If the items in reach don't cover a need, the nearest machine that `ConvertsToType` gets `MakeRecipeRequest` (busy machines are skipped). A machine with a job accepts only its recipe's missing inputs.
- **Direction rule**: into a conveyor only from its `m_InputStacks`; out of a conveyor anywhere except its `m_InputStacks`; everything else is allowed.
- **Log**: `graph: N stacks, M one-way connections`, `ask: … (k in reach, asked 'X' to make it | no machine can make it)`, and a 30 s summary per type (missing, moving, map size) with delivered, pushed, sent-from-sources and refused moves.

## 0.3.0-dev test (2026-11-17) → 0.4.0-dev: dumb items, machines pull

What the player saw: "almost" working, but some items moved **backwards**, against the conveyor direction. That came from the mod pushing items along its own route map (junction pushes, stall pushes, sending from silos).

**Player rule: items are not smart.** They only follow the conveyor route, moved by the game. When a machine or fabricator is next to the conveyor, **the machine pulls** the item; the conveyor never pushes.

0.4.0-dev:

- **The mod never moves or steers an item along conveyors.** There's no release filter on new blocks, and the old one now always allows.
- **Pull**: each heartbeat, a requester (fabricator or machine with a recipe and missing inputs) looks at every stack directly connected to its input stacks (a conveyor, a silo, another machine's finished output). It `Take`s items of the types it misses, up to its missing count. It never takes from another requester's input stacks.
- **Kept**:
  - the asks, which use the one-way route map to count items in reach and to pick the nearest machine that can make a missing item (`MakeRecipeRequest`, the recursion);
  - the accept filter: a machine with a job only takes its recipe's missing inputs.
- **Dropped**: silos and machine outputs sending items out. A silo's items only reach a requester if the game moves them, or if the silo sits right next to the requester.
- **Log**: the 30 s summary shows `pulled N, refused pulls M` per tech, with missing, moving and map size per type.

## 0.4.0-dev test (2026-11-17) → 0.5.0-dev

What the player saw: it got further than before. Factories made some components for the big fabricator, then stopped making the rest. Some oranges passed factories that needed them without being pulled.

Log facts:

- The chain works. `HE_Fabricator_332` went from missing Chunk 52/56/61/66 to only Chunk 66, through jobs on `GSO_ComponentFactory_323` and `GC_Refinery_223`.
- **Stalls come from our job handling.**
  - A busy nearest factory gave `'…' is busy`, and the need waited the full 60 s retry. Other factories that could make it were never tried.
  - A job was dropped on the next heartbeat whenever the machine showed no recipe (`machine jobs 0` right after `asked … to make Chunk 66`), maybe before the machine had even started it. Then another 60 s wait.
- Pulls: 0–8 `refused pulls` per 30 s, with no reason logged. The game graph is now 979 one-way connections (the direction fix gave more connections).

Changes in 0.5.0-dev:

- **Every machine in reach that can make the item is tried**, nearest first, until one takes the job.
- **Re-ask after 5 s** (instead of 60 s) when all able machines are busy or when a job ends. Identical ask lines are not logged again.
- **Job grace of 5 s**: a job only ends when its machine has no recipe after it showed one (finished), or never showed one within 5 s. That last case is logged as `never took the recipe … (CanHonourRequests=…)`.
- **Refusal reasons**: the 30 s summary lists refused pulls by the game's `ResultCode` and source kind (e.g. `ReleaseFilterFail from Conveyor x3`). It also counts how many refused items the game itself had reserved (`TechHolders.IsItemRequested`, i.e. the game's own "tags"). ❓ This answers whether the game's own reservations block our pulls. The mod has no tags of its own since 0.3.0-dev.

## 0.5.0-dev test (2026-11-17) → 0.6.0-dev: no reservations, forced pulls, silos

What the player saw: the second fabricator and the refinery never pulled anything. The player's new rules:

- no reservations at all;
- when a wanted resource or component is next to a factory, the factory pulls it (forced);
- when no factory wants a resource, the silos pull it (forced too).

Log facts:

- Refused pulls were `AcceptFilterFail from Conveyor`, meaning the receiving machine's filter said no. `reserved by the game: 0`: the game's own reservations were not the cause.
- `GC_Refinery_223` and a `GSO_ComponentFactory_323` repeated `never took the recipe … (CanHonourRequests=True)` every 5 s. `MakeRecipeRequest` alone does not make them start.
- Block names are per block type, not per block: several factories log as `GSO_ComponentFactory_323` (one even looked like it "asked itself").
- Only 1 requester at first: the second fabricator never showed missing inputs, so it never pulled.

Changes in 0.6.0-dev:

- **No reservations**: the freeze accept filter is gone (the filters already on blocks this session just say yes). Several requesters can share a machine making the same recipe. A machine with a job for another recipe counts as busy.
- **Forced pulls**: `CanAccept`, then `Take`. If the game refuses with `AcceptFilterFail`, `ReleaseFilterFail` or `ItemHoldBlocked`, the mod calls `Take(item, force: true)`. Only a full stack, a wrong item type or a player-held item stop a pull.
- **Silos**: each silo force-pulls, from any conveyor next to it, every item no requester is missing. In 0.6.0-dev only conveyors facing the silo counted; since 0.6.1-dev (player: "if a resource is not needed and passes aside from a silo, it should pull it") a conveyor passing alongside counts too. A full silo or a silo holding another type is skipped silently.
- **Jobs in 3 steps**: `MakeRecipeRequest`; after 5 s without the recipe, `RequestBeginCraftingRecipe` (+ `RequestSetRecipeRepeating(false)`); after 10 s, the mod feeds the recipe's inputs (`Recipe.m_InputItems` × batches) into the machine itself, for refineries that pick their recipe from what comes in. A job gives up after 60 s and the need is asked again.
- **Log**:
  - blocks are named with their position on the tech;
  - a `machines:` census line (recipe yes/no, needs, input links) when anything changes, to see why a machine does not pull;
  - the summary shows `pulled N (forced F), stored in silos S, failed pulls M [reasons]`.
- ❓ A wanted item stored in a silo that is not next to its requester still only leaves the silo if the game moves it.

## 0.6.2-dev: silos leave alone what a machine further on wants

Player's rule: "if the resource is needed by the refinery, the silo knows it and don't pull this resource". A refinery takes ore on its own, without a recipe or a request, so it never shows up as a requester, and 0.6.1-dev silos could take its ore.

- Before a silo takes an item from a conveyor next to it, the mod follows that conveyor forward (direction respected; silos and machines end the search; cached until the graph is rebuilt). It asks every machine found there, through the game's own `CanAccept(item, …, PassType.Test)`, whether it would take the item now.
- If one would, or its input is full of that same type (busy refining it), the silo leaves the item on the conveyor.

## 0.6.2-dev test (2026-11-17) → 0.6.3-dev: items stuck next to silos

What the player saw: sometimes items are stuck and don't follow the conveyor flow.

Log facts: per 30 s, `stored in silos 507–626` and `forced 418–484`, but machines `pulled 4–7`. The base has far fewer loose items than that, so silos were taking the same items again and again. A silo lets an item out onto the conveyor next to it, then grabs it straight back. Forcing items into a silo that refused them (its own filter) can also leave them half-moved.

Changes in 0.6.3-dev:

- A silo **never pulls from a conveyor that receives from that same silo** (what it just let out).
- A silo **won't take an item stored by a silo in the last 60 s** (by item ID). The summary counts these as `skipped re-stores`.
- **Silo pulls are no longer forced**: a silo's own "no" is respected. Machines still force-pull.
- **`ItemHoldBlocked` is no longer forced** for anyone: the item is still moving, so it is tried again next heartbeat.

## 0.6.3-dev test (2026-11-18) → 0.7.0-dev: back to the game's workflow

What the player saw: it worked a little, but the refinery stopped after some steps. Player's decision: remove every modification, keep only one rule, and let the game do the rest.

- **Kept**: a machine (fabricator, component factory, refinery...) that has a recipe and misses inputs force-pulls those items from the conveyors directly connected to its input stacks, up to its missing count. If the game's filters refuse, `Take(item, force: true)`. A full stack, a wrong type or a player-held item still stop a pull; an item still moving (`ItemHoldBlocked`) is tried again next heartbeat.
- **Removed**: jobs and recursion (`MakeRecipeRequest`, `RequestBeginCraftingRecipe`, feeding), silo pulls, the route map, the freeze/accept filter, the census. Machines, silos and recipes are left to the game.
- **Log**: one line per 30 s, only when something happened: `pulled N (forced F), failed M [reasons]`.

## 0.7.0-dev test (2026-11-19) → 0.7.1-dev: the last component

What the player saw: "almost perfect". Routing and pulling work, nothing is skipped. But for a block needing several components, the first 4 get made and the last one never does. Log: pulls fine (`failed 0`), `Recursion error in item list request search` still there.

Reading: the pull is not the problem. No factory is asked to make the last component, because the game's own search (the one that fails) decides what to ask.

Change in 0.7.1-dev: a **nudge** for a machine stuck on the same missing inputs for 20 s, at most once per 60 s per machine:

1. its `ItemListRequest.FlagStructureAsDirty()`, so the game rebuilds its search on its next heartbeat (one machine at a time; the all-machines reset of FabricatorRefresh 0.3 froze the game);
2. for each missing type that no machine on the tech is making (`Recipe.m_OutputItems`), `MakeRecipeRequest` on the first idle machine that `ConvertsToType` it and `CanAcceptRecipeRequest`.

Log: `nudge: 'X' at (x,y,z) stuck missing Chunk N (asked 'Y' at (…)) / (being made) / (no idle machine can make it); search refreshed.`
❓ To check: does the factory take the order (0.5 showed some ignore `MakeRecipeRequest`), and does the dirty search cause a visible hitch?

## 0.7.1-dev test (2026-11-19) → 1.0.0 release

The player tested 0.7.1-dev, including a stress test: "it worked perfectly well". Released as **1.0.0**, with the same code as 0.7.1-dev: machines force-pull from adjacent conveyors, and stalled machines are nudged.

Known problem in 1.0.0: regular huge lag spikes. Log: 71 nudges and 35 `Recursion error in item list request search` in about 25 minutes, each error right after a nudge's search refresh.

## 1.0.1-dev: lag spikes

Cause: in 1.0.0, every nudge flagged the machine's game search as dirty, so the game re-ran its failing, expensive search (`Recursion error…` after almost every nudge: 35 errors and 71 nudges in about 25 min). It is the same search whose all-machines reset froze the game in FabricatorRefresh 0.3.

Changes:

- A nudge always does the cheap part: `MakeRecipeRequest` to an idle factory for missing types nobody is making.
- **The search refresh is now a last resort**: only when that nudge could place no order and nothing missing is being made. At most once per 5 min per machine, and once per 30 s for the whole tech. The log says `search refreshed (last resort)`.
- The stall check no longer builds a string per machine every heartbeat (it uses an int fingerprint).
- ❓ To check in game: spikes gone, and the last component still gets made (1.0.0 credited the fix to the nudge; if it was the refresh that mattered, the last resort should still cover it).

## 1.0.1-dev test (2026-11-19) → 1.0.2-dev: measuring the spikes

What the player saw: still regular lag spikes, especially when asking a fabricator for a new block.

Log facts (one session):

- `Recursion error in item list request search` ×8, but only **1** search refresh by the mod, and 4 nudges.
- The stack is always the game's own heartbeat: `TechHolders.DoHeartbeat → ModuleItemConsume.OnHeartbeat → UpdateItemRequests → LookForItems → BuildSearchStructure`. The game rebuilds a machine's search whenever its request changes: a new block asked in a fabricator, or a factory taking an order (from the game or from a nudge's `MakeRecipeRequest`).
- Reading: the spikes most likely come from the game's own failing search, not from the mod's code. The mod adds some through its orders.

1.0.2-dev adds a **spike detector**, with no behaviour change:

- Every frame over 100 ms (after the first 20 s) is logged as `lag spike: frame took N ms; mod used M ms; game search failures around it: K`, up to 60 lines.
- `mod used` is the mod's own `Update` time (Stopwatch). Search failures are counted from `Application.logMessageReceived`, in the same frame or the one before.

If the spikes match game search failures and the mod's time is small, the fix is in the game's search. That means Harmony: skip or cap `BuildSearchStructure` and let the mod's force-pull and orders do the delivery. Harmony is approved, but ask before downloading 0Harmony.dll.

## 1.0.2-dev test (2026-11-19) → 1.0.3-dev: holding the game's search

What the player saw: spikes when asking a new block, and also when placing a new machine (a scrapper).

Spike detector results:

- Every frame with a game search failure took **3.2–3.6 s** (three failures in one frame: **9.7 s**).
- The mod used 0.0–0.9 ms in those frames (3.8 ms once, while setting up the tech).
- Other spikes (1–3 s with no search failure) happen while loading the save.
- Placing a block or giving a machine a recipe sets `ItemListRequest.m_StructureDirty`, so the game rebuilds that machine's search on its next heartbeat. Placing one block does it on every machine.

Changes in 1.0.3-dev (no Harmony needed):

- **Hold rebuilds**: every frame, for every machine of a routed tech whose `m_StructureDirty` is set, the mod clears it, so the machine keeps its current search. Force-pull and the nudges deliver the parts.
- **Let through**: a machine with no search yet (`m_RootPipe == null`) builds its first one. Rebuilds are also allowed when the tech has fewer item holders than before (blocks removed), so no search keeps paths through blocks that are gone.
- **Removed**: the nudge's search refresh, including the last-resort refresh of 1.0.1-dev.
- **Log**: the 30 s summary adds `search rebuilds held N / let through M`. "Let through" counts frames, not rebuilds.
- ❓ To check:
  - spikes gone when placing blocks and asking new blocks;
  - deliveries still work with old searches (new components rely on nudges, 20 s after a machine stalls);
  - placing a brand-new machine still costs one search (its first);
  - the dirty flag may be set and used by the heartbeat in the same frame, before the mod clears it.

## 1.0.3-dev test (2026-11-19) → 1.1.0-dev: fixing the game's search

What the player saw: with rebuilds held, one fabricator showed resources missing (or present) and never asked the network. Holding old searches was the wrong trade. The player suggested fixing the recursion error itself.

What the game's search does (read from the IL with `tools/IlDump.cs`; no decompiler download):

- `ItemListRequest.BuildSearchStructure` is a breadth-first search (FIFO `m_ExploreList`) from the machine back to the item sources. Each node is expanded by its block's `ModuleItemHolder.ItemRequestHandler.HandleExpandSearch`, which pushes the neighbours (`PushNode`).
- It is capped at **1,000,000** expansions. Hitting the cap logs `Recursion error in item list request search`. That is the 3+ s frame.
- `PushNode(stack, nextHop)` refuses a block already visited by this search only when that block is an **ancestor on the current path** with no converter in between (`ContainsConverterBeforeLink`). A block reached again by **another route** is queued and expanded again. With many merging conveyors the number of routes explodes, and the search re-walks the same conveyors until the cap.
- `ItemRequestHandler` is a public interface field (`ItemSearchHandler`). It is set once in each block's `OnPool` (consume, conveyor, filter, store) and is only null-checked and called by the game: no type checks anywhere (`ItemPipe*`, `ItemListRequest`, `TechHolders` scanned for `isinst`/`castclass`).

The fix in 1.1.0-dev (no Harmony): `DedupSearchHandler` wraps every item holder's handler on the routed techs, checked every frame.

- In a given search (`s_RequestId`), it lets the real handler expand a stack once per (stack, previous stack, item pipe). Any later arrival gets `ItemSearchAvailableItems.None`.
- Breadth-first, so the first arrival is the shortest route.
- The item pipe (`m_CurNode.itemPipe`) is in the key, because a converter starts a new pipe. So "a factory must make it first" recursion still explores past factories.
- When the mod is off, wrappers pass everything through.
- **Removed**: the 1.0.3-dev search hold. The game rebuilds searches normally again; they should now be fast.
- Log summary: `game search: handlers wrapped N, expanded E, repeats skipped S`. The spike detector stays.
- ❓ To check: no more `Recursion error` and no 3 s frames; every fabricator asks the network again, and blocks are crafted to the end.

## 1.1.0-dev test (2026-11-20) → 1.1.1-dev: dedupe by filter/factory context

Player's notes: little spikes when asking a fabricator for a new object; a huge spike when adding a scrapper to the conveyor chain; resources sometimes still requested although every factory already has them; the stress test still succeeded.

Log facts:

- `Recursion error` only once, at load (before the handlers were wrapped). The 1,000,000-step cap is no longer hit.
- But the searches stay big: `expanded 575,433, repeats skipped 3,648` in one 30 s window (frames of 0.9–1.5 s), and `expanded 863,151` when the scrapper was placed (`handlers wrapped 1`, a 2.9 s frame). The mod's own time stays at 0.1 ms.
- Cause (IL: `PushFilter` / `PushConverter`): the game creates a **new pipe object** each time a route passes a filter block or a factory (`ItemPipeFilter.m_Filter`, `ItemPipeConverter.m_Converter`, parent in `ItemPipe.m_Parent`). The 1.1.0-dev key used the pipe object, so after the first filter almost every route counted as new.

Change in 1.1.1-dev:

- The dedupe key is now (stack, previous stack, **context**). The context is the sequence of filter blocks and factories the route went through, interned per search.
- Log: `searches N, biggest E expansions in C filter/factory contexts`, to see what is left.
- ❓ If spikes remain, the next step depends on the biggest search: many contexts would mean filters multiply routes; few contexts but many expansions would mean the remaining cost is elsewhere.
- ❓ "Requested although factories are filled": not looked at yet (could be nudges ordering parts that are already on the conveyors, or the game's own requests).

## 1.1.1-dev test (2026-11-21) → 1.1.2-dev

What the player saw: smaller spikes, both for fabricator requests and for placing a scrapper. But a red-orange resource stays in its silo, so a factory waits at 0/1 and the craft stops.

Log facts:

- Biggest search: **88,803 expansions in 326 filter/factory contexts**. Per 30 s: up to 444,014 expanded, 3,900 skipped. Frames of 0.9–1.0 s remain.
- Nudges never mention silos: for raw resources they only ask a refinery. Releasing items from a silo is up to the game's search.

Changes in 1.1.2-dev:

- **A factory restarts the context.** Beyond a factory, the search looks for that factory's own inputs, however the route got there. So only the last factory and the filters after it count. This should cut the 326 contexts, which came from the same factories in a different order.
- **Ctrl+Shift+D test switch**: turns the search fix off or on in game and makes every machine search again (one big search each). The log says `test switch … search fix ON/OFF`. ❓ If the silo releases with the fix OFF, the fix hides the silo route and needs another rule. If it doesn't, the silo problem is elsewhere.

## 1.1.2-dev test (2026-11-21) → 1.1.3-dev: back to the full chain

What the player saw: zero lag spikes, but nothing works any more.

Log facts: the biggest search fell to **1,632 expansions in 6 contexts** (from 88,803 in 326). Fabricators stalled and nudges kept asking.

Reading: the game keeps one pipe tree per route (`ItemPipe.m_Parent`, one parent each). A factory reached through another factory needs its own subtree under that route, or that route can build nothing (`DetermineBuildableTypes` goes up the tree). Restarting the context at a factory gave those subtrees to only one route. ❌ Dead end.

1.1.3-dev: the context is the full chain of filters and factories again (as in 1.1.1-dev, which crafted fine and had ~1 s spikes). The Ctrl+Shift+D test switch stays, for the silo question.

## 1.1.3-dev test (2026-11-21): accepted

The player ran the stress test on 1.1.3-dev: it passed. Very small spikes when asking a fabricator for a block, a medium one when adding a factory. Player: "it's enough". The silo question (red-orange staying in its silo under 1.1.1-dev) did not come up again.

## 1.1.0 release (2026-11-21)

Released at the player's request. Same behaviour as 1.1.3-dev, minus the test tools (the Ctrl+Shift+D switch and the lag spike detector):

- force-pull from adjacent conveyors;
- nudges ordering idle factories;
- the search fix (`DedupSearchHandler`, keyed by stack, previous stack and full filter/factory chain).

The 30 s summary and nudge lines stay in the log.

## 1.1.0 report (2026-11-21) → 1.1.1-dev: crafts stuck after a reload

What the player saw: a fabricator set to repeat (conveyors), left alone while the player went far away. Back at the base it had made some, then stopped: every input at 1/1, no production.

Log facts:

- The tech was unloaded and reloaded (`routing tech` again, 253 handlers wrapped anew).
- While away, ~5,500 vanilla `… serializing held item, lookup failed` lines (silos, conveyors, filters; not the fabricator).
- No errors from the mod. After the return, no pulls and no nudges (nothing missing).

From the IL (`ModuleItemConsume`):

- `TryBeginOperating` starts a craft only when the consume slot holds an item and `outputQueue` is empty. It moves that item to the operate slot and sets `m_FirstOperatingHeartbeat`.
- `OnOperate` calls `FinishOperating` only when `OperatingBeatsLeft` (= `m_FirstOperatingHeartbeat` + recipe beats − `HeartbeatCount`) is **exactly 1**. `FinishOperating` outputs the item, then repeats (`ResetRemainingInputs`) or clears the recipe.
- On load, `OnSerialize` restores `m_FirstOperatingHeartbeat = -(beats done)`, which assumes `HeartbeatCount` restarts at 0. If it doesn't, beats left drops below 1 at once and the craft never finishes. `TryBeginOperating` then waits forever for an item in the consume slot, which is already in the operate slot.

Fix in 1.1.1-dev (**unstick**):

- When a machine has a recipe, no inputs remaining, is not operating, has an empty consume slot and an empty `outputQueue` for 10 s, the mod shifts `m_FirstOperatingHeartbeat` so that 2 beats are left.
- The game then finishes the craft itself on the next heartbeat, and repeat carries on. No free items: the inputs were already consumed.
- Log: `unstick: '…' had all its inputs but its craft timer was lost (beats left N); finishing the craft.`
- ❓ To check in game: go far away with a fabricator on repeat, come back, and see whether it carries on (and whether `unstick` shows in the log).

## 1.1.1-dev long run → 1.1.2-dev: refinery not fed from silos (diagnostic build)

- The 1.1.1-dev unstick worked in game: on reload, two machines had "beats left -45" and were finished.
- Report: after a long run, green and red-orange ore stayed in the silos and the refinery made nothing.
- Log: the refinery `GSO_Refinery_222` (-15,4,6) was never "stuck" itself (no recipe waiting on ore). The
  component factory (0,7,-5) was stuck on Chunk 15/19 and the nudge asked the refinery right before the session ended.
- From the IL:
  - A silo's search handler is trivial: expand always says "Processed", collect offers all items. The dedupe can't hide silo contents.
  - `LookForItems` rebuilds the structure only when dirty (`OnCraftingSetupChanged`), but collects items fresh every call: a stale structure can't hide new ore.
  - A silo releases an item only to `TechHolders.GetRequestedItemNextHop(item)`, set when a search's build pass requests it.
  - Build pass: strict pass, then a partial pass where missing raw chunks are allowed. A converter is used once per pass.
- Not found yet: whether the ore was never requested (search/build side) or requested and blocked (route side).
  1.1.2-dev adds to every nudge line, per missing type: count in silos and on belts, how many the game asked for,
  the silo item's next hop, the factory that makes it (idle/busy), and the same counts for that factory's inputs.

## 1.1.2-dev run → 1.1.3-dev (post-1.1.0): green ore never requested

- Nudge line: factory (0,7,-5) missing Chunk 19 (ErudianCrystal); ore Chunk 18 (EruditeShard): silos 221 (asked 0), belts 13 (asked 0).
  Red-orange (IgnianCrystal) from the same refinery was delivered.
- From the IL:
  - Only manual machines search (`ThisConsumerMakingAnyItemRequests`: `m_ManualControl` and player requester).
    The fabricator's one search orders the whole chain every heartbeat.
  - A non-manual machine (refinery) has no current recipe, and `CanAcceptRecipeRequest` is always true for it.
  - A converter (`ModuleItemConsume.HandleExpandSearch` → `PushConverter`) or filter (`PushFilter`) opens a new pipe
    each time it is expanded, i.e. once per previous stack.
- Cause: with the dedupe, the stacks behind a refinery were split between those sibling pipes (first arrival wins per belt).
  The build pass uses the first sibling that works. In the partial pass a missing raw ore counts as fine, so the refinery
  was ordered from a sibling without the green silo, and the ore was never requested.
- Fix: converters and filters are expanded once per filter/factory context (key: holder, no previous stack),
  so a single pipe holds everything behind them.

## 1.1.3-dev run → 1.1.4-dev: black ore never requested, components started by hand

- Nudge line: factory (-3,7,-5) missing Chunk 9 (CarbiusBrick); ore Chunk 8: silos 172 (asked 0). Searches got lighter (37,569 expansions vs 110,188).
- From the IL:
  - `ModuleItemConsume.HandleExpandSearch` pushes a converter only when the search enters by `m_Output.stack`
    (and `m_CanHonourRequests`); from any other stack it returns None.
  - `ModuleItemFilter` pushes a filter unless the search came from `PullFromStack`.
- 1.1.3-dev bug: the once-per-context key (holder) also counted those do-nothing arrivals. A refinery or factory first touched
  from its input side was then skipped when the search reached its output, so it was never ordered.
- Fix: arrivals that open no pipe go straight to the game's handler and are not counted. Only pipe-opening arrivals use the once-per-context key.

## 1.1.4-dev run → 1.1.5-dev: components ordered one at a time, last one never made

- Log: four "Recursion error in item list request search" right after the save loaded, before "routing tech" (the first tech
  scan is 2 s in). Then `searches 0` all session: nothing dirtied the structures, so the fabricator kept a vanilla search
  cut off at 1,000,000 steps, which saw only part of the base.
- Earlier runs hid this whenever the player changed a craft or a block (`OnCraftingSetupChanged` dirties the search).
- Fix: after a router's first wrap, call `ItemListRequest.FlagStructureAsDirty` on every machine of the tech, so each search is rebuilt with the dedupe.

## 1.2.0 (release, 2026-11-21)

1.1.5-dev passed the player's stress test, with components made in parallel. Remaining spikes: one search rebuild each
(about 100,000 steps vs 1,000,000 vanilla), only after loading, starting a craft or placing a block.
Possible next step if needed: dedupe belts once per search context (drop the previous stack from the key); risky, needs a stress test.

## 1.2.1-dev: smaller and fewer search rebuilds

- Measured on 1.2.0: a rebuild is ~389,000 expansions in 1,237 filter/factory contexts, with only ~1% repeats skipped.
  Each context already walks each belt about once, so dropping the previous stack from the key would save little.
  The cost is the number of contexts.
- What rebuilds a search (IL scan of every method): only `TechHolders.CraftingSetupChanged`, sent by
  `TechHolders.OnBlockAddedOrRemoved` (subscribed to the tech's `AttachEvent`/`DetachEvent`: any block),
  `ModuleItemConveyor.FlipLoopDirection` and `ModuleItemFilter.Internal_SetAcceptMode`. Starting a craft does not.
- Fix 1: the router replaces the game's attach/detach handler with its own. Blocks with a `ModuleItemHolder` or
  `ModuleRecipeProvider` go through as before. For other blocks, the game's handler still runs (it re-places the stack
  arrows) with `CraftingSetupChanged` swapped for an empty event, so no search is dirtied. The game's handler is put back
  on shutdown. On tech recycle (`TankRecycledEvent`) ours is removed and the game's handler is left alone, because the game
  unsubscribes it and checks the events are empty.
- Fix 2: factory branches that can never be used are cut. The build pass only asks a factory branch for items its
  parent needs. Needed set: the root uses the searching machine's recipe inputs; a factory uses the inputs of its recipes
  whose output the parent needs; a filter uses its parent's set. A factory with no recipe making a needed item answers
  like a factory that can't take orders (`ProcessedAndNonProcessed`, no branch). Unknown recipes mean no cut.
- Log: the 30 s summary adds "useless factory branches cut" and how many placed/removed blocks were logistics vs plain.

## 1.2.1-dev run → 1.2.2-dev

- Rebuilds fell from ~389,000 to ~18,000 expansions (58 contexts, 301 factory branches cut).
- After the player came back (base unloaded, then reloaded, crafts unstuck), the fabricator's search ordered nothing.
  The nudge ordered idle factories, but the game cancelled them on the next heartbeat. From the IL
  (`ModuleItemConsume.OnHeartbeat`): a requester-2 recipe with inputs still missing is cancelled whenever the requester
  didn't ask again this heartbeat. Suspect: the cut at the root used the fabricator's `GetAllRecipes`, which may not hold
  the block being made (a GeoCorp battery on the HE fabricator). The cut is now applied only under factories.
- Diagnostic: when no idle machine can make a type, the stuck line lists each machine that could, with its recipe,
  requester, repeat, missing count, operating, beats left, heartbeats since last asked, and whether it would accept.
- Triple lag spikes: possibly remote play. Also, `ManScreenshot.RenderTechImage` (respawn screen, tech manager,
  snapshots, invader screen) spawns a copy of the tech, and `ModuleItemHolder.OnSerialize` logs an error with a stack
  trace for each held item (`LookupSerializedVisible` fails), ~700 per render on this base.

## 1.2.2-dev run → 1.2.3-dev: finding the remaining spikes

- Stress test passed. After load: 0 search rebuilds all session; 1–9 "plain" block events per 30 s were kept from
  rebuilding. So the remaining spikes are not the item search.
- The thumbnail error bursts (~1,800 errors each) follow `UITechManagerHUD.Show`: opening the Tech Manager renders every
  tech. It only costs when that screen opens.
- 1.2.3-dev adds `SpikeWatch` (dev only, remove on release). For each frame over 80 ms it logs the time since the
  previous spike, GC collections and heap size, item heartbeats, search steps, block events, and how many lines the
  game logged in that frame.

## 1.2.4-dev to 1.2.6-dev: what the remaining spikes were

- Tooling: Harmony 2.4.3 (net472, `mods/_lib/0Harmony.dll`) is shipped next to the mod through mod.json `references`
  (ModManager.ps1 compiles against it and copies it). `HarmonyLoader` resolves it from the mod folder.
- 1.2.4-dev profiler (dev only): Harmony prefix/postfix timers on 90 per-frame game methods (Man*/Mode* Update,
  Tank, TechHolders, TileManager, save and screenshot paths). Findings in ClaudeSandbox:
  - The ~135 ms spike every 60.1 s was `ManSaveGame.Save`, i.e. the autosave (`ManGameMode.UpdateAutoSaveMode`). It
    makes 25–32 MB of garbage per save: heap +112 MB/min with saves vs +28 MB/min without, so the autosave also
    drove most of the 300–800 ms garbage collections.
  - The game has no menu option: `ManGameMode.SetAutoSaveTime` is public but never called, so the interval is the
    default 60 s (raised only by `QualitySettingsExtended.MinimumAutoSaveTime`).
  - The mod's own cost is ~0.1 ms a frame. Load-time freezes (`ManMods.Update` 3 s, `Tank.Update` 6.5 s) happen once.
- 1.2.5-dev `GameFixes` (permanent):
  - Autosave every 5 minutes (the player's choice), set once ManGameMode exists, and restored on unload.
  - Harmony prefix and finalizer on `ManScreenshot.CreateRenderableTech` mute `Debug.unityLogger` while the
    thumbnail copy is built. Opening the Tech Manager went from ~1,800 errors and a freeze to 0 errors, no spike.
- Result: no frame over 80 ms for 6 minutes between autosaves; heap growth 12 MB/min (was 112). One autosave
  (~135–360 ms) every 5 minutes is what's left, plus GC roughly every 40 minutes instead of every 4.
- 1.2.6-dev: dev tools removed (SpikeWatch, GameProfiler, routing-off switch).

## 1.3.0 (release, 2026-11-22)

1.2.6-dev released after the player's play test: a few small spikes remain, "not a problem to play". Contents: plain
blocks don't rebuild searches, useless factory branches cut, autosave every 5 minutes, Tech Manager thumbnails muted,
factory state in stuck lines. Harmony 2.4.3 ships next to the mod DLL.
