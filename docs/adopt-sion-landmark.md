# Adopt a Sion Landmark

A self-contained guide for contributors and coding agents upgrading real-world landmarks and blocks in **Rust to Dust**'s `3072m x 3072m` Sion, Switzerland arena (`assets/maps/sion/`).

Use standard PR title format: **`[Sion Landmark] <slug>`** (for example `[Sion Landmark] tourbillon-castle`).

---

## Step 0: Deduplication Check (Mandatory Before Editing)

Before touching any asset or grammar file, check that no open PR or recent commit already owns `<slug>`:

1. **Check open GitHub PRs and recent commits:**
   ```bash
   gh pr list --repo GameCult/RustToDust --state open --search "[Sion Landmark]"
   git log -n 20 --grep="Sion Landmark" --oneline
   ```
2. **Check Forgejo mirror (if contributing there):** inspect open PRs at `https://eureka.gamecult.org/forge/GameCult/RustToDust/pulls` for `[Sion Landmark]`.
3. **Check the Registry Table below:** confirm your target `<slug>` is `Available` (or coordinate on the existing PR if `In Progress`). Do not open a duplicate PR for an already-claimed slug.

---

## Sion Landmark Registry

All arena coordinates are in Sion map space relative to `metadata.json` (`centerE = 2594150.0`, `centerN = 1120050.0`, `baseElevationM = 483.41`, `+X = East`, `-Z = North`, `EPSG:2056` LV95).

| Slug | Landmark / Block | Manifest ID / Anchor | Tile `[tx, tz]` | Arena `(X, Z)` m | LV95 `(E, N)` | Status |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `valere-basilica` | Basilique de Valère & Bastion | `sion_1365` | `[3, 2]` | `(113.12, -210.71)` | `(2594263.1, 1120260.7)` | Partial (recipe v1) |
| `tourbillon-castle` | Château de Tourbillon & Donjon | `sion_1250` | `[3, 2]` | `(313.90, -508.52)` | `(2594463.9, 1120558.5)` | Available |
| `place-de-la-planta` | Place de la Planta & Palais du Gouvernement | `geotag: place_de_la_planta` | `[2, 2]` | `(-407.98, -76.19)` | `(2593742.0, 1120126.2)` | Available |
| `cathedrale-notre-dame` | Cathédrale Notre-Dame de Sion | `sion_1247` | `[2, 2]` | `(-273.56, -243.34)` | `(2593876.4, 1120293.3)` | Available |
| `rue-du-grand-pont` | Rue du Grand-Pont & Hôtel de Ville | `geotag: rue_du_grand_pont` (`{431CEB6B}`) | `[2, 2]` | `(-176.20, -331.50)` | `(2593973.8, 1120381.5)` | Available |
| `chateau-de-la-majorie` | Château de la Majorie & Tous les Saints | `sion_1699` / `sion_1773` | `[2, 2]` / `[3, 2]` | `(-54.85, -168.35)` | `(2594095.2, 1120218.4)` | Available |
| `eglise-st-theodule` | Église Saint-Théodule | `sion_1268` | `[2, 2]` | `(-299.71, -185.03)` | `(2593850.3, 1120235.0)` | Available |
| `gare-sbb-plaza` | Gare de Sion SBB Plaza & Underpass | `geotag: av_de_france_roundabout` | `[2, 3]` | `(-275.40, 458.00)` | `(2593874.6, 1119592.0)` | Available |
| `stade-de-tourbillon` | Stade de Tourbillon & Stands | `sion_2284` | `[4, 2]` | `(983.69, -114.71)` | `(2595133.7, 1120164.7)` | Available |
| `pont-sur-le-rhone` | Pont sur le Rhône (South Crossing) | `crossings: steep_road_042` | `[2, 4]` | `(-278.00, 761.96)` | `(2593872.0, 1119288.0)` | Available |
| `la-sionne-bridges` | La Sionne Old Town Culverts & Footbridges | `sion_1904` / `oldtown-66-306` | `[2, 2]` | `(-65.31, -302.02)` | `(2594084.7, 1120352.0)` | Available |
| `patinoire-ancien-stand` | Patinoire de l'Ancien Stand | `sion_0133` | `[1, 3]` | `(-983.07, 417.37)` | `(2593166.9, 1119632.6)` | Available |

