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
                bool hasGround = sionMap is not null && sionMap.Ground.PopulatedTileCount > 0;
                if ((isLandmark || string.Equals(grounding, "absolute", StringComparison.OrdinalIgnoreCase)) && yVal.HasValue)
                {
                    groundY = yVal.Value;
                }
                else if (string.Equals(grounding, "terrain", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasGround)
                    {
                        groundY = sionMap!.Ground.TrySampleGroundLowest(x, z, out float gy, out _, minNormalY: 0.25f)
                            ? gy
                            : (sionMap.Ground.TrySampleGroundHighest(x, z, out float hy, out _, minNormalY: 0.25f)
                                ? hy
                                : sionMap.SampleBaseDemBilinear(x, z));
                    }
                    else
                    {
                        groundY = sionMap is not null ? sionMap.SampleBaseDemBilinear(x, z) : (yVal ?? 0f);
                    }
                }
                else
                {
                    if (hasGround)
                    {
                        groundY = sionMap!.Ground.TrySampleGroundHighest(x, z, out float gy, out _, minNormalY: 0.25f)
                            ? gy
                            : sionMap.SampleBaseDemBilinear(x, z);
                    }
                    else if (sionMap is not null)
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
    /// Authoritative match-lifetime destruction state for Sion curated props and
    /// <c>props_sion.rdpr</c> <see cref="SionPropKind.StreetLantern"/> light poles.
    /// Zero Box3D physics bodies: all trample, raycast, and splash queries run on the 16x16 spatial grid.
    /// </summary>
    public sealed class SionCuratedPropDestructionState
    {
        public const ushort StreetLanternPropIdBase = 32_768;
        public const float StreetLanternRadiusM = 0.45f;
        public const float StreetLanternHeightM = 7.5f;
        public const float VerticalOverlapPadM = 0.5f;
        public const float HeavyTorqueMassKg = 3_200f;
        public const float HeavyTorqueSpeedCredit = 1.25f;
        public const float HeavyTorqueMinSpeedMps = 1.0f;
        public const float AbsoluteMinTrampleSpeedMps = 0.75f;
        public const float CrackMomentumFraction = 0.35f;
        public const double CrackCooldownSeconds = 0.40;

        public static readonly CuratedPropMaterialProfile StreetLanternProfile = new(
            MaxHp: 12f,
            CrushMomentum: 2_500f,
            MinSpeedMps: 1.0f,
            SpeedBiteMin: 0.015f,
            SpeedBiteMax: 0.03f);

        private readonly SionCuratedPropCatalog _catalog;
        private readonly byte[] _states;
        private readonly SionCuratedPropPlacement[] _lanterns;
        private readonly int[][] _lanternTileIndices;
        private readonly byte[] _lanternStates;
        private readonly float _maxDestructibleRadiusXZ;
        private readonly Dictionary<ushort, float> _damageFraction = new();
        private readonly Dictionary<ushort, double> _crackCooldownUntil = new();

        public SionCuratedPropDestructionState(SionCuratedPropCatalog catalog, SionPropCatalog? sionProps = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _states = new byte[catalog.Count];

            if (sionProps is { Count: > 0 })
            {
                ReadOnlySpan<SionPropPlacement> all = sionProps.AsSpan();
                var lanternList = new List<SionCuratedPropPlacement>(800);
                var buckets = new List<int>[SionCuratedPropCatalog.TileCount];
                for (int i = 0; i < buckets.Length; i++)
                {
                    buckets[i] = new List<int>(4);
                }

                float maxLanternRadius = 0f;
                for (int i = 0; i < all.Length; i++)
                {
                    ref readonly var sp = ref all[i];
                    if (sp.Kind != SionPropKind.StreetLantern)
                    {
                        continue;
                    }
                    int idx = lanternList.Count;
                    if (StreetLanternPropIdBase + idx > ushort.MaxValue)
                    {
                        break;
                    }

                    float sc = (sp.Scale > 0.01f && float.IsFinite(sp.Scale)) ? sp.Scale : 1f;
                    float r = StreetLanternRadiusM * sc;
                    float h = StreetLanternHeightM * sc;
                    float boundR = r * MathF.Sqrt(2f);
                    if (boundR > maxLanternRadius)
                    {
                        maxLanternRadius = boundR;
                    }
                    SionCuratedPropCatalog.MapWorldToTile(sp.X, sp.Z, out byte tx, out byte tz);

                    var placement = new SionCuratedPropPlacement(
                        PropId: (ushort)(StreetLanternPropIdBase + idx),
                        Tx: tx,
                        Tz: tz,
                        X: sp.X,
                        GroundY: sp.Y,
                        Z: sp.Z,
                        YawRad: sp.YawRad,
                        CosYaw: MathF.Cos(sp.YawRad),
                        SinYaw: MathF.Sin(sp.YawRad),
                        HalfExtentX: r,
                        HeightY: h,
                        HalfExtentZ: r,
                        BoundingRadiusXZ: boundR,
                        Material: CuratedPropMaterial.LightStreet,
                        Flags: CuratedPropFlags.None,
                        Kit: "props_sion",
                        Asset: "street_lantern",
                        Scale: sc);
                    lanternList.Add(placement);
                    buckets[placement.TileIndex].Add(idx);
                }

                _lanterns = lanternList.ToArray();
                _lanternStates = new byte[_lanterns.Length];
                _lanternTileIndices = new int[SionCuratedPropCatalog.TileCount][];
                for (int i = 0; i < buckets.Length; i++)
                {
                    _lanternTileIndices[i] = buckets[i].Count == 0 ? Array.Empty<int>() : buckets[i].ToArray();
                }
                _maxDestructibleRadiusXZ = MathF.Max(catalog.MaxDestructibleRadiusXZ, maxLanternRadius);
            }
            else
            {
                _lanterns = Array.Empty<SionCuratedPropPlacement>();
                _lanternStates = Array.Empty<byte>();
                _lanternTileIndices = Array.Empty<int[]>();
                _maxDestructibleRadiusXZ = catalog.MaxDestructibleRadiusXZ;
            }
        }

        public SionCuratedPropCatalog Catalog => _catalog;
        public int StreetLanternCount => _lanterns.Length;
        public bool HasAnyProps => _catalog.Count > 0 || _lanterns.Length > 0;
        public ReadOnlySpan<SionCuratedPropPlacement> LanternsAsSpan() => _lanterns;
        public int RenderVersion { get; private set; }
        public int DestroyedCount { get; private set; }
        public int DestroyedStreetLanternCount { get; private set; }

        public static bool IsStreetLanternPropId(ushort propId) => propId >= StreetLanternPropIdBase;
        public static int GetStreetLanternIndex(ushort propId) => propId - StreetLanternPropIdBase;

        public bool TryGetPropTileAndPosition(ushort propId, out byte tx, out byte tz, out float x, out float groundY, out float z)
        {
            if (propId < _catalog.Count)
            {
                ref readonly var p = ref _catalog.AsSpan()[propId];
                tx = p.Tx;
                tz = p.Tz;
                x = p.X;
                groundY = p.GroundY;
                z = p.Z;
                return true;
            }
            if (IsStreetLanternPropId(propId))
            {
                int idx = GetStreetLanternIndex(propId);
                if ((uint)idx < (uint)_lanterns.Length)
                {
                    ref readonly var l = ref _lanterns[idx];
                    tx = l.Tx;
                    tz = l.Tz;
                    x = l.X;
                    groundY = l.GroundY;
                    z = l.Z;
                    return true;
                }
            }
            tx = 0;
            tz = 0;
            x = 0f;
            groundY = 0f;
            z = 0f;
            return false;
        }

        public CuratedPropState GetState(ushort propId)
        {
            if (propId < _states.Length)
            {
                return (CuratedPropState)_states[propId];
            }
            if (IsStreetLanternPropId(propId))
            {
                int idx = GetStreetLanternIndex(propId);
                if ((uint)idx < (uint)_lanternStates.Length)
                {
                    return (CuratedPropState)_lanternStates[idx];
                }
            }
            return CuratedPropState.Intact;
        }

        public float GetDamageFraction(ushort propId) =>
            _damageFraction.TryGetValue(propId, out float frac) ? frac : 0f;

        public bool SetState(ushort propId, CuratedPropState newState)
        {
            if (newState > CuratedPropState.Destroyed)
            {
                return false;
            }

            if (propId < _states.Length)
            {
                ref readonly var p = ref _catalog.AsSpan()[propId];
                if (p.IsIndestructible)
                {
                    return false;
                }

                var prev = (CuratedPropState)_states[propId];
                if (prev == newState || prev == CuratedPropState.Destroyed)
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

            if (IsStreetLanternPropId(propId))
            {
                int idx = GetStreetLanternIndex(propId);
                if ((uint)idx >= (uint)_lanternStates.Length)
                {
                    return false;
                }

                var prev = (CuratedPropState)_lanternStates[idx];
                if (prev == newState || prev == CuratedPropState.Destroyed)
                {
                    return false;
                }

                _lanternStates[idx] = (byte)newState;
                _damageFraction.Remove(propId);
                _crackCooldownUntil.Remove(propId);
                DestroyedCount++;
                DestroyedStreetLanternCount++;
                RenderVersion++;
                return true;
            }

            return false;
        }

        public void RepairAll()
        {
            if (_states.Length == 0 && _lanternStates.Length == 0)
            {
                return;
            }

            bool anyChanged = DestroyedCount > 0 || DestroyedStreetLanternCount > 0;
            _damageFraction.Clear();
            _crackCooldownUntil.Clear();
            if (anyChanged)
            {
                if (_states.Length > 0)
                {
                    Array.Clear(_states);
                }
                if (_lanternStates.Length > 0)
                {
                    Array.Clear(_lanternStates);
                }
                DestroyedCount = 0;
                DestroyedStreetLanternCount = 0;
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

        private ReadOnlySpan<int> GetLanternTileIndices(int tx, int tz)
        {
            if (_lanternTileIndices.Length == 0 ||
                (uint)tx >= SionCuratedPropCatalog.TileGrid ||
                (uint)tz >= SionCuratedPropCatalog.TileGrid)
            {
                return ReadOnlySpan<int>.Empty;
            }
            return _lanternTileIndices[tz * SionCuratedPropCatalog.TileGrid + tx];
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
            if (!HasAnyProps ||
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

            float searchRadius = walkerRadius + _maxDestructibleRadiusXZ + sweepHalfLen + 0.5f;
            GetTileRange(midX, midZ, searchRadius, out int minTx, out int maxTx, out int minTz, out int maxTz);

            float rawMomentum = massKg * horizSpeed;
            float staticTorqueCredit = (massKg >= HeavyTorqueMassKg && horizSpeed >= HeavyTorqueMinSpeedMps)
                ? massKg * HeavyTorqueSpeedCredit
                : 0f;
            float effectiveMomentum = rawMomentum + staticTorqueCredit;
            float velDirX = velX / horizSpeed;
            float velDirZ = velZ / horizSpeed;

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            ReadOnlySpan<SionCuratedPropPlacement> lanterns = _lanterns;
            int destroyed = 0;
            int cracked = 0;
            float speedRetention = 1f;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    if (_catalog.Count > 0)
                    {
                        ApplyWalkerTrampleTile(
                            props, _states, _catalog.GetTilePropIndices(tx, tz), isLantern: false,
                            worldX, walkerMinY, walkerMaxY, worldZ, walkerRadius, massKg,
                            horizSpeed, velDirX, velDirZ, stepDx, stepDz, sweepHalfLen, midX, midZ,
                            effectiveMomentum, simTimeSeconds, outEvents,
                            ref destroyed, ref cracked, ref speedRetention);
                    }
                    if (_lanterns.Length > 0)
                    {
                        ApplyWalkerTrampleTile(
                            lanterns, _lanternStates, GetLanternTileIndices(tx, tz), isLantern: true,
                            worldX, walkerMinY, walkerMaxY, worldZ, walkerRadius, massKg,
                            horizSpeed, velDirX, velDirZ, stepDx, stepDz, sweepHalfLen, midX, midZ,
                            effectiveMomentum, simTimeSeconds, outEvents,
                            ref destroyed, ref cracked, ref speedRetention);
                    }
                }
            }

            if (destroyed > 0)
            {
                speedRetention = Math.Clamp(speedRetention, 0.55f, 0.98f);
            }
            return new CuratedPropTrampleResult(destroyed, cracked, speedRetention);
        }

        private void ApplyWalkerTrampleTile(
            ReadOnlySpan<SionCuratedPropPlacement> props,
            byte[] states,
            ReadOnlySpan<int> indices,
            bool isLantern,
            float worldX,
            float walkerMinY,
            float walkerMaxY,
            float worldZ,
            float walkerRadius,
            float massKg,
            float horizSpeed,
            float velDirX,
            float velDirZ,
            float stepDx,
            float stepDz,
            float sweepHalfLen,
            float midX,
            float midZ,
            float effectiveMomentum,
            double simTimeSeconds,
            List<CuratedPropStateEvent>? outEvents,
            ref int destroyed,
            ref int cracked,
            ref float speedRetention)
        {
            for (int i = 0; i < indices.Length; i++)
            {
                int id = indices[i];
                ref readonly var p = ref props[id];
                if (p.IsIndestructible || states[id] == (byte)CuratedPropState.Destroyed)
                {
                    continue;
                }

                // Strict vertical Y-band overlap (street walkers NEVER crush rooftop HVAC through ceilings!)
                if (walkerMaxY < p.GroundY - VerticalOverlapPadM ||
                    walkerMinY > p.GroundY + p.HeightY + VerticalOverlapPadM)
                {
                    continue;
                }

                var profile = isLantern ? StreetLanternProfile : SionCuratedPropClassifier.GetProfile(p.Material);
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

                // Overhead rail catenary portal gantries span open tracks between two outer leg posts.
                // Skip trample when passing cleanly through the open center span so vehicles driving
                // under the gantry do not shatter it into airborne overhead wires.
                if (IsOpenSpanCatenaryGantryPassThrough(worldX, worldZ, stepDx, stepDz, walkerRadius, in p))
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

                float impactX = p.X;
                float impactZ = p.Z;
                if (isLantern || (!p.IsExplosive && p.Material == CuratedPropMaterial.LightStreet))
                {
                    ComputeTrampleImpactOrigin(in p, worldX, worldZ, velDirX, velDirZ, out impactX, out impactZ);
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
                            ImpactX = impactX,
                            ImpactY = impactY,
                            ImpactZ = impactZ,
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
                        ImpactX = impactX,
                        ImpactY = impactY,
                        ImpactZ = impactZ,
                        Material = (byte)p.Material,
                        IsCrackOnly = true,
                        IsTrample = true,
                        IsExplosive = false
                    });
                }
            }
        }

        private static void ComputeTrampleImpactOrigin(
            in SionCuratedPropPlacement p,
            float walkerX,
            float walkerZ,
            float velDirX,
            float velDirZ,
            out float impactX,
            out float impactZ)
        {
            float radX = p.X - walkerX;
            float radZ = p.Z - walkerZ;
            float radLen = MathF.Sqrt(radX * radX + radZ * radZ);
            if (radLen > 1e-4f)
            {
                radX /= radLen;
                radZ /= radLen;
            }
            else
            {
                radX = velDirX;
                radZ = velDirZ;
            }

            float fallX = velDirX * 0.70f + radX * 0.30f;
            float fallZ = velDirZ * 0.70f + radZ * 0.30f;
            float fallLen = MathF.Sqrt(fallX * fallX + fallZ * fallZ);
            if (fallLen > 1e-4f)
            {
                fallX /= fallLen;
                fallZ /= fallLen;
            }
            else
            {
                fallX = velDirX;
                fallZ = velDirZ;
            }

            impactX = p.X - fallX * 2.0f;
            impactZ = p.Z - fallZ * 2.0f;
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

            if (!HasAnyProps || maxDistance <= 0f || !float.IsFinite(maxDistance))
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
            ReadOnlySpan<SionCuratedPropPlacement> lanterns = _lanterns;
            bool anyHit = false;
            float bestDist = maxDistance;
            float curT = tMin;

            for (int iter = 0; iter < 64; iter++)
            {
                if (anyHit && curT > bestDist)
                {
                    break;
                }

                if (_catalog.Count > 0)
                {
                    RaycastPropSpan(
                        props, _states, _catalog.GetTilePropIndices(tx, tz),
                        ox, oy, oz, dx, dy, dz,
                        ref bestDist, ref hitTileIndex, ref hitPropId, ref hitPoint, ref hitNormal, ref hitDistance, ref anyHit);
                }
                if (_lanterns.Length > 0)
                {
                    RaycastPropSpan(
                        lanterns, _lanternStates, GetLanternTileIndices(tx, tz),
                        ox, oy, oz, dx, dy, dz,
                        ref bestDist, ref hitTileIndex, ref hitPropId, ref hitPoint, ref hitNormal, ref hitDistance, ref anyHit);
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

        private static void RaycastPropSpan(
            ReadOnlySpan<SionCuratedPropPlacement> props,
            byte[] states,
            ReadOnlySpan<int> indices,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            ref float bestDist,
            ref int hitTileIndex,
            ref ushort hitPropId,
            ref Vector3 hitPoint,
            ref Vector3 hitNormal,
            ref float hitDistance,
            ref bool anyHit)
        {
            for (int i = 0; i < indices.Length; i++)
            {
                int id = indices[i];
                ref readonly var p = ref props[id];
                if (p.IsIndestructible || states[id] == (byte)CuratedPropState.Destroyed)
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
        }

        public int ApplyDirectImpact(
            int tx,
            int tz,
            Vector3 hitPoint,
            float damage,
            List<CuratedPropStateEvent>? outEvents = null)
        {
            if (!HasAnyProps || damage <= 0f || !float.IsFinite(damage))
            {
                return 0;
            }

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            ReadOnlySpan<SionCuratedPropPlacement> lanterns = _lanterns;
            int bestPropId = -1;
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
                    if (_catalog.Count > 0)
                    {
                        ConsiderDirectImpactSpan(props, _states, _catalog.GetTilePropIndices(x, z), hitPoint, ref bestPropId, ref bestDistSq);
                    }
                    if (_lanterns.Length > 0)
                    {
                        ConsiderDirectImpactSpan(lanterns, _lanternStates, GetLanternTileIndices(x, z), hitPoint, ref bestPropId, ref bestDistSq);
                    }
                }
            }

            if (bestPropId < 0)
            {
                return 0;
            }

            return ApplyDamageToProp((ushort)bestPropId, damage, hitPoint, isTrample: false, outEvents);
        }

        private static void ConsiderDirectImpactSpan(
            ReadOnlySpan<SionCuratedPropPlacement> props,
            byte[] states,
            ReadOnlySpan<int> indices,
            Vector3 hitPoint,
            ref int bestPropId,
            ref float bestDistSq)
        {
            for (int i = 0; i < indices.Length; i++)
            {
                int id = indices[i];
                ref readonly var p = ref props[id];
                if (p.IsIndestructible || states[id] == (byte)CuratedPropState.Destroyed)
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
                    bestPropId = p.PropId;
                }
            }
        }

        public int ApplyBlast(
            Vector3 center,
            float splashRadius,
            float blastDamage,
            List<CuratedPropStateEvent>? outEvents = null)
        {
            if (!HasAnyProps || blastDamage <= 0f || splashRadius <= 0.1f)
            {
                return 0;
            }

            float effRadius = MathF.Max(1.8f, splashRadius);
            float searchRadius = effRadius + _maxDestructibleRadiusXZ + 0.5f;
            GetTileRange(center.X, center.Z, searchRadius, out int minTx, out int maxTx, out int minTz, out int maxTz);

            ReadOnlySpan<SionCuratedPropPlacement> props = _catalog.AsSpan();
            ReadOnlySpan<SionCuratedPropPlacement> lanterns = _lanterns;
            int affected = 0;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    if (_catalog.Count > 0)
                    {
                        affected += ApplyBlastSpan(props, _states, _catalog.GetTilePropIndices(tx, tz), center, effRadius, blastDamage, outEvents);
                    }
                    if (_lanterns.Length > 0)
                    {
                        affected += ApplyBlastSpan(lanterns, _lanternStates, GetLanternTileIndices(tx, tz), center, effRadius, blastDamage, outEvents);
                    }
                }
            }

            return affected;
        }

        private int ApplyBlastSpan(
            ReadOnlySpan<SionCuratedPropPlacement> props,
            byte[] states,
            ReadOnlySpan<int> indices,
            Vector3 center,
            float effRadius,
            float blastDamage,
            List<CuratedPropStateEvent>? outEvents)
        {
            int affected = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                int id = indices[i];
                ref readonly var p = ref props[id];
                if (p.IsIndestructible || states[id] == (byte)CuratedPropState.Destroyed)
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
            return affected;
        }

        private int ApplyDamageToProp(
            ushort propId,
            float damage,
            Vector3 impactPoint,
            bool isTrample,
            List<CuratedPropStateEvent>? outEvents)
        {
            SionCuratedPropPlacement p;
            CuratedPropMaterialProfile profile;
            if (propId < _catalog.Count)
            {
                p = _catalog.AsSpan()[propId];
                if (p.IsIndestructible || _states[propId] == (byte)CuratedPropState.Destroyed)
                {
                    return 0;
                }
                profile = SionCuratedPropClassifier.GetProfile(p.Material);
            }
            else if (IsStreetLanternPropId(propId))
            {
                int idx = GetStreetLanternIndex(propId);
                if ((uint)idx >= (uint)_lanterns.Length || _lanternStates[idx] == (byte)CuratedPropState.Destroyed)
                {
                    return 0;
                }
                p = _lanterns[idx];
                profile = StreetLanternProfile;
            }
            else
            {
                return 0;
            }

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

        private static bool IsOpenSpanCatenaryGantryPassThrough(
            float startX, float startZ,
            float stepDx, float stepDz,
            float walkerRadius,
            in SionCuratedPropPlacement p)
        {
            if (string.IsNullOrEmpty(p.Asset) ||
                !p.Asset.Contains("catenary_portal_gantry", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            const float legPostWidthM = 1.25f;
            bool spanAlongX = p.HalfExtentX >= p.HalfExtentZ;
            float majorHalf = spanAlongX ? p.HalfExtentX : p.HalfExtentZ;
            float clearHalf = majorHalf - legPostWidthM - walkerRadius;
            if (clearHalf <= 0.25f)
            {
                return false;
            }

            float rdx0 = startX - p.X;
            float rdz0 = startZ - p.Z;
            float rdx1 = rdx0 + stepDx;
            float rdz1 = rdz0 + stepDz;

            float sMajor = spanAlongX
                ? (rdx0 * p.CosYaw - rdz0 * p.SinYaw)
                : (rdx0 * p.SinYaw + rdz0 * p.CosYaw);
            float eMajor = spanAlongX
                ? (rdx1 * p.CosYaw - rdz1 * p.SinYaw)
                : (rdx1 * p.SinYaw + rdz1 * p.CosYaw);

            return MathF.Abs(sMajor) < clearHalf && MathF.Abs(eMajor) < clearHalf;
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
