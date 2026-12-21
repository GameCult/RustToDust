using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
    public enum CuratedPropMaterial : byte
    {
        Indestructible = 0,
        LightStreet = 1,
        TimberMarket = 2,
        Vehicle = 3,
        HeavyStone = 4,
        Industrial = 5
    }

    [Flags]
    public enum CuratedPropFlags : byte
    {
        None = 0,
        Explosive = 1 << 0
    }

    /// <summary>
    /// Single-stage destructible curated prop state (cut-64 Option B: instant shatter, no crushed visual stage).
    /// </summary>
    public enum CuratedPropState : byte
    {
        Intact = 0,
        Destroyed = 1
    }

    public readonly record struct CuratedPropMaterialProfile(
        float MaxHp,
        float CrushMomentum,
        float MinSpeedMps,
        float SpeedBiteMin,
        float SpeedBiteMax);

    public readonly record struct CuratedPropLocalBounds(
        float MinY,
        float MaxY,
        float Hx,
        float Hz);

    public readonly record struct SionCuratedPropPlacement(
        ushort PropId,
        byte Tx,
        byte Tz,
        float X,
        float GroundY,
        float Z,
        float YawRad,
        float CosYaw,
        float SinYaw,
        float HalfExtentX,
        float HeightY,
        float HalfExtentZ,
        float BoundingRadiusXZ,
        CuratedPropMaterial Material,
        CuratedPropFlags Flags,
        string Kit,
        string Asset,
        string GlbRelativePath = "",
        float? RawY = null,
        float YOffset = 0f,
        float Scale = 1f,
        bool AlignToSlope = false,
        float CullDistM = 260f,
        bool Shadow = true,
        string Grounding = "street",
        bool IsLandmark = false)
    {
        public int TileIndex => Tz * SionCuratedPropCatalog.TileGrid + Tx;
        public bool IsIndestructible => Material == CuratedPropMaterial.Indestructible;
        public bool IsExplosive => (Flags & CuratedPropFlags.Explosive) != 0;
    }

    public readonly record struct CuratedPropTrampleResult(
        int DestroyedCount,
        int CrackedCount,
        float SpeedRetention);

    public static class SionCuratedPropClassifier
    {
        private static readonly CuratedPropMaterialProfile IndestructibleProfile = new(
            float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, 0f, 0f);
        private static readonly CuratedPropMaterialProfile LightStreetProfile = new(
            MaxHp: 18f, CrushMomentum: 4_000f, MinSpeedMps: 1.5f, SpeedBiteMin: 0.02f, SpeedBiteMax: 0.04f);
        private static readonly CuratedPropMaterialProfile TimberMarketProfile = new(
            MaxHp: 45f, CrushMomentum: 14_000f, MinSpeedMps: 2.5f, SpeedBiteMin: 0.06f, SpeedBiteMax: 0.12f);
        private static readonly CuratedPropMaterialProfile VehicleProfile = new(
            MaxHp: 75f, CrushMomentum: 26_000f, MinSpeedMps: 3.0f, SpeedBiteMin: 0.12f, SpeedBiteMax: 0.20f);
        private static readonly CuratedPropMaterialProfile HeavyStoneProfile = new(
            MaxHp: 140f, CrushMomentum: 55_000f, MinSpeedMps: 4.5f, SpeedBiteMin: 0.18f, SpeedBiteMax: 0.25f);
        private static readonly CuratedPropMaterialProfile IndustrialProfile = new(
            MaxHp: 110f, CrushMomentum: 42_000f, MinSpeedMps: 3.5f, SpeedBiteMin: 0.14f, SpeedBiteMax: 0.22f);

        public static CuratedPropMaterialProfile GetProfile(CuratedPropMaterial material) => material switch
        {
            CuratedPropMaterial.LightStreet => LightStreetProfile,
            CuratedPropMaterial.TimberMarket => TimberMarketProfile,
            CuratedPropMaterial.Vehicle => VehicleProfile,
            CuratedPropMaterial.HeavyStone => HeavyStoneProfile,
            CuratedPropMaterial.Industrial => IndustrialProfile,
            _ => IndestructibleProfile
        };

        public static (CuratedPropMaterial Material, CuratedPropFlags Flags) Classify(
            string kit,
            string asset,
            float hx,
            float hy,
            float hz,
            bool isLandmark)
        {
            string k = (kit ?? string.Empty).ToLowerInvariant();
            string a = (asset ?? string.Empty).ToLowerInvariant();

            if (isLandmark || k.StartsWith("landmarks/", StringComparison.Ordinal))
            {
                return (CuratedPropMaterial.Indestructible, CuratedPropFlags.None);
            }

            // 1. Vehicles (cars, vans, trucks, buses, trains, aircraft, forklifts, ambulances)
            if (k.Contains("urban_vehicles") ||
                a.Contains("hatchback") ||
                a.Contains("station_wagon") ||
                a.Contains("crossover") ||
                a.Contains("delivery_van") ||
                a.Contains("utility_van") ||
                a.Contains("box_truck") ||
                a.Contains("carpostal") ||
                a.Contains("flirt_") ||
                a.Contains("rescue_heli") ||
                a.Contains("fuel_bowser") ||
                a.Contains("glider_trailer") ||
                a.Contains("turboprop") ||
                a.Contains("ambulance") ||
                a.Contains("forklift"))
            {
                CuratedPropFlags flags = CuratedPropFlags.None;
                if (a.Contains("fuel") ||
                    a.Contains("bowser") ||
                    a.Contains("truck") ||
                    a.Contains("van") ||
                    a.Contains("heli") ||
                    a.Contains("turboprop") ||
                    a.Contains("bus") ||
                    a.Contains("ambulance"))
                {
                    flags |= CuratedPropFlags.Explosive;
                }
                return (CuratedPropMaterial.Vehicle, flags);
            }

            // 2. Industrial (rooftop equipment, cranes, fuel tanks, substations, containers, silos, gantries, EV chargers)
            if (k.Contains("rooftop_equipment") ||
                k.Contains("ronquoz_industrial") ||
                k.Contains("ronquoz_yard") ||
                a.Contains("fuel_storage_tank") ||
                a.Contains("substation") ||
                a.Contains("tower_crane") ||
                a.Contains("solar_carport") ||
                a.Contains("solar_pv") ||
                a.Contains("hvac") ||
                a.Contains("ductwork") ||
                a.Contains("penthouse") ||
                a.Contains("skylight") ||
                a.Contains("telecom_mast") ||
                a.Contains("container_") ||
                a.Contains("silo") ||
                a.Contains("gantry") ||
                a.Contains("catenary") ||
                a.Contains("pipe_rack") ||
                a.Contains("level_crossing") ||
                a.Contains("rail_buffer") ||
                a.Contains("atc_radar") ||
                a.Contains("apron_floodlight") ||
                a.Contains("ev_charger"))
            {
                CuratedPropFlags flags = CuratedPropFlags.None;
                if (a.Contains("fuel") ||
                    a.Contains("tank") ||
                    a.Contains("substation") ||
                    a.Contains("silo") ||
                    a.Contains("ev_charger"))
                {
                    flags |= CuratedPropFlags.Explosive;
                }
                return (CuratedPropMaterial.Industrial, flags);
            }

            // 3. HeavyStone (fountains, statues, obelisks, dry-stone walls, bridge parapets, abutments, stone basins/wells)
            if (a.Contains("fountain") ||
                a.Contains("fontaine") ||
                a.Contains("statue") ||
                a.Contains("obelisk") ||
                a.Contains("monument") ||
                a.Contains("dry_stone") ||
                a.Contains("parapet") ||
                a.Contains("abutment") ||
                a.Contains("bassin") ||
                a.Contains("basin") ||
                a.Contains("courtyard_well") ||
                a.Contains("ruin_archway") ||
                a.Contains("stone_guerite") ||
                a.Contains("curb_pier") ||
                a.Contains("gauge_pier") ||
                a.Contains("granite_bench") ||
                a.Contains("granite_oak") ||
                a.Contains("granite_stepped") ||
                a.Contains("stone_planter") ||
                a.Contains("clock_column") ||
                a.Contains("obs_balcony"))
            {
                return (CuratedPropMaterial.HeavyStone, CuratedPropFlags.None);
            }

            // 4. TimberMarket (carnotzets, boulangeries, bookstalls, newsstands, kiosks, pergolas, sheds, bus shelters, stalls, terraces)
            if (a.Contains("carnotzet") ||
                a.Contains("bakery") ||
                a.Contains("patisserie") ||
                a.Contains("boulangerie") ||
                a.Contains("bookstall") ||
                a.Contains("newsstand") ||
                a.Contains("kiosk") ||
                a.Contains("pergola") ||
                a.Contains("allotment_shed") ||
                a.Contains("bus_shelter") ||
                a.Contains("bus_bay_canopy") ||
                a.Contains("taxi_stand_shelter") ||
                a.Contains("bike_shelter") ||
                a.Contains("grill_shelter") ||
                a.Contains("glass_shelter") ||
                a.Contains("market_stall") ||
                a.Contains("market_canopy") ||
                a.Contains("pavilion") ||
                a.Contains("bandstand") ||
                a.Contains("mazot") ||
                a.Contains("gauge_cabin") ||
                a.Contains("picnic_arbor") ||
                a.Contains("overlook") ||
                a.Contains("sluice") ||
                a.Contains("wine_press") ||
                a.Contains("chestnut_roaster") ||
                a.Contains("barrel_crate") ||
                a.Contains("cafe_terrace") ||
                a.Contains("bistro_terrace") ||
                a.Contains("ecopoint_recycling"))
            {
                return (CuratedPropMaterial.TimberMarket, CuratedPropFlags.None);
            }

            // 5. LightStreet (default for street furniture: parasols, benches, bike racks, postboxes, lanterns, signs, trellises, bollards, loungers, totems)
            return (CuratedPropMaterial.LightStreet, CuratedPropFlags.None);
        }
    }

    public sealed class SionCuratedPropCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;

        private static readonly ConcurrentDictionary<string, SionCuratedPropCatalog> CachedByKey = new(StringComparer.OrdinalIgnoreCase);

        private readonly SionCuratedPropPlacement[] _props;
        private readonly int[][] _tilePropIndices;

        public static readonly SionCuratedPropCatalog Empty = new(Array.Empty<SionCuratedPropPlacement>());

        public SionCuratedPropCatalog(SionCuratedPropPlacement[] props)
        {
            _props = props ?? throw new ArgumentNullException(nameof(props));
            var buckets = new List<int>[TileCount];
            for (int i = 0; i < TileCount; i++)
            {
                buckets[i] = new List<int>(8);
            }

            float maxDestructibleRadius = 2.0f;
            for (int i = 0; i < _props.Length; i++)
            {
                ref readonly var p = ref _props[i];
                if (p.PropId != i)
                {
                    throw new InvalidDataException($"CuratedPropId mismatch at index {i}: got {p.PropId}.");
                }
                if (p.Tx >= TileGrid || p.Tz >= TileGrid)
                {
                    throw new InvalidDataException($"CuratedProp {p.PropId} tile ({p.Tx},{p.Tz}) out of [0..15] bounds.");
                }
                buckets[p.TileIndex].Add(i);
                if (!p.IsIndestructible && p.BoundingRadiusXZ > maxDestructibleRadius)
                {
                    maxDestructibleRadius = p.BoundingRadiusXZ;
                }
            }

            MaxDestructibleRadiusXZ = MathF.Min(maxDestructibleRadius, 48f);
            _tilePropIndices = new int[TileCount][];
            for (int i = 0; i < TileCount; i++)
            {
                _tilePropIndices[i] = buckets[i].ToArray();
            }
        }

        public int Count => _props.Length;
        public float MaxDestructibleRadiusXZ { get; }
        public IReadOnlyList<SionCuratedPropPlacement> Props => _props;
        public ReadOnlySpan<SionCuratedPropPlacement> AsSpan() => _props;

        public ReadOnlySpan<int> GetTilePropIndices(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return ReadOnlySpan<int>.Empty;
            }
            return _tilePropIndices[tz * TileGrid + tx];
        }

        public static void MapWorldToTile(float x, float z, out byte tx, out byte tz)
        {
            tx = (byte)Math.Clamp((int)MathF.Floor((x + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            tz = (byte)Math.Clamp((int)MathF.Floor((z + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
        }

        public static string? TryLocateKitsDirectory()
        {
            try
            {
                return AssetPathResolver.LocateSubdirectory(
                    Path.Combine("kits", "sion"),
                    dir => Directory.Exists(dir) &&
                           (File.Exists(Path.Combine(dir, "curated_prop_bounds.json")) ||
                            File.Exists(Path.Combine(dir, "sion_curated_placements.json"))),
                    "containing 'kits/sion/curated_prop_bounds.json'");
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
        }

        public static SionCuratedPropCatalog LoadOrCreateForSion(SionMapData sionMap, string? kitsDirOverride = null)
        {
            if (sionMap is null)
            {
                return Empty;
            }

            string? kitsDir = kitsDirOverride ?? TryLocateKitsDirectory();
            if (string.IsNullOrWhiteSpace(kitsDir) || !Directory.Exists(kitsDir))
            {
                return Empty;
            }

            string cacheKey = $"{Path.GetFullPath(kitsDir)}|{sionMap.AssetFingerprint}";
            return CachedByKey.GetOrAdd(cacheKey, _ => LoadFromDirectory(kitsDir, sionMap));
        }

        public static Dictionary<string, CuratedPropLocalBounds> LoadBoundsManifest(string kitsDir)
        {
            var map = new Dictionary<string, CuratedPropLocalBounds>(StringComparer.OrdinalIgnoreCase);
            string boundsPath = Path.Combine(kitsDir, "curated_prop_bounds.json");
            if (!File.Exists(boundsPath))
            {
                return map;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(boundsPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("bounds", out var boundsObj) || boundsObj.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            foreach (var prop in boundsObj.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var v = prop.Value;
                float minY = v.TryGetProperty("minY", out var pMinY) && pMinY.ValueKind == JsonValueKind.Number ? pMinY.GetSingle() : 0f;
                float maxY = v.TryGetProperty("maxY", out var pMaxY) && pMaxY.ValueKind == JsonValueKind.Number ? pMaxY.GetSingle() : 1.5f;
                float hx = v.TryGetProperty("hx", out var pHx) && pHx.ValueKind == JsonValueKind.Number ? pHx.GetSingle() : 0.75f;
                float hz = v.TryGetProperty("hz", out var pHz) && pHz.ValueKind == JsonValueKind.Number ? pHz.GetSingle() : 0.75f;
                map[prop.Name.Replace('\\', '/')] = new CuratedPropLocalBounds(minY, maxY, hx, hz);
            }

            return map;
        }

        public static List<(string Path, string DefaultKit, bool IsLandmark)> DiscoverPlacementManifests(string kitsDir)
        {
            var manifests = new List<(string Path, string DefaultKit, bool IsLandmark)>(48);

            string rootManifest = Path.Combine(kitsDir, "sion_curated_placements.json");
            if (File.Exists(rootManifest))
            {
                manifests.Add((rootManifest, string.Empty, false));
            }

            string propsRoot = Path.Combine(kitsDir, "props");
            if (Directory.Exists(propsRoot))
            {
                string[] dirs = Directory.GetDirectories(propsRoot);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string manifest = Path.Combine(dirs[i], "placements.json");
                    if (File.Exists(manifest))
                    {
                        manifests.Add((manifest, $"props/{Path.GetFileName(dirs[i])}", false));
                    }
                }
            }

            string landmarksRoot = Path.Combine(kitsDir, "landmarks");
            if (Directory.Exists(landmarksRoot))
            {
                string[] dirs = Directory.GetDirectories(landmarksRoot);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string manifest = Path.Combine(dirs[i], "placements.json");
                    if (File.Exists(manifest))
                    {
                        manifests.Add((manifest, $"landmarks/{Path.GetFileName(dirs[i])}", true));
                    }
                }
            }

            return manifests;
        }

        public static SionCuratedPropCatalog LoadFromDirectory(string kitsDir, SionMapData? sionMap)
        {
            var manifests = DiscoverPlacementManifests(kitsDir);
            if (manifests.Count == 0)
            {
                return Empty;
            }

            var boundsMap = LoadBoundsManifest(kitsDir);
            var list = new List<SionCuratedPropPlacement>(2300);

            for (int m = 0; m < manifests.Count; m++)
            {
                var (manifestPath, defaultKit, isLandmarkManifest) = manifests[m];
                ParseManifest(manifestPath, defaultKit, isLandmarkManifest, boundsMap, sionMap, list);
            }

            return list.Count == 0 ? Empty : new SionCuratedPropCatalog(list.ToArray());
        }

        private static void ParseManifest(
            string path,
            string defaultKit,
            bool isLandmarkManifest,
            Dictionary<string, CuratedPropLocalBounds> boundsMap,
            SionMapData? sionMap,
            List<SionCuratedPropPlacement> result)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("placements", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            string rootKit = root.TryGetProperty("kit", out var rk) && rk.ValueKind == JsonValueKind.String
                ? (rk.GetString() ?? defaultKit)
                : defaultKit;

            foreach (var el in arr.EnumerateArray())
            {
                if (result.Count >= ushort.MaxValue)
                {
                    break;
                }

                string kit = el.TryGetProperty("kit", out var kp) && kp.ValueKind == JsonValueKind.String
                    ? (kp.GetString() ?? rootKit)
                    : rootKit;
                kit = kit.Replace('\\', '/').Trim('/');

                string? glbRaw = el.TryGetProperty("glb", out var gp) && gp.ValueKind == JsonValueKind.String
                    ? gp.GetString()
                    : null;
                string asset = el.TryGetProperty("asset", out var ap) && ap.ValueKind == JsonValueKind.String
                    ? (ap.GetString() ?? string.Empty)
                    : string.Empty;

                if (string.IsNullOrWhiteSpace(asset) && !string.IsNullOrWhiteSpace(glbRaw))
                {
                    asset = Path.GetFileNameWithoutExtension(glbRaw);
                }

                string glbRelativePath;
                if (!string.IsNullOrWhiteSpace(glbRaw))
                {
                    string normGlb = glbRaw.Replace('\\', '/').TrimStart('/');
                    if (!normGlb.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                    {
                        normGlb += ".glb";
                    }
                    if (normGlb.Contains('/'))
                    {
                        glbRelativePath = normGlb;
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(kit))
                        {
                            continue;
                        }
                        glbRelativePath = $"{kit}/{normGlb}";
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(kit) || string.IsNullOrWhiteSpace(asset))
                    {
                        continue;
                    }
                    glbRelativePath = $"{kit}/{asset}.glb";
                }

                bool isLandmark = isLandmarkManifest || kit.StartsWith("landmarks/", StringComparison.OrdinalIgnoreCase);
                float x = el.GetProperty("x").GetSingle();
                float z = el.GetProperty("z").GetSingle();
                float? yVal = el.TryGetProperty("y", out var yp) && yp.ValueKind == JsonValueKind.Number
                    ? yp.GetSingle()
                    : null;
                float yOffset = el.TryGetProperty("yOffset", out var yo) && yo.ValueKind == JsonValueKind.Number
                    ? yo.GetSingle()
                    : 0f;
                float yawDeg = el.TryGetProperty("yawDeg", out var yd) && yd.ValueKind == JsonValueKind.Number
                    ? yd.GetSingle()
                    : (el.TryGetProperty("yaw_deg", out var ydSnake) && ydSnake.ValueKind == JsonValueKind.Number ? ydSnake.GetSingle() : 0f);
                float sc = el.TryGetProperty("scale", out var scp) && scp.ValueKind == JsonValueKind.Number
                    ? scp.GetSingle()
                    : 1f;
                if (sc <= 0.01f || !float.IsFinite(sc))
                {
                    sc = 1f;
                }
                string grounding = el.TryGetProperty("grounding", out var grp) && grp.ValueKind == JsonValueKind.String
                    ? (grp.GetString()?.Trim().ToLowerInvariant() ?? (isLandmark ? "absolute" : "street"))
                    : (isLandmark ? "absolute" : "street");
                bool alignToSlope = el.TryGetProperty("alignToSlope", out var al) && al.ValueKind == JsonValueKind.True;
                float defaultCull = isLandmark ? 2600f : 260f;
                float cullDistM = el.TryGetProperty("cullDistM", out var cd) && cd.ValueKind == JsonValueKind.Number
                    ? cd.GetSingle()
                    : defaultCull;
                bool shadow = !el.TryGetProperty("shadow", out var sh) || sh.ValueKind != JsonValueKind.False;

                float groundY;
                if ((isLandmark || string.Equals(grounding, "absolute", StringComparison.OrdinalIgnoreCase)) && yVal.HasValue)
                {
                    groundY = yVal.Value;
                }
                else if (string.Equals(grounding, "terrain", StringComparison.OrdinalIgnoreCase))
                {
                    groundY = sionMap is not null ? sionMap.SampleBaseDemBilinear(x, z) : (yVal ?? 0f);
                }
                else
                {
                    if (sionMap is not null)
                    {
                        float streetY = sionMap.Streets.SampleStreetMaxY(x, z);
                        groundY = float.IsFinite(streetY) ? streetY : sionMap.SampleBaseDemBilinear(x, z);
                    }
                    else
                    {
                        groundY = yVal ?? 0f;
                    }
                }

                if (!boundsMap.TryGetValue(glbRelativePath, out var localBounds))
                {
                    localBounds = new CuratedPropLocalBounds(0f, 1.8f, 0.8f, 0.8f);
                }

                float propBaseY = groundY + yOffset + localBounds.MinY * sc;
                float heightY = MathF.Max(0.25f, (localBounds.MaxY - localBounds.MinY) * sc);
                float hx = MathF.Max(0.25f, localBounds.Hx * sc);
                float hz = MathF.Max(0.25f, localBounds.Hz * sc);
                float radiusXZ = MathF.Sqrt(hx * hx + hz * hz);

                float yawRad = yawDeg * (MathF.PI / 180f);
                float cosYaw = MathF.Cos(yawRad);
                float sinYaw = MathF.Sin(yawRad);

                var (material, flags) = SionCuratedPropClassifier.Classify(kit, asset, hx, heightY, hz, isLandmark);
                MapWorldToTile(x, z, out byte tx, out byte tz);

                result.Add(new SionCuratedPropPlacement(
                    PropId: (ushort)result.Count,
                    Tx: tx,
                    Tz: tz,
                    X: x,
                    GroundY: propBaseY,
                    Z: z,
                    YawRad: yawRad,
                    CosYaw: cosYaw,
                    SinYaw: sinYaw,
                    HalfExtentX: hx,
                    HeightY: heightY,
                    HalfExtentZ: hz,
                    BoundingRadiusXZ: radiusXZ,
                    Material: material,
                    Flags: flags,
                    Kit: kit,
                    Asset: asset,
                    GlbRelativePath: glbRelativePath,
                    RawY: yVal,
                    YOffset: yOffset,
                    Scale: sc,
                    AlignToSlope: alignToSlope,
                    CullDistM: cullDistM,
                    Shadow: shadow,
                    Grounding: grounding,
                    IsLandmark: isLandmark));
            }
        }
    }

    /// <summary>
    /// Authoritative match-lifetime destruction state for Sion curated props.
    /// Zero Box3D physics bodies: all trample, raycast, and splash queries run on the 16x16 spatial grid.
    /// </summary>
    public sealed class SionCuratedPropDestructionState
    {
        public const float VerticalOverlapPadM = 0.5f;
        public const float HeavyTorqueMassKg = 3_200f;
        public const float HeavyTorqueSpeedCredit = 1.25f;
        public const float HeavyTorqueMinSpeedMps = 1.0f;
        public const float AbsoluteMinTrampleSpeedMps = 0.75f;
        public const float CrackMomentumFraction = 0.35f;
        public const double CrackCooldownSeconds = 0.40;

        private readonly SionCuratedPropCatalog _catalog;
        private readonly byte[] _states;
        private readonly Dictionary<ushort, float> _damageFraction = new();
        private readonly Dictionary<ushort, double> _crackCooldownUntil = new();

        public SionCuratedPropDestructionState(SionCuratedPropCatalog catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _states = new byte[catalog.Count];
        }

        public SionCuratedPropCatalog Catalog => _catalog;
        public int RenderVersion { get; private set; }
        public int DestroyedCount { get; private set; }

        public CuratedPropState GetState(ushort propId) =>
            propId < _states.Length ? (CuratedPropState)_states[propId] : CuratedPropState.Intact;

        public float GetDamageFraction(ushort propId) =>
            _damageFraction.TryGetValue(propId, out float frac) ? frac : 0f;

        public bool SetState(ushort propId, CuratedPropState newState)
        {
            if (propId >= _states.Length || newState > CuratedPropState.Destroyed)
            {
                return false;
            }
            ref readonly var p = ref _catalog.AsSpan()[propId];
            if (p.IsIndestructible)
            {
                return false;
            }

            var prev = (CuratedPropState)_states[propId];
            if (prev == newState)
            {
                return false;
            }
            // Monotonic within a match: Intact -> Destroyed only (use RepairAll to reset).
            if (prev == CuratedPropState.Destroyed)
            {
                return false;
            }

            _states[propId] = (byte)newState;
            _damageFraction.Remove(propId);
            _crackCooldownUntil.Remove(propId);
            DestroyedCount++;
            RenderVersion++;
            return true;
        }

        public void RepairAll()
        {
            if (_states.Length == 0)
            {
                return;
            }

            bool anyChanged = DestroyedCount > 0;
            _damageFraction.Clear();
            _crackCooldownUntil.Clear();
            if (anyChanged)
            {
                Array.Clear(_states);
                DestroyedCount = 0;
                RenderVersion++;
            }
        }

        public void ApplyScarEntries(IEnumerable<CuratedPropScarEntry> entries)
        {
            if (entries is null)
            {
                return;
            }
            foreach (var e in entries)
            {
                if (e.State == (byte)CuratedPropState.Destroyed)
                {
                    SetState(e.PropId, CuratedPropState.Destroyed);
                }
            }
        }

        public CuratedPropTrampleResult ApplyWalkerTrample(
            float worldX,
            float walkerMinY,
            float walkerMaxY,
            float worldZ,
            float walkerRadius,
            float massKg,
            float velX,
            float velZ,
            float dt = 0f,
            List<CuratedPropStateEvent>? outEvents = null,
            double simTimeSeconds = -1.0)
        {
            float horizSpeed = MathF.Sqrt(velX * velX + velZ * velZ);
            if (_catalog.Count == 0 ||
                !float.IsFinite(massKg) || massKg <= 0f ||
                !float.IsFinite(horizSpeed) || horizSpeed < AbsoluteMinTrampleSpeedMps)
            {
                return new CuratedPropTrampleResult(0, 0, 1f);
            }

            float stepDx = dt > 0f && float.IsFinite(dt) ? velX * dt : 0f;
            float stepDz = dt > 0f && float.IsFinite(dt) ? velZ * dt : 0f;
            float sweepLenSq = stepDx * stepDx + stepDz * stepDz;
            float sweepHalfLen = sweepLenSq > 1e-8f ? 0.5f * MathF.Sqrt(sweepLenSq) : 0f;
            float midX = worldX + 0.5f * stepDx;
            float midZ = worldZ + 0.5f * stepDz;

            float searchRadius = walkerRadius + _catalog.MaxDestructibleRadiusXZ + sweepHalfLen + 0.5f;
            GetTileRange(midX, midZ, searchRadius, out int minTx, out int maxTx, out int minTz, out int maxTz);

            float rawMomentum = massKg * horizSpeed;
            float staticTorqueCredit = (massKg >= HeavyTorqueMassKg && horizSpeed >= HeavyTorqueMinSpeedMps)
                ? massKg * HeavyTorqueSpeedCredit
                : 0f;
            float effectiveMomentum = rawMomentum + staticTorqueCredit;

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            int destroyed = 0;
            int cracked = 0;
            float speedRetention = 1f;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTilePropIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int id = indices[i];
                        ref readonly var p = ref props[id];
                        if (p.IsIndestructible || _states[id] == (byte)CuratedPropState.Destroyed)
                        {
                            continue;
                        }

                        // Strict vertical Y-band overlap (street walkers NEVER crush rooftop HVAC through ceilings!)
                        if (walkerMaxY < p.GroundY - VerticalOverlapPadM ||
                            walkerMinY > p.GroundY + p.HeightY + VerticalOverlapPadM)
                        {
                            continue;
                        }

                        var profile = SionCuratedPropClassifier.GetProfile(p.Material);
                        bool heavyTorqueOverride = massKg >= HeavyTorqueMassKg &&
                                                   horizSpeed >= HeavyTorqueMinSpeedMps &&
                                                   effectiveMomentum >= profile.CrushMomentum;
                        if (horizSpeed < profile.MinSpeedMps && !heavyTorqueOverride)
                        {
                            continue;
                        }

                        // Coarse XZ bounding-circle reject against sweep midpoint
                        float coarseR = walkerRadius + p.BoundingRadiusXZ + sweepHalfLen + 0.25f;
                        float mdx = p.X - midX;
                        float mdz = p.Z - midZ;
                        if (mdx * mdx + mdz * mdz > coarseR * coarseR)
                        {
                            continue;
                        }

                        // Exact local-yaw OBB sweep test
                        if (!TestCircleSweepAgainstObbXZ(worldX, worldZ, stepDx, stepDz, walkerRadius, in p))
                        {
                            continue;
                        }

                        float incomingFrac = effectiveMomentum / profile.CrushMomentum;
                        float priorFrac = _damageFraction.TryGetValue(p.PropId, out float prev) ? prev : 0f;
                        float impactY = p.GroundY + MathF.Min(p.HeightY * 0.5f, 1.25f);

                        if (incomingFrac < 1.0f &&
                            simTimeSeconds >= 0.0 &&
                            _crackCooldownUntil.TryGetValue(p.PropId, out double cdUntil) &&
                            simTimeSeconds < cdUntil)
                        {
                            continue;
                        }

                        if (incomingFrac + priorFrac >= 1.0f)
                        {
                            if (SetState(p.PropId, CuratedPropState.Destroyed))
                            {
                                destroyed++;
                                float massRatio = Math.Clamp(profile.CrushMomentum / MathF.Max(1f, effectiveMomentum), 0f, 1f);
                                float bite = profile.SpeedBiteMin + (profile.SpeedBiteMax - profile.SpeedBiteMin) * massRatio;
                                speedRetention *= (1f - bite);

                                outEvents?.Add(new CuratedPropStateEvent
                                {
                                    PropId = p.PropId,
                                    State = (byte)CuratedPropState.Destroyed,
                                    ImpactX = p.X,
                                    ImpactY = impactY,
                                    ImpactZ = p.Z,
                                    Material = (byte)p.Material,
                                    IsCrackOnly = false,
                                    IsTrample = true,
                                    IsExplosive = p.IsExplosive
                                });
                            }
                        }
                        else if (incomingFrac >= CrackMomentumFraction)
                        {
                            _damageFraction[p.PropId] = MathF.Min(0.99f, priorFrac + incomingFrac);
                            if (simTimeSeconds >= 0.0)
                            {
                                _crackCooldownUntil[p.PropId] = simTimeSeconds + CrackCooldownSeconds;
                            }
                            cracked++;
                            outEvents?.Add(new CuratedPropStateEvent
                            {
                                PropId = p.PropId,
                                State = (byte)CuratedPropState.Intact,
                                ImpactX = p.X,
                                ImpactY = impactY,
                                ImpactZ = p.Z,
                                Material = (byte)p.Material,
                                IsCrackOnly = true,
                                IsTrample = true,
                                IsExplosive = false
                            });
                        }
                    }
                }
            }

            if (destroyed > 0)
            {
                speedRetention = Math.Clamp(speedRetention, 0.55f, 0.98f);
            }
            return new CuratedPropTrampleResult(destroyed, cracked, speedRetention);
        }

        public bool TryRaycastProps(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            out int hitTileIndex,
            out ushort hitPropId,
            out Vector3 hitPoint,
            out Vector3 hitNormal,
            out float hitDistance)
        {
            hitTileIndex = -1;
            hitPropId = 0;
            hitPoint = default;
            hitNormal = default;
            hitDistance = maxDistance;

            if (_catalog.Count == 0 || maxDistance <= 0f || !float.IsFinite(maxDistance))
            {
                return false;
            }

            const float tileSize = SionCuratedPropCatalog.TileSizeMeters;
            const float half = SionCuratedPropCatalog.ArenaHalfExtent;
            const int grid = SionCuratedPropCatalog.TileGrid;

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, -half, half, ref tMin, ref tMax) ||
                !SlabClip1D(oz, dz, -half, half, ref tMin, ref tMax))
            {
                return false;
            }

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;

            int tx = Math.Clamp((int)MathF.Floor((sx + half) / tileSize), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((sz + half) / tileSize), 0, grid - 1);
            int endTx = Math.Clamp((int)MathF.Floor((ex + half) / tileSize), 0, grid - 1);
            int endTz = Math.Clamp((int)MathF.Floor((ez + half) / tileSize), 0, grid - 1);

            int stepX = dx > 1e-7f ? 1 : (dx < -1e-7f ? -1 : 0);
            int stepZ = dz > 1e-7f ? 1 : (dz < -1e-7f ? -1 : 0);

            float tDeltaX = stepX != 0 ? tileSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? tileSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBoundX = -half + (stepX > 0 ? (tx + 1) : tx) * tileSize;
            float nextBoundZ = -half + (stepZ > 0 ? (tz + 1) : tz) * tileSize;

            float tMaxX = stepX != 0 ? (nextBoundX - ox) / dx : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? (nextBoundZ - oz) / dz : float.PositiveInfinity;

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            bool anyHit = false;
            float bestDist = maxDistance;
            float curT = tMin;

            for (int iter = 0; iter < 64; iter++)
            {
                if (anyHit && curT > bestDist)
                {
                    break;
                }

                ReadOnlySpan<int> indices = _catalog.GetTilePropIndices(tx, tz);
                for (int i = 0; i < indices.Length; i++)
                {
                    int id = indices[i];
                    ref readonly var p = ref props[id];
                    if (p.IsIndestructible || _states[id] == (byte)CuratedPropState.Destroyed)
                    {
                        continue;
                    }

                    if (TryRaycastPropObb(ox, oy, oz, dx, dy, dz, bestDist, in p, out float d, out Vector3 n) &&
                        d < bestDist)
                    {
                        bestDist = d;
                        hitTileIndex = p.TileIndex;
                        hitPropId = p.PropId;
                        hitPoint = new Vector3(ox + dx * d, oy + dy * d, oz + dz * d);
                        hitNormal = n;
                        hitDistance = d;
                        anyHit = true;
                    }
                }

                if (tx == endTx && tz == endTz)
                {
                    break;
                }

                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    tx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    tz += stepZ;
                }

                if ((uint)tx >= grid || (uint)tz >= grid || curT > tMax)
                {
                    break;
                }
            }

            return anyHit;
        }

        public int ApplyDirectImpact(
            int tx,
            int tz,
            Vector3 hitPoint,
            float damage,
            List<CuratedPropStateEvent>? outEvents = null)
        {
            if (_catalog.Count == 0 || damage <= 0f || !float.IsFinite(damage))
            {
                return 0;
            }

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            int bestId = -1;
            float bestDistSq = float.MaxValue;

            // Search target tile and immediate neighbors if near tile border
            int minTx = Math.Max(0, tx - 1);
            int maxTx = Math.Min(SionCuratedPropCatalog.TileGrid - 1, tx + 1);
            int minTz = Math.Max(0, tz - 1);
            int maxTz = Math.Min(SionCuratedPropCatalog.TileGrid - 1, tz + 1);

            for (int z = minTz; z <= maxTz; z++)
            {
                for (int x = minTx; x <= maxTx; x++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTilePropIndices(x, z);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int id = indices[i];
                        ref readonly var p = ref props[id];
                        if (p.IsIndestructible || _states[id] == (byte)CuratedPropState.Destroyed)
                        {
                            continue;
                        }
                        if (hitPoint.Y < p.GroundY - 1.0f || hitPoint.Y > p.GroundY + p.HeightY + 1.0f)
                        {
                            continue;
                        }

                        float dSq = DistanceSqPointToPropObb(hitPoint, in p);
                        if (dSq <= 1.25f * 1.25f && dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestId = id;
                        }
                    }
                }
            }

            if (bestId < 0)
            {
                return 0;
            }

            return ApplyDamageToProp((ushort)bestId, damage, hitPoint, isTrample: false, outEvents);
        }

        public int ApplyBlast(
            Vector3 center,
            float splashRadius,
            float blastDamage,
            List<CuratedPropStateEvent>? outEvents = null)
        {
            if (_catalog.Count == 0 || blastDamage <= 0f || splashRadius <= 0.1f)
            {
                return 0;
            }

            float effRadius = MathF.Max(1.8f, splashRadius);
            float searchRadius = effRadius + _catalog.MaxDestructibleRadiusXZ + 0.5f;
            GetTileRange(center.X, center.Z, searchRadius, out int minTx, out int maxTx, out int minTz, out int maxTz);

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            int affected = 0;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTilePropIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int id = indices[i];
                        ref readonly var p = ref props[id];
                        if (p.IsIndestructible || _states[id] == (byte)CuratedPropState.Destroyed)
                        {
                            continue;
                        }

                        // Vertical isolation for blast as well
                        if (center.Y + effRadius < p.GroundY - 0.5f ||
                            center.Y - effRadius > p.GroundY + p.HeightY + 0.5f)
                        {
                            continue;
                        }

                        float dSq = DistanceSqPointToPropObb(center, in p);
                        if (dSq > effRadius * effRadius)
                        {
                            continue;
                        }

                        float dist = MathF.Sqrt(dSq);
                        float atten = MathF.Max(0f, 1f - dist / effRadius);
                        float dmg = blastDamage * atten;
                        if (dmg <= 0.01f)
                        {
                            continue;
                        }

                        affected += ApplyDamageToProp(p.PropId, dmg, center, isTrample: false, outEvents);
                    }
                }
            }

            return affected;
        }

        private int ApplyDamageToProp(
            ushort propId,
            float damage,
            Vector3 impactPoint,
            bool isTrample,
            List<CuratedPropStateEvent>? outEvents)
        {
            ref readonly var p = ref _catalog.AsSpan()[propId];
            if (p.IsIndestructible || _states[propId] == (byte)CuratedPropState.Destroyed)
            {
                return 0;
            }

            var profile = SionCuratedPropClassifier.GetProfile(p.Material);
            float incomingFrac = damage / profile.MaxHp;
            float priorFrac = _damageFraction.TryGetValue(propId, out float prev) ? prev : 0f;
            float totalFrac = priorFrac + incomingFrac;

            if (totalFrac >= 1.0f)
            {
                if (SetState(propId, CuratedPropState.Destroyed))
                {
                    outEvents?.Add(new CuratedPropStateEvent
                    {
                        PropId = propId,
                        State = (byte)CuratedPropState.Destroyed,
                        ImpactX = impactPoint.X,
                        ImpactY = impactPoint.Y,
                        ImpactZ = impactPoint.Z,
                        Material = (byte)p.Material,
                        IsCrackOnly = false,
                        IsTrample = isTrample,
                        IsExplosive = p.IsExplosive
                    });
                    return 1;
                }
                return 0;
            }

            _damageFraction[propId] = MathF.Min(0.99f, totalFrac);
            outEvents?.Add(new CuratedPropStateEvent
            {
                PropId = propId,
                State = (byte)CuratedPropState.Intact,
                ImpactX = impactPoint.X,
                ImpactY = impactPoint.Y,
                ImpactZ = impactPoint.Z,
                Material = (byte)p.Material,
                IsCrackOnly = true,
                IsTrample = isTrample,
                IsExplosive = false
            });
            return 1;
        }

        private static bool TestCircleSweepAgainstObbXZ(
            float startX, float startZ,
            float stepDx, float stepDz,
            float radius,
            in SionCuratedPropPlacement p)
        {
            // Transform sweep start and delta into prop-local XZ coordinates
            float rdx = startX - p.X;
            float rdz = startZ - p.Z;
            float sx = rdx * p.CosYaw - rdz * p.SinYaw;
            float sz = rdx * p.SinYaw + rdz * p.CosYaw;

            float dLx = stepDx * p.CosYaw - stepDz * p.SinYaw;
            float dLz = stepDx * p.SinYaw + stepDz * p.CosYaw;

            // Expand OBB by walker radius (Minkowski sum AABB approximation is conservative by at most ~0.41*r at corners,
            // then verify exact closest point to OBB along segment)
            float ex = p.HalfExtentX + radius;
            float ez = p.HalfExtentZ + radius;

            float t0 = 0f, t1 = 1f;
            if (!SlabClip1D(sx, dLx, -ex, ex, ref t0, ref t1) ||
                !SlabClip1D(sz, dLz, -ez, ez, ref t0, ref t1))
            {
                return false;
            }

            // Refine with exact closest-point check at midpoint of clipped interval
            float tMid = 0.5f * (t0 + t1);
            float qx = sx + dLx * tMid;
            float qz = sz + dLz * tMid;
            float cx = Math.Clamp(qx, -p.HalfExtentX, p.HalfExtentX);
            float cz = Math.Clamp(qz, -p.HalfExtentZ, p.HalfExtentZ);
            float dx = qx - cx;
            float dz = qz - cz;
            return dx * dx + dz * dz <= radius * radius;
        }

        private static float DistanceSqPointToPropObb(Vector3 pt, in SionCuratedPropPlacement p)
        {
            float rdx = pt.X - p.X;
            float rdz = pt.Z - p.Z;
            float lx = rdx * p.CosYaw - rdz * p.SinYaw;
            float lz = rdx * p.SinYaw + rdz * p.CosYaw;

            float cx = Math.Clamp(lx, -p.HalfExtentX, p.HalfExtentX);
            float cy = Math.Clamp(pt.Y, p.GroundY, p.GroundY + p.HeightY);
            float cz = Math.Clamp(lz, -p.HalfExtentZ, p.HalfExtentZ);

            float dx = lx - cx;
            float dy = pt.Y - cy;
            float dz = lz - cz;
            return dx * dx + dy * dy + dz * dz;
        }

        private static bool TryRaycastPropObb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDist,
            in SionCuratedPropPlacement p,
            out float hitDist,
            out Vector3 hitNormal)
        {
            hitDist = 0f;
            hitNormal = default;

            // Transform ray origin & direction to prop-local space
            float rdx = ox - p.X;
            float rdz = oz - p.Z;
            float lox = rdx * p.CosYaw - rdz * p.SinYaw;
            float loz = rdx * p.SinYaw + rdz * p.CosYaw;

            float ldx = dx * p.CosYaw - dz * p.SinYaw;
            float ldz = dx * p.SinYaw + dz * p.CosYaw;

            float tMin = 0f;
            float tMax = maxDist;
            int hitAxis = -1;
            float hitSign = 1f;

            // X slab
            if (!SlabClipAxis(lox, ldx, -p.HalfExtentX, p.HalfExtentX, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign))
                return false;
            // Y slab
            if (!SlabClipAxis(oy, dy, p.GroundY, p.GroundY + p.HeightY, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign))
                return false;
            // Z slab
            if (!SlabClipAxis(loz, ldz, -p.HalfExtentZ, p.HalfExtentZ, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign))
                return false;

            if (tMax < 1e-4f || tMin > maxDist)
            {
                return false;
            }

            hitDist = tMin > 1e-4f ? tMin : tMax;
            if (hitDist <= 1e-4f || hitDist > maxDist)
            {
                return false;
            }

            float nlx = hitAxis == 0 ? hitSign : 0f;
            float nly = hitAxis == 1 ? hitSign : 0f;
            float nlz = hitAxis == 2 ? hitSign : 0f;

            if (hitAxis < 0)
            {
                // Ray originated inside OBB
                hitNormal = Vector3.Normalize(new Vector3(-dx, -dy, -dz));
            }
            else
            {
                // Rotate local normal back to world space
                float nwx = nlx * p.CosYaw + nlz * p.SinYaw;
                float nwz = -nlx * p.SinYaw + nlz * p.CosYaw;
                hitNormal = new Vector3(nwx, nly, nwz);
            }
            return true;
        }

        private static bool SlabClipAxis(
            float o, float d, float lo, float hi, int axis,
            ref float tMin, ref float tMax, ref int hitAxis, ref float hitSign)
        {
            if (MathF.Abs(d) < 1e-8f)
            {
                return o >= lo && o <= hi;
            }
            float invD = 1f / d;
            float t1 = (lo - o) * invD;
            float t2 = (hi - o) * invD;
            float sign = -1f;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
                sign = 1f;
            }
            if (t1 > tMin)
            {
                tMin = t1;
                hitAxis = axis;
                hitSign = sign;
            }
            if (t2 < tMax)
            {
                tMax = t2;
            }
            return tMin <= tMax;
        }

        private static bool SlabClip1D(float o, float d, float lo, float hi, ref float tMin, ref float tMax)
        {
            if (MathF.Abs(d) < 1e-8f)
            {
                return o >= lo && o <= hi;
            }
            float invD = 1f / d;
            float t1 = (lo - o) * invD;
            float t2 = (hi - o) * invD;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
            }
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            return tMin <= tMax;
        }

        private static void GetTileRange(
            float x, float z, float radius,
            out int minTx, out int maxTx, out int minTz, out int maxTz)
        {
            const float tileSize = SionCuratedPropCatalog.TileSizeMeters;
            const float half = SionCuratedPropCatalog.ArenaHalfExtent;
            const int grid = SionCuratedPropCatalog.TileGrid;

            minTx = Math.Clamp((int)MathF.Floor((x - radius + half) / tileSize), 0, grid - 1);
            maxTx = Math.Clamp((int)MathF.Floor((x + radius + half) / tileSize), 0, grid - 1);
            minTz = Math.Clamp((int)MathF.Floor((z - radius + half) / tileSize), 0, grid - 1);
            maxTz = Math.Clamp((int)MathF.Floor((z + radius + half) / tileSize), 0, grid - 1);
        }
    }
}
