# Terrain PBR Material Attribution (Cut 19a-1)

All photographic base scans used to bake `assets/materials/terrain_pbr/` are dedicated
to the public domain under **CC0 1.0 Universal** (`https://creativecommons.org/publicdomain/zero/1.0/`).
Each material was color-calibrated to Sion (Valais, Switzerland) physical linear targets,
normalized for seamless wrapping, and packed into `albedo`, `normal` (OpenGL tangent),
and `ormh` (`R=AO, G=Roughness, B=Specular, A=Height`) `1024x1024` textures by
`tools/materials/bake_terrain_pbr.py`.

| Layer | Slug | Provider | Source Asset ID | License | Source URL |
|---:|---|---|---|---|---|
| 0 | `00_valais_cliff` | PolyHaven | `cliff_side` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/cliff_side> |
| 1 | `01_alpine_turf` | PolyHaven | `grass_ground` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/grass_ground> |
| 2 | `02_scree_rubble` | PolyHaven | `gravel_stones` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/gravel_stones> |
| 3 | `03_urban_paver` | PolyHaven | `cobblestone_pavement` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/cobblestone_pavement> |
| 4 | `04_asphalt` | PolyHaven | `asphalt_04` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/asphalt_04> |
| 5 | `05_river_shingle` | PolyHaven | `river_small_rocks` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/river_small_rocks> |
| 6 | `06_alpine_snow` | PolyHaven | `snow_02` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/snow_02> |
| 7 | `07_desert_sand` | PolyHaven | `sand_01` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/sand_01> |
