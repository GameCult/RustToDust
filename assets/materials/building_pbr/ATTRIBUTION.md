# Building PBR Material Attribution (Cut 19b-1)

All photographic base scans used to bake `assets/materials/building_pbr/` are dedicated
to the public domain under **CC0 1.0 Universal** (`https://creativecommons.org/publicdomain/zero/1.0/`).
Each material was color-calibrated to Sion (Valais, Switzerland) architectural linear targets,
normalized for seamless wrapping with unbiased neutral-128 tangent normals, and packed into
`albedo`, `normal` (OpenGL tangent), and `ormh` (`R=AO, G=Roughness, B=Specular, A=Height`)
`1024x1024` textures by `tools/materials/bake_building_pbr.py`.

| Layer | Slug | Provider | Source Asset ID | License | Source URL |
|---:|---|---|---|---|---|
| 0 | `00_crepis_plaster` | PolyHaven | `plastered_wall` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/plastered_wall> |
| 1 | `01_valais_moellons` | PolyHaven | `rustic_stone_wall` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/rustic_stone_wall> |
| 2 | `02_limestone_ashlar` | PolyHaven | `stone_wall_02` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/stone_wall_02> |
| 3 | `03_backstein_brick` | PolyHaven | `brick_wall_001` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/brick_wall_001> |
| 4 | `04_board_concrete` | PolyHaven | `concrete_wall_001` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/concrete_wall_001> |
| 5 | `05_corrugated_metal` | PolyHaven | `corrugated_iron` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/corrugated_iron> |
| 6 | `06_clay_roof_tiles` | PolyHaven | `clay_roof_tiles` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/clay_roof_tiles> |
| 7 | `07_slate_roof_lauzes` | PolyHaven | `roof_slates_02` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/roof_slates_02> |
| 8 | `08_bitumen_roof` | PolyHaven | `asphalt_04` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/asphalt_04> |
| 9 | `09_weathered_timber` | PolyHaven | `weathered_peeling_timber` | [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/) | <https://polyhaven.com/a/weathered_peeling_timber> |
