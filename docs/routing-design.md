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

## Before building: the loop test

The player breaks the conveyor loop (or moves the starved fabricator off it) with FabricatorRefresh **OFF**, then checks whether `Recursion error in item list request search` disappears from `output_log.txt` and the circling stops. If it does, the loop is confirmed as the trigger.