*(Update the `Status` column for your chosen `<slug>` in the same PR so future contributors see it claimed.)*

---

## Procedural & Destructible Geometry Rules

1. **Preserve swisstopo parity:** Ground contact (`GroundY`), roof silhouette (`RoofY`), and `buildings_manifest.json` footprints come from `swissALTI3D` + `swissBUILDINGS3D`. Never float foundations above `TerrainField.SampleHeight` or block adjacent street clearance (`streets_sion.rstr` / `crossings_sion.json`).
2. **Respect constructive grammar & fracture invariants:**
   - Destructible building zones (`SionCityCatalog`, `SionCityDestructionState`, `ConstructiveBuildingGrammar.cs`) use deterministic `WallCell`, `CornerQuoinColumn`, `FramedWindowUnit`, and `FloorSlabQuadrant` structural members.
   - Structural destruction mutates bitmasks (`ZoneMask` / `ColVersion`), never per-frame heap allocations or dynamic shader compiles.
   - Keep `ConstructiveFacadeStyle` (`HeritageOldTown`, `SwissCrepis`, `VissigenConcrete`, `IndustrialSteel`) and masonry/wall recipes (`WallAssemblyRecipe.cs`) coherent with the building's `ArchStyle` and `MicroZone`.
3. **Geometry & draw-call budget:**
   - Keep per-building additions within the `6x6` spatial tile mesh staging budget (`SionTileMeshStaging.cs`, `512m x 512m` tiles): no unbatched per-brick `MeshInstance3D` nodes, no new `ShaderMaterial` per landmark, and no runtime `GLTF` parsing on the frame thread.
   - Collision meshes (`RCOL` / `Ymir.Box3D` static shapes) must stay convex/manifold and pass `SionMapTests` & `ConstructiveGrammarTests` with zero nav-pocket regressions.
4. **Attribution:** Any reference photos used for proportion/facade matching must keep compatible open licenses (e.g. Wikimedia CC BY-SA, swisstopo Open Government Data).

---

## Preview in 1 Command (`--map-tour`)

Create a tiny 1-to-3 pose JSON manifest (for example `/tmp/tour_<slug>.json`) using your landmark's LV95 or Arena coordinates:

```json
[
  {
    "id": "tourbillon_approach",
    "lv95E": 2594420.96,
    "lv95N": 1120525.38,
    "heightM": 4.0,
    "yawDeg": 252.0,
    "pitchDeg": -10.0,
    "fovDeg": 56.0,
    "source": "contributor-preview",
    "note": "Chateau de Tourbillon landmark check"
  }
]
```

Render deterministic screenshots directly from the built client:

```bash
godot --path client -- --map-tour /tmp/tour_<slug>.json --tour-out /tmp/tour_out_<slug>
```

For headless validation without a GPU window, also run:

```bash
dotnet test tests/RustToDust.Tests/RustToDust.Tests.csproj -c Release --filter "FullyQualifiedName~SionMapTests|FullyQualifiedName~ConstructiveGrammarTests"
godot --headless --path client res://tests/Smoke.tscn
```

---

## PR Checklist & Template

- **PR Title:** `[Sion Landmark] <slug>`
- **Description:**
  - **Landmark & Slug:** `<slug>` (tile `[tx, tz]`, Arena `(X, Z)`)
  - **Step 0 Dedup Check:** Confirmed no open `[Sion Landmark]` PR or commit claims `<slug>`
  - **Changes:** Summary of grammar/recipe/mesh/collision edits + registry table status update
  - **Verification:** Attach before/after `--map-tour` PNGs + `SionMapTests` / `ConstructiveGrammarTests` / `Smoke.tscn` results
