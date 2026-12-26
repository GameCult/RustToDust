# Ground Overrides (Cycle 6 Wave 1 Stub)

Declarative terrain/ground overrides (`assets/maps/sion/overrides/ground/*.json`) are **intentionally disabled in Cycle 6 Wave 1** while Urban TIN Cuts 2-4 (`ground_sion.rsgd`, `bake_sion_ground_tin.py`, `TerrainRenderer.cs`, `StreetRenderer.cs`) land in parallel.

- Wave 1 rule: any `*.json` placed under `overrides/ground/` raises a loud error from `sion_overrides.load_ground_overrides()`.
- Wave 2 will rebase onto `ground_sion.rsgd` and wire declarative terrain patch loading here.
