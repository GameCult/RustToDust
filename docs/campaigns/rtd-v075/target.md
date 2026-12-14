# Campaign rtd-v075: drivable tracked rigs, real destruction & trees, directed drones, and grounded Sion visuals

## Why

With `v0.7.4` (`rtd-match-end`, 72/72 = 100% completion), matches finish reliably
and Wheeled/Walker rigs traverse 95.3% of Sion. Five playtest and look-dev gaps
remain:

1. Tracked chassis (`ironclad`, `mammoth`) climb worse than Wheeled in physics
   (`0.65 m/2 m` vs `1.25 m/2 m`), leaving Tracked at 61% Sion connectivity.
2. Buildings leave an unkillable `InteriorCore` pillar anchored to `Plinth`
   (`8,500` HP, non-breachable, never cascades), and projectile detonation does
   not sum `DirectDamage + SplashDamage`, so rockets never breach Masonry/Stone/Concrete.
3. Multi-stem `Variant == 2` tree copses (>1,000 trees) render 3–4 offset visual
   trunks while placing one invisible Box3D collider in the empty center gap.
4. 240 camera drones buzz generically instead of framing shots; cutting 4× to ~60
   with real framing poses feeds `KillShotCam` and future live broadcasts while
   cutting drone CPU ~75%.
5. Non-SDFGI `AmbientSource.Sky` makes shadowed canyon walls glow brighter than
   cobalt-blue floors, and raw survey data shows through Sion's buildings and plazas.

## Design truths this campaign produces

- **tracked-outclimbs-wheeled**: Tracked chassis out-climb Wheeled in real physics
  and reach `>= 95%` Sion `PassableInGiant` under recalibrated `GroundTraversal`.
- **buildings-collapse-cleanly**: Destroying surrounding `WallBay`s cascades
  `InteriorCore` and roof zones; projectile detonation sums direct + splash so
  rockets and heavy ordnance breach masonry/stone/concrete cleanly.
- **trees-match-colliders**: Multi-stem `Variant == 2` copses emit per-stem Box3D
  colliders matching their visual stems (no invisible center prism, no ghost outer trunks).
- **drones-frame-real-shots**: ~4× fewer drones (`~60` Sion / `~20` Desert) run
  distinct cinematic framing behaviors and expose real camera poses consumed by
  `KillShotCamController` (with swat-degraded fallback) at lower CPU cost.
- **non-sdfgi-grounding**: Sky-IBL horizon clamp + 2.5D 4-cardinal heightfield
  sky-visibility + dynamic sun-facing facade bounce GI + `Low` SSAO on `High`
  eliminate the shadowed-wall-brighter-than-floor inversion within `<= 15.5 ms`
  on GTX 1070 1080p, updating dynamically on building collapse.
- **sion-lookdev-normalized**: Systemic wins from the 3 geotagged Sion look-dev
  slices (SBB micro-zone fix, `Offenes Gebaeude` skip, `OldTown -> HeritageOldTown`
  + 15 m townhouse banding + pitched slate roofs/awnings, terraced vineyard
  hillsides, civic plaza flattening, verified geotag poses) land cleanly in the
  generator and shaders without one-off hacks.
- **completion-holds**: Sion and Desert ArenaBench completion stays `>= 95%`.
