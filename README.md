# Rust to Dust

The game side of **Rust to Dust**, a Weksa setting. Earth is absorbed by a
galaxy-spanning empire through culture, not conquest, and its battle royale is an
imperial broadcast where crude human war machines fight for an audience.

The lore lives in Weksa: `settings/rust-to-dust/` in
[GameCult/Weksa](https://github.com/GameCult/Weksa) (setting, story, battle
royale, aliens, language design). This repo holds no lore.

## What is here today

Nothing runnable yet. This repo is the home for the mech work now being
prototyped:

- mechs kitbashed from parts with [Brokkr](https://eureka.gamecult.org/forge/GameCult/Brokkr)
  (armour shells, ribs, cuts, joints, hoses, frames);
- a mechanical rig with one bone per degree of freedom, driven rams and linkages;
- generic walk and combat animation retargeted onto each chassis.

That work currently lives on `nibu/fable-*` experiment branches in
GameCult/Brokkr and moves here as it settles.

## Planned, not live

- Mech parts library and chassis definitions.
- Rig generator and goal-space retargeting solver.
- A playable walk-and-fight prototype.
