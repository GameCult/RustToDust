using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
    /// <summary>
    /// Authoritative destruction state for each Imperial corner floodlight tower.
    /// Degrades monotonically during a match: Intact (0) -> LampBlackout (1) -> Collapsed (2).
    /// </summary>
    public enum FloodlightState : byte
    {
        Intact = 0,
        LampBlackout = 1,
        Collapsed = 2
    }

    public readonly record struct SionFloodlightPlacement(
        ushort TowerId,
        string Name,
        byte Tx,
        byte Tz,
        float X,
        float GroundY,
        float Z,
        float AimYaw,
        float HeightM,
        float HingeY)
    {
        public int TileIndex => Tz * SionFloodlightCatalog.TileGrid + Tx;

        /// <summary>World-space center of the 6-bay floodlight cowl lenses (pitched -34 deg along AimYaw).</summary>
        public Vector3 LampHeadWorldPos => new(
            X + MathF.Sin(AimYaw) * 0.58f,
            GroundY + HeightM - 0.65f,
            Z + MathF.Cos(AimYaw) * 0.58f);

        /// <summary>Unit world direction of the floodlight beam (-34 deg pitch downward along AimYaw).</summary>
        public Vector3 BeamWorldDir
        {
            get
            {
                const float pitchRad = 34f * (MathF.PI / 180f);
                float cosP = MathF.Cos(pitchRad);
                return new Vector3(
                    MathF.Sin(AimYaw) * cosP,
                    -MathF.Sin(pitchRad),
                    MathF.Cos(AimYaw) * cosP);
            }
        }
    }

    public sealed class SionFloodlightCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;
        public const float DefaultTowerHeightM = 18.0f;
        public const float DefaultHingeY = 2.4f;
        public const float OverhangMarginM = 2.0f;
        public const int ExpectedSionTowerCount = 20;

        private readonly record struct CanonicalSpec(ushort Id, string Name, float X, float Z, float AimYaw);

        // Canonical 20 Sion Imperial Corner & Plaza Floodlight Towers (audited clear of RCGB buildings & RSTR road decks)
        private static readonly CanonicalSpec[] CanonicalSionSpecs =
        {
            new(0,  "Place de la Planta NW",            -362.28f, -145.77f,  1.213f),
            new(1,  "Place de la Planta SE",            -346.69f, -101.65f,  1.680f),
            new(2,  "Gare SBB Plaza West",              -273.65f,  462.34f,  2.364f),
            new(3,  "Gare SBB Plaza East",              -258.48f,  452.39f,  2.353f),
            new(4,  "Place du Midi West",                -69.00f,   12.00f,  1.980f),
            new(5,  "OldTown Grand-Pont Portal",          80.07f,  -93.81f, -2.150f),
            new(6,  "OldTown NW Corner",                -208.48f, -114.45f,  1.401f),
            new(7,  "OldTown Central Cross",              15.00f,  -63.00f, -1.750f),
            new(8,  "OldTown NE Approach",               194.30f,  -59.10f, -1.937f),
            new(9,  "OldTown South Quay",                 78.60f,  163.75f, -2.676f),
            new(10, "Valere West Approach Terrace",       39.00f, -210.00f,  1.350f),
            new(11, "Valere-Tourbillon Saddle",          215.00f, -340.00f,  0.550f),
            new(12, "Tourbillon North Ridge Approach",   193.09f, -768.84f,  0.450f),
            new(13, "Pont de Chandoline North Abutment", 295.00f,  720.00f,  2.800f),
            new(14, "Pont de Chandoline South Abutment",  80.00f,  913.00f, -2.100f),
            new(15, "Stade de Tourbillon NW Plaza",      905.00f, -245.00f,  0.780f),
            new(16, "Stade de Tourbillon SE Approach",  1110.49f,  -34.15f, -2.333f),
            new(17, "Ronquoz Av. de l'Industrie West",  -648.22f,  627.41f,  1.625f),
            new(18, "Ronquoz Central Crossroads",       -180.31f,  584.15f,  0.946f),
            new(19, "Vissigen North Approach",           397.80f,  -82.75f, -1.541f),
        };

        private readonly SionFloodlightPlacement[] _towers;
        private readonly int[][] _tileTowerIndices;
        private readonly int[][] _tilePrewarmOwnerTiles;

        public static readonly SionFloodlightCatalog Empty = new(Array.Empty<SionFloodlightPlacement>());

        public SionFloodlightCatalog(SionFloodlightPlacement[] towers)
        {
            _towers = towers ?? throw new ArgumentNullException(nameof(towers));
            var buckets = new List<int>[TileCount];
            var prewarmBuckets = new List<int>[TileCount];
            for (int i = 0; i < TileCount; i++)
            {
                buckets[i] = new List<int>(2);
                prewarmBuckets[i] = new List<int>(2);
            }

            for (int i = 0; i < _towers.Length; i++)
            {
                ref readonly var t = ref _towers[i];
                if (t.TowerId != i)
                {
                    throw new InvalidDataException($"Floodlight TowerId mismatch at index {i}: got {t.TowerId}.");
                }
                if (t.Tx >= TileGrid || t.Tz >= TileGrid)
                {
                    throw new InvalidDataException($"Floodlight {t.TowerId} tile ({t.Tx},{t.Tz}) out of [0..15] bounds.");
                }
                buckets[t.TileIndex].Add(i);

                // Register every tile touched by the tower's +/-OverhangMarginM AABB so rays or actors
                // entering an overhanging neighbor tile always prewarm the single owner tile without duplicating colliders.
                MapWorldToTile(t.X - OverhangMarginM, t.Z - OverhangMarginM, out byte minTx, out byte minTz);
                MapWorldToTile(t.X + OverhangMarginM, t.Z + OverhangMarginM, out byte maxTx, out byte maxTz);
                for (int tz = minTz; tz <= maxTz; tz++)
                {
                    for (int tx = minTx; tx <= maxTx; tx++)
                    {
                        var list = prewarmBuckets[tz * TileGrid + tx];
                        if (!list.Contains(t.TileIndex))
                        {
                            list.Add(t.TileIndex);
                        }
                    }
                }
            }

            _tileTowerIndices = new int[TileCount][];
            _tilePrewarmOwnerTiles = new int[TileCount][];
            for (int i = 0; i < TileCount; i++)
            {
                _tileTowerIndices[i] = buckets[i].ToArray();
                _tilePrewarmOwnerTiles[i] = prewarmBuckets[i].ToArray();
            }
        }

        public int Count => _towers.Length;
        public IReadOnlyList<SionFloodlightPlacement> Towers => _towers;
        public ReadOnlySpan<SionFloodlightPlacement> AsSpan() => _towers;

        public ReadOnlySpan<int> GetTileTowerIndices(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return ReadOnlySpan<int>.Empty;
            }
            return _tileTowerIndices[tz * TileGrid + tx];
        }

        /// <summary>
        /// Returns all owner tile indices whose floodlight tower geometry (+/-OverhangMarginM) touches tile (tx, tz).
        /// </summary>
        public ReadOnlySpan<int> GetPrewarmOwnerTiles(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return ReadOnlySpan<int>.Empty;
            }
            return _tilePrewarmOwnerTiles[tz * TileGrid + tx];
        }

        public static void MapWorldToTile(float x, float z, out byte tx, out byte tz)
        {
            tx = (byte)Math.Clamp((int)MathF.Floor((x + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            tz = (byte)Math.Clamp((int)MathF.Floor((z + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
        }

        public static float ResolvePadGroundY(float x, float z, TerrainField? terrain, SionStreetCatalog? streets, float fallbackY = 0f)
        {
            float groundY = terrain is not null ? terrain.SampleHeight(x, z) : fallbackY;
            if ((terrain is null || !terrain.IsTinMode) && streets is not null && streets.PopulatedTileCount > 0)
            {
                float streetY = streets.SampleStreetMaxY(x, z);
                if (float.IsFinite(streetY) && streetY > groundY)
                {
                    groundY = streetY;
                }
            }
            return groundY;
        }

        public static string? TryLocatePlacementsJson()
        {
            try
            {
                string propsDir = AssetPathResolver.LocateSubdirectory(
                    "props",
                    dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "sion_floodlights.json")),
                    "containing sion_floodlights.json");
                return Path.Combine(propsDir, "sion_floodlights.json");
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        public static SionFloodlightCatalog CreateSionDefault(TerrainField? terrain, SionStreetCatalog? streets = null)
        {
            string? jsonPath = TryLocatePlacementsJson();
            if (jsonPath is not null && File.Exists(jsonPath))
            {
                return LoadFromJson(jsonPath, terrain, streets);
            }

            var arr = new SionFloodlightPlacement[CanonicalSionSpecs.Length];
            for (int i = 0; i < CanonicalSionSpecs.Length; i++)
            {
                var sp = CanonicalSionSpecs[i];
                MapWorldToTile(sp.X, sp.Z, out byte tx, out byte tz);
                float gy = ResolvePadGroundY(sp.X, sp.Z, terrain, streets, fallbackY: 0f);
                arr[i] = new SionFloodlightPlacement(
                    sp.Id, sp.Name, tx, tz, sp.X, gy, sp.Z, sp.AimYaw, DefaultTowerHeightM, DefaultHingeY);
            }
            return new SionFloodlightCatalog(arr);
        }

        public static SionFloodlightCatalog LoadFromJson(string jsonPath, TerrainField? terrain = null, SionStreetCatalog? streets = null)
        {
            using var stream = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(stream);
            var towersEl = doc.RootElement.GetProperty("towers");
            var arr = new SionFloodlightPlacement[towersEl.GetArrayLength()];
            int idx = 0;
            foreach (var item in towersEl.EnumerateArray())
            {
                ushort id = item.GetProperty("towerId").GetUInt16();
                string name = item.GetProperty("name").GetString() ?? $"Floodlight {id:00}";
                float x = item.GetProperty("x").GetSingle();
                float z = item.GetProperty("z").GetSingle();
                float aimYaw = item.GetProperty("aimYaw").GetSingle();
                float heightM = item.TryGetProperty("heightM", out var hm) ? hm.GetSingle() : DefaultTowerHeightM;
                float hingeY = item.TryGetProperty("hingeY", out var hy) ? hy.GetSingle() : DefaultHingeY;
                float fallbackY = item.TryGetProperty("groundY", out var gyProp) ? gyProp.GetSingle() : 0f;
                float groundY = ResolvePadGroundY(x, z, terrain, streets, fallbackY);
                MapWorldToTile(x, z, out byte tx, out byte tz);
                arr[idx++] = new SionFloodlightPlacement(id, name, tx, tz, x, groundY, z, aimYaw, heightM, hingeY);
            }
            return new SionFloodlightCatalog(arr);
        }
    }

    public readonly record struct SionFloodlightSnapshotEntry(
        SionFloodlightPlacement Tower,
        bool IsCollapsed);

    /// <summary>
    /// Immutable point-in-time snapshot of floodlight tower placements and collapse states for a tile or XZ rect.
    /// Safe to read on background physics/nav worker threads with zero live state access.
    /// </summary>
    public readonly struct SionTileFloodlightSnapshot
    {
        public static readonly SionTileFloodlightSnapshot Empty = new(Array.Empty<SionFloodlightSnapshotEntry>());

        public SionTileFloodlightSnapshot(SionFloodlightSnapshotEntry[] entries)
        {
            Entries = entries ?? Array.Empty<SionFloodlightSnapshotEntry>();
        }

        public SionFloodlightSnapshotEntry[] Entries { get; }
        public bool IsEmpty => Entries is null || Entries.Length == 0;
    }

    /// <summary>
    /// Authoritative destruction &amp; hitbox state for all Sion Imperial corner floodlight towers.
    /// </summary>
    public sealed class SionFloodlightDestructionState
    {
        public const float DefaultHeadHp = 45f;
        public const float DefaultMastHp = 110f;
        public const float MinDamageThreshold = 14f;
        public const float HeadHitHeightAbovePadM = 13.0f;
        public const float DirectBlackoutCapDamage = 55f;
        public const float DirectMastKillDamage = 60f;
        public const float BasePedestalHalfExtentM = 1.12f;
        public const float BasePedestalFootingDepthM = 1.35f;
        public const float MastHalfExtentM = 0.60f;
        public const float HeadCowlHalfExtentM = 1.15f;

        private readonly SionFloodlightCatalog _catalog;
        private readonly byte[] _states;
        private readonly float[] _headHp;
        private readonly float[] _mastHp;
        private readonly float[] _collapseYaws;
        private readonly int[] _tileColVersions = new int[SionFloodlightCatalog.TileCount];
        private readonly List<OccupancyDirtyRect> _occupancyDirtyRects = new(8);

        public SionFloodlightDestructionState(SionFloodlightCatalog catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            int count = catalog.Count;
            _states = new byte[count];
            _headHp = new float[count];
            _mastHp = new float[count];
            _collapseYaws = new float[count];
            for (int i = 0; i < count; i++)
            {
                _headHp[i] = DefaultHeadHp;
                _mastHp[i] = DefaultMastHp;
            }
        }

        public SionFloodlightCatalog Catalog => _catalog;
        public int RenderVersion { get; private set; }
        public int[] TileColVersions => _tileColVersions;
        public IReadOnlyList<OccupancyDirtyRect> OccupancyDirtyRects => _occupancyDirtyRects;
        public int OccupancyDirtySeq => _occupancyDirtyRects.Count;
        public int OccupancyResetSeq { get; private set; }

        public FloodlightState GetState(ushort towerId) =>
            towerId < _states.Length ? (FloodlightState)_states[towerId] : FloodlightState.Intact;

        public float GetCollapseYaw(ushort towerId) =>
            towerId < _collapseYaws.Length ? _collapseYaws[towerId] : 0f;

        public float GetHeadHp(ushort towerId) =>
            towerId < _headHp.Length ? _headHp[towerId] : 0f;

        public float GetMastHp(ushort towerId) =>
            towerId < _mastHp.Length ? _mastHp[towerId] : 0f;

        public bool SetState(ushort towerId, FloodlightState newState, float collapseYaw = 0f)
        {
            if (towerId >= _states.Length || newState > FloodlightState.Collapsed)
            {
                return false;
            }

            var prev = (FloodlightState)_states[towerId];
            if (prev == newState)
            {
                return false;
            }
            // Monotonic degradation during a match (Intact -> LampBlackout -> Collapsed).
            if (prev == FloodlightState.Collapsed ||
                (prev == FloodlightState.LampBlackout && newState == FloodlightState.Intact))
            {
                return false;
            }

            _states[towerId] = (byte)newState;
            if (newState == FloodlightState.LampBlackout)
            {
                _headHp[towerId] = 0f;
            }
            else if (newState == FloodlightState.Collapsed)
            {
                _headHp[towerId] = 0f;
                _mastHp[towerId] = 0f;
                ref readonly var tower = ref _catalog.AsSpan()[towerId];
                _collapseYaws[towerId] = float.IsFinite(collapseYaw) ? collapseYaw : tower.AimYaw;
                _tileColVersions[tower.TileIndex]++;
                _occupancyDirtyRects.Add(new OccupancyDirtyRect(tower.X - 6f, tower.Z - 6f, tower.X + 6f, tower.Z + 6f));
            }

            RenderVersion++;
            return true;
        }

        public void RepairAll()
        {
            if (_states.Length == 0)
            {
                return;
            }

            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            bool anyChanged = false;
            bool anyCollapsedRepaired = false;
            for (int i = 0; i < towers.Length; i++)
            {
                var st = (FloodlightState)_states[i];
                if (st != FloodlightState.Intact ||
                    _headHp[i] < DefaultHeadHp ||
                    _mastHp[i] < DefaultMastHp)
                {
                    if (st == FloodlightState.Collapsed)
                    {
                        _tileColVersions[towers[i].TileIndex]++;
                        anyCollapsedRepaired = true;
                    }
                    if (st != FloodlightState.Intact)
                    {
                        anyChanged = true;
                    }
                }
                _states[i] = (byte)FloodlightState.Intact;
                _headHp[i] = DefaultHeadHp;
                _mastHp[i] = DefaultMastHp;
                _collapseYaws[i] = 0f;
            }

            if (anyChanged)
            {
                RenderVersion++;
            }
            if (anyCollapsedRepaired || _occupancyDirtyRects.Count > 0)
            {
                OccupancyResetSeq++;
                _occupancyDirtyRects.Clear();
            }
        }

        public void ApplyScarEntries(IEnumerable<FloodlightScarEntry> entries)
        {
            foreach (var e in entries)
            {
                if (e.TowerId < _states.Length && e.State <= (byte)FloodlightState.Collapsed)
                {
                    SetState(e.TowerId, (FloodlightState)e.State, e.CollapseYaw);
                }
            }
        }

        /// <summary>
        /// Resolves a direct hit or ordnance splash against Imperial floodlight towers.
        /// Returns the number of towers whose state transitioned.
        /// </summary>
        public int ApplyImpact(
            Vector3 hitPos,
            float radius,
            float rawDamage,
            List<FloodlightStateEvent>? outEvents = null,
            ushort? directTowerId = null)
        {
            if (_states.Length == 0 || rawDamage < MinDamageThreshold)
            {
                return 0;
            }

            float effRadius = MathF.Max(1.6f, radius) + 1.35f;
            float effRadiusSq = effRadius * effRadius;
            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            int transitions = 0;

            for (int i = 0; i < towers.Length; i++)
            {
                ref readonly var t = ref towers[i];
                var curState = (FloodlightState)_states[i];
                if (curState == FloodlightState.Collapsed)
                {
                    continue;
                }

                bool isDirect = directTowerId.HasValue && directTowerId.Value == t.TowerId;
                float dmg;
                if (isDirect)
                {
                    dmg = rawDamage;
                }
                else
                {
                    // Closest point on vertical tower mast axis [GroundY, GroundY + HeightM]
                    float clampedY = Math.Clamp(hitPos.Y, t.GroundY, t.GroundY + t.HeightM);
                    float dx = hitPos.X - t.X;
                    float dy = hitPos.Y - clampedY;
                    float dz = hitPos.Z - t.Z;
                    float distSq = dx * dx + dy * dy + dz * dz;
                    if (distSq > effRadiusSq)
                    {
                        continue;
                    }
                    float dist = MathF.Sqrt(distSq);
                    float atten = 1f - 0.55f * Math.Clamp(dist / effRadius, 0f, 1f);
                    dmg = rawDamage * atten;
                }

                if (dmg < MinDamageThreshold)
                {
                    continue;
                }

                bool isHighHit = hitPos.Y >= t.GroundY + HeadHitHeightAbovePadM;
                _headHp[i] = MathF.Max(0f, _headHp[i] - dmg);

                if (isDirect && !isHighHit && dmg >= DirectMastKillDamage)
                {
                    _mastHp[i] = 0f;
                }
                else
                {
                    float mastDmg = isHighHit ? dmg * 0.50f : dmg;
                    _mastHp[i] = MathF.Max(0f, _mastHp[i] - mastDmg);
                }

                FloodlightState nextState = curState;
                if (_mastHp[i] <= 0f)
                {
                    nextState = FloodlightState.Collapsed;
                }
                else if (curState == FloodlightState.Intact &&
                         ((isHighHit && dmg < DirectBlackoutCapDamage) || _headHp[i] <= 0f))
                {
                    nextState = FloodlightState.LampBlackout;
                }

                if (nextState != curState)
                {
                    float collapseYaw = nextState == FloodlightState.Collapsed
                        ? ComputeCollapseYawAwayFrom(in t, hitPos.X, hitPos.Z)
                        : _collapseYaws[i];
                    if (SetState(t.TowerId, nextState, collapseYaw))
                    {
                        transitions++;
                        outEvents?.Add(new FloodlightStateEvent
                        {
                            TowerId = t.TowerId,
                            State = (byte)nextState,
                            CollapseYaw = collapseYaw,
                            HitX = hitPos.X,
                            HitY = hitPos.Y,
                            HitZ = hitPos.Z
                        });
                    }
                }
            }

            return transitions;
        }

        public static float ComputeCollapseYawAwayFrom(in SionFloodlightPlacement tower, float hitX, float hitZ)
        {
            float dx = tower.X - hitX;
            float dz = tower.Z - hitZ;
            if (dx * dx + dz * dz < 1e-4f)
            {
                return tower.AimYaw;
            }
            return MathF.Atan2(dx, dz);
        }

        public SionTileFloodlightSnapshot CaptureTileFloodlightSnapshot(int tx, int tz)
        {
            ReadOnlySpan<int> indices = _catalog.GetTileTowerIndices(tx, tz);
            if (indices.IsEmpty)
            {
                return SionTileFloodlightSnapshot.Empty;
            }
            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            var entries = new SionFloodlightSnapshotEntry[indices.Length];
            for (int i = 0; i < indices.Length; i++)
            {
                ref readonly var t = ref towers[indices[i]];
                entries[i] = new SionFloodlightSnapshotEntry(t, GetState(t.TowerId) == FloodlightState.Collapsed);
            }
            return new SionTileFloodlightSnapshot(entries);
        }

        public SionTileFloodlightSnapshot CaptureRectFloodlightSnapshot(float minX, float minZ, float maxX, float maxZ)
        {
            if (_catalog.Count == 0)
            {
                return SionTileFloodlightSnapshot.Empty;
            }

            const float tileSize = SionFloodlightCatalog.TileSizeMeters;
            const float half = SionFloodlightCatalog.ArenaHalfExtent;
            const int grid = SionFloodlightCatalog.TileGrid;
            int minTx = Math.Clamp((int)MathF.Floor((minX - 4f + half) / tileSize), 0, grid - 1);
            int maxTx = Math.Clamp((int)MathF.Floor((maxX + 4f + half) / tileSize), 0, grid - 1);
            int minTz = Math.Clamp((int)MathF.Floor((minZ - 4f + half) / tileSize), 0, grid - 1);
            int maxTz = Math.Clamp((int)MathF.Floor((maxZ + 4f + half) / tileSize), 0, grid - 1);

            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            List<SionFloodlightSnapshotEntry>? list = null;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTileTowerIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        ref readonly var t = ref towers[indices[i]];
                        list ??= new List<SionFloodlightSnapshotEntry>(4);
                        list.Add(new SionFloodlightSnapshotEntry(t, GetState(t.TowerId) == FloodlightState.Collapsed));
                    }
                }
            }
            return list is null || list.Count == 0
                ? SionTileFloodlightSnapshot.Empty
                : new SionTileFloodlightSnapshot(list.ToArray());
        }

        public static bool BuildTileCollisionMesh(
            in SionTileFloodlightSnapshot snapshot,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            var entries = snapshot.Entries;
            if (entries is null || entries.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];
                var t = entry.Tower;
                AppendBox(
                    outVerts,
                    outIndices,
                    t.X,
                    t.GroundY - BasePedestalFootingDepthM,
                    t.GroundY + t.HingeY,
                    t.Z,
                    BasePedestalHalfExtentM,
                    BasePedestalHalfExtentM);

                if (!entry.IsCollapsed)
                {
                    float headBot = t.GroundY + t.HeightM - 2.1f;
                    float headTop = t.GroundY + t.HeightM + 0.1f;
                    AppendBox(
                        outVerts,
                        outIndices,
                        t.X,
                        t.GroundY + t.HingeY,
                        headBot,
                        t.Z,
                        MastHalfExtentM,
                        MastHalfExtentM);

                    float hx = t.X + MathF.Sin(t.AimYaw) * 0.45f;
                    float hz = t.Z + MathF.Cos(t.AimYaw) * 0.45f;
                    AppendBox(
                        outVerts,
                        outIndices,
                        hx,
                        headBot,
                        headTop,
                        hz,
                        HeadCowlHalfExtentM,
                        HeadCowlHalfExtentM);
                }
            }

            return outIndices.Count >= 3;
        }

        /// <summary>
        /// Builds the combined static Box3D collision mesh for all floodlight towers in tile (tx, tz).
        /// BasePedestal stays solid permanently; tall UpperTrussHead + cowl colliders are removed when Collapsed.
        /// </summary>
        public bool BuildTileCollisionMesh(int tx, int tz, List<Vector3> outVerts, List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            ReadOnlySpan<int> indices = _catalog.GetTileTowerIndices(tx, tz);
            if (indices.IsEmpty)
            {
                return false;
            }

            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            for (int i = 0; i < indices.Length; i++)
            {
                ref readonly var t = ref towers[indices[i]];
                // Permanent reinforced concrete BasePedestal (y = GroundY - 1.35 .. GroundY + HingeY)
                AppendBox(
                    outVerts,
                    outIndices,
                    t.X,
                    t.GroundY - BasePedestalFootingDepthM,
                    t.GroundY + t.HingeY,
                    t.Z,
                    BasePedestalHalfExtentM,
                    BasePedestalHalfExtentM);

                // Tall truss mast + hooded lamp head colliders only while upright (Intact or LampBlackout)
                if (GetState(t.TowerId) != FloodlightState.Collapsed)
                {
                    float headBot = t.GroundY + t.HeightM - 2.1f;
                    float headTop = t.GroundY + t.HeightM + 0.1f;
                    AppendBox(
                        outVerts,
                        outIndices,
                        t.X,
                        t.GroundY + t.HingeY,
                        headBot,
                        t.Z,
                        MastHalfExtentM,
                        MastHalfExtentM);

                    float hx = t.X + MathF.Sin(t.AimYaw) * 0.45f;
                    float hz = t.Z + MathF.Cos(t.AimYaw) * 0.45f;
                    AppendBox(
                        outVerts,
                        outIndices,
                        hx,
                        headBot,
                        headTop,
                        hz,
                        HeadCowlHalfExtentM,
                        HeadCowlHalfExtentM);
                }
            }

            return outIndices.Count >= 3;
        }

        public bool TryRaycastNonResidentFloodlights(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            Func<int, bool> isTileResident,
            out int hitTileIdx,
            out Vector3 hitPoint,
            out Vector3 hitNormal,
            out float hitDist)
        {
            hitTileIdx = -1;
            hitPoint = default;
            hitNormal = default;
            hitDist = maxDistance;

            if (_catalog.Count == 0 || maxDistance <= 0f)
            {
                return false;
            }

            float bestDist = maxDistance;
            bool anyHit = false;
            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            for (int i = 0; i < towers.Length; i++)
            {
                ref readonly var t = ref towers[i];
                int tileIdx = t.TileIndex;
                if (isTileResident(tileIdx))
                {
                    continue;
                }

                // Permanent BasePedestal
                var pedMin = new Vector3(t.X - BasePedestalHalfExtentM, t.GroundY - BasePedestalFootingDepthM, t.Z - BasePedestalHalfExtentM);
                var pedMax = new Vector3(t.X + BasePedestalHalfExtentM, t.GroundY + t.HingeY, t.Z + BasePedestalHalfExtentM);
                if (SionCityDestructionState.TryRaycastAabb(ox, oy, oz, dx, dy, dz, bestDist, pedMin, pedMax, out float tPed, out Vector3 nPed) &&
                    tPed < bestDist)
                {
                    bestDist = tPed;
                    hitTileIdx = tileIdx;
                    hitNormal = nPed;
                    hitDist = tPed;
                    hitPoint = new Vector3(ox + dx * tPed, oy + dy * tPed, oz + dz * tPed);
                    anyHit = true;
                }

                if (GetState(t.TowerId) != FloodlightState.Collapsed)
                {
                    float headBot = t.GroundY + t.HeightM - 2.1f;
                    float headTop = t.GroundY + t.HeightM + 0.1f;
                    var mastMin = new Vector3(t.X - MastHalfExtentM, t.GroundY + t.HingeY, t.Z - MastHalfExtentM);
                    var mastMax = new Vector3(t.X + MastHalfExtentM, headBot, t.Z + MastHalfExtentM);
                    if (SionCityDestructionState.TryRaycastAabb(ox, oy, oz, dx, dy, dz, bestDist, mastMin, mastMax, out float tMast, out Vector3 nMast) &&
                        tMast < bestDist)
                    {
                        bestDist = tMast;
                        hitTileIdx = tileIdx;
                        hitNormal = nMast;
                        hitDist = tMast;
                        hitPoint = new Vector3(ox + dx * tMast, oy + dy * tMast, oz + dz * tMast);
                        anyHit = true;
                    }

                    float hx = t.X + MathF.Sin(t.AimYaw) * 0.45f;
                    float hz = t.Z + MathF.Cos(t.AimYaw) * 0.45f;
                    var cowlMin = new Vector3(hx - HeadCowlHalfExtentM, headBot, hz - HeadCowlHalfExtentM);
                    var cowlMax = new Vector3(hx + HeadCowlHalfExtentM, headTop, hz + HeadCowlHalfExtentM);
                    if (SionCityDestructionState.TryRaycastAabb(ox, oy, oz, dx, dy, dz, bestDist, cowlMin, cowlMax, out float tCowl, out Vector3 nCowl) &&
                        tCowl < bestDist)
                    {
                        bestDist = tCowl;
                        hitTileIdx = tileIdx;
                        hitNormal = nCowl;
                        hitDist = tCowl;
                        hitPoint = new Vector3(ox + dx * tCowl, oy + dy * tCowl, oz + dz * tCowl);
                        anyHit = true;
                    }
                }
            }

            return anyHit;
        }

        /// <summary>Finds the nearest tower in tile (tx, tz) to a Box3D impact point.</summary>
        public bool TryFindTowerAtHit(int tx, int tz, Vector3 hitPoint, out ushort towerId)
        {
            ReadOnlySpan<int> indices = _catalog.GetTileTowerIndices(tx, tz);
            ReadOnlySpan<SionFloodlightPlacement> towers = _catalog.AsSpan();
            float bestDistSq = 16.0f * 16.0f;
            int bestId = -1;

            for (int i = 0; i < indices.Length; i++)
            {
                ref readonly var t = ref towers[indices[i]];
                float dx = hitPoint.X - t.X;
                float dz = hitPoint.Z - t.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestId = t.TowerId;
                }
            }

            if (bestId >= 0)
            {
                towerId = (ushort)bestId;
                return true;
            }
            towerId = 0;
            return false;
        }

        private static void AppendBox(
            List<Vector3> verts,
            List<int> indices,
            float cx,
            float yMin,
            float yMax,
            float cz,
            float hx,
            float hz)
        {
            int b = verts.Count;
            verts.Add(new Vector3(cx - hx, yMin, cz - hz)); // 0
            verts.Add(new Vector3(cx + hx, yMin, cz - hz)); // 1
            verts.Add(new Vector3(cx + hx, yMax, cz - hz)); // 2
            verts.Add(new Vector3(cx - hx, yMax, cz - hz)); // 3
            verts.Add(new Vector3(cx - hx, yMin, cz + hz)); // 4
            verts.Add(new Vector3(cx + hx, yMin, cz + hz)); // 5
            verts.Add(new Vector3(cx + hx, yMax, cz + hz)); // 6
            verts.Add(new Vector3(cx - hx, yMax, cz + hz)); // 7

            // 12 triangles (outward CCW)
            ReadOnlySpan<int> tris = stackalloc int[]
            {
                4, 5, 6, 4, 6, 7, // +Z
                1, 0, 3, 1, 3, 2, // -Z
                5, 1, 2, 5, 2, 6, // +X
                0, 4, 7, 0, 7, 3, // -X
                3, 7, 6, 3, 6, 2, // +Y
                0, 1, 5, 0, 5, 4, // -Y
            };
            for (int i = 0; i < tris.Length; i++)
            {
                indices.Add(b + tris[i]);
            }
        }
    }

    /// <summary>
    /// Single-authority floodlight activation &amp; atmospheric lighting math shared by
    /// <c>FloodlightRenderer</c> and <c>SionFloodlightTests</c>.
    /// </summary>
    public static class FloodlightLightingMath
    {
        public static float ComputeStormDarkness(WeatherState? weather)
        {
            if (weather is null)
            {
                return 0f;
            }
            float heavyPrecip = Math.Clamp((weather.PrecipitationIntensity - 0.35f) / 0.65f, 0f, 1f);
            return Math.Clamp(weather.LowCloudCover * heavyPrecip * 0.85f, 0f, 1f);
        }

        /// <summary>
        /// Sky brightness multiplier aligned with <c>AtmosphereSystem</c> (<c>1.0</c> clear sky -> <c>0.34</c> heavy overcast).
        /// </summary>
        public static float ComputeOvercastDim(WeatherState? weather)
        {
            if (weather is null)
            {
                return 1.0f;
            }
            float factor = Math.Clamp(weather.LowCloudCover * (0.45f + 0.55f * weather.PrecipitationIntensity), 0f, 1f);
            return 1.0f - 0.66f * factor;
        }

        public static float ComputeActivation(float nightFactor, float stormDarkness)
        {
            float driver = MathF.Max(Math.Clamp(nightFactor, 0f, 1f), Math.Clamp(stormDarkness, 0f, 1f) * 0.72f);
            float t = Math.Clamp((driver - 0.18f) / (0.48f - 0.18f), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        public static float ComputeActivation(float nightFactor, WeatherState? weather) =>
            ComputeActivation(nightFactor, ComputeStormDarkness(weather));
    }
}
