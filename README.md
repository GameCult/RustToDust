# Rust to Dust

The game side of **Rust to Dust**, a Weksa setting. Earth is absorbed by a
galaxy-spanning empire through culture, not conquest, and its battle royale is an
imperial broadcast where crude human war machines fight for an audience.

- **Website & Live Lobby Status:** [rtd.gamecult.org](https://rtd.gamecult.org/) (`rtd.gamecult.org:3076`)
- **Play / Download (Win64, Free, MIT):** [gamecult.itch.io/rtd](https://gamecult.itch.io/rtd) · [GitHub Releases](https://github.com/GameCult/RustToDust/releases)
- **Feedback & Community Chat (`#rtd:gamecult.org`):** [Join `#rtd` via Bifrost Invite](https://bifrost.gamecult.org/invite#C5GiKezvjgP45DBjZe75Oax9cT4oU1shEH9sGALBerU)

The lore lives in Weksa: `settings/rust-to-dust/` in
[GameCult/Weksa](https://github.com/GameCult/Weksa) (setting, story, battle
royale, aliens, language design). This repo holds no lore.

## What is live today (`nibu/rtd-prototype`)

- **`RustToDust.Core`**:
  - Aetheria 2D grid chassis (`Dorsal` vehicles/quadrupeds and `Coronal` bipeds),
    conductive/radiative heat transfer, trapezoidal thermal plateau curves,
    localized armor + core destruction, and live cargo-to-hardpoint swapping.
  - 15 Brokkr playable chassis (`jackal`, `mule`, `ferret`, `hornet`, `mammoth`,
    `ironclad`, `anvil`, `condor`, `breaker`, `paladin`, `raptor`, `manticore`,
    `bastion`, `spectre`, `kestrel`), 9 human salvage modules, and 6 Imperial
    modules (plus procedural weapon variants).
  - Shrinking `SpectatorRing` perimeter (`Tourist`, `Patron`, and `Exemplar`
    tiers with `Neutral` / `Cleared` / `Provoked` stances and Weksa-voiced
    `BroadcastFeed` commentary).
  - `TerrainField`: deterministic `1536m x 1536m` desert terrain (`8x8`,
    `192m x 192m` tile grid) and a `3072m x 3072m` Sion, Switzerland alpine
    arena (`6145x6145` `0.5m` DEM in `heightmap_05m.u16z` across `16x16` `192m`
    tiles, `6x6` spatial building tiles, `2319` buildings with RCOL collision,
    and `6,500` Sion trees in `trees_sion.bin`), plus runtime crater / tire-track /
    thermal-scorch / tree-state scar ledger.
- **`RustToDust.Ymir`**:
  - `ArenaSession` bridging `MatchState` onto `Ymir.Box3D` (ABI 22 `Box3DSoaWorld`)
    with 4-corner spring-damper terrain support, angular-locked upright walkers,
    Sion `StaticHeightField` + `StaticMesh` building/tree physics, raycast weapons,
    terrain crater/scorch impacts, and AI contenders + perimeter spectators.
- **`RustToDust.Net` / `RustToDust.Server` / `RustToDust.Directory`**:
  - QUIC multiplayer server (`RustToDust.Server`, with UDP `RTDP` ping probe),
    client snapshot/prediction session (`RemoteArenaSession`), and HTTP server
    directory (`RustToDust.Directory`).
- **`tests/RustToDust.Tests`**:
  - Behavioral xUnit suite covering Aetheria grid heat, spectator ring clearance,
    Ymir vehicle driving/combat/swapping, procedural/dynamic terrain relief,
    Sion map parity + LOS, and network/scar ledger behavior.
- **`client/` (Godot 4.7.2 Mono) & `RustToDust.HbGpu`**:
  - Dual-arena 3D client (`RTD_MAP=sion` or `RTD_MAP=desert`, selectable in Solo
    Lobby and Host Match) supporting the procedural desert bake and the `3072m`
    Sion map (LOD1/LOD2 building tiles + `6,500` instanced trees), Brokkr
    mechanical rigs rendered via `MultiMeshPartPool` + `mech_paint.gdshader`,
    `PomDecalPool` combat scars, single-draw-call `HbGpuCanvas` HUD (`rtd_hbgpu`
    + HarfBuzz 15.2.0 `hb-gpu`), `Settings → Graphics` (`SettingsOverlay` +
    `GraphicsSettings`), tactical radar, clickable Aetheria Hardpoint & Heat
    schematic, and Imperial Broadcast chyron.
  - Sion terrain and building data attribution: `"Federal Office of Topography swisstopo"`.
  - Hybrid 3D combat audio (`ArenaAudioSystem` + `ProceduralAudioBank` + `WalkerFootstepTracker`):
    curated weapon/mechanical WAVs by **Haven Kendrick** (`assets/audio/haven/`,
    see [`assets/audio/ATTRIBUTION.md`](assets/audio/ATTRIBUTION.md)) paired with
    deterministic `PcmSynth` GRF-synced footsteps, vehicle/servo loops, impacts,
    and 2D UI cues behind a separable `WetMixMode` room stage.

## Build, test, and run

Requires sibling checkouts of `Ymir` (`YMIR_ROOT`), `CultLib` (`CULTLIB_ROOT`),
and `Thing` (`THING_ROOT`) beside `RustToDust`, CMake, a C/C++ compiler,
.NET SDK 8/10, and Godot 4.7.2 Mono (`--path client`).

```bash
# Run the behavioral test suite
dotnet test tests/RustToDust.Tests/RustToDust.Tests.csproj -c Release

# Build the Godot 4.7.2 Mono client assembly (also builds Ymir native Box3D and rtd_hbgpu)
dotnet build client/RustToDust.Client.csproj -c Debug

# Run the playable 3D client (defaults to Sion; set RTD_MAP=desert for the procedural desert ring)
godot --path client

# Run the headless Godot smoke test
godot --headless --path client res://tests/Smoke.tscn

# Build (and optionally publish to Forgejo) the standalone Win64 release zip
pwsh -File tools/build_release.ps1 [-Publish]
```

## Contributing: Adopt a Sion Landmark

Sion, Switzerland is modeled from real `swisstopo` terrain and `swissBUILDINGS3D`
footprints, with procedural/destructible architectural upgrades layered on top.
If you or your coding agent want to upgrade a specific cathedral, castle, bridge,
or Old Town block, see [`docs/adopt-sion-landmark.md`](docs/adopt-sion-landmark.md)
for the landmark registry, deduplication check, geometry/fracture rules, and
one-command `--map-tour` verification workflow.
