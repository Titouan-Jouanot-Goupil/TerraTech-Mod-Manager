# IndestructibleResources (release 1.0.0, 2026-11-22)

Loose resource chunks (on the ground, on belts, in silos) can't be destroyed by shooting them. Rocks, trees and crystal
nodes still break and drop chunks.

- How: Harmony prefix on `Damageable.TryToDamage` (every hit goes through it). If the damaged object has a
  `ResourcePickup` component (a chunk), the hit does 0 damage and the game's method is skipped.
- Log: "blocked N hits on loose chunks in the last minute".
- Needs `mods/_lib/0Harmony.dll` (mod.json `references`), shipped next to the mod DLL.
