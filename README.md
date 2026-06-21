# Hide World Layers

An Eco server mod that hides map overlays from players — world layers, property, settlement influence
overlays/radius circles, world markers, and minimap object icons (buildings, trees, players, animals).
Intended for roleplay servers where the map should reveal nothing about the world.

## Admin commands

The overlays can be toggled at runtime (Admin only):

| Command | Effect |
| --- | --- |
| `/layers hide` | Hide all map overlays and markers for everyone. |
| `/layers show` | Restore world layers, property, settlement influence and markers for everyone. |

Notes:

- The mod **starts hidden on every server start** — the shown/hidden state is not persisted, so a restart
  while shown re-hides automatically.
- **Minimap object icons** (buildings, trees, players, animals) stay hidden at all times and are not affected
  by `/layers show`.
- **Player-dropped markers** are deleted while hidden, so they do not come back on `/layers show`
  (auto-generated markers such as work orders do).

## Building

Targets `net10.0-windows` and references the server projects (`Eco.Core`, `Eco.Gameplay`, `Eco.Mods`,
`Eco.Plugins`, `Eco.Simulation`). Place the folder alongside those projects under `Server/` to build, or let
the server's ModKit compile it from `Mods/UserCode/`.
