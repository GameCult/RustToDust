using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using RustToDust.Core;
using RustToDust.Core.Navigation;

namespace RustToDust.ArenaBench
{
    public sealed record MapAuditCrop(float X0, float X1, float Z0, float Z1);

    public sealed record MapAuditMobilitySummary(
        string Mobility,
        int PassableCells,
        int GiantComponentCells,
        double PassableInGiantPct,
        int OpenGroundCells,
        int OpenGroundInGiantCells,
        double OpenGroundInGiantPct,
        int SealedPocketCount,
        int SealedPocket12PlusCount,
        int OneWayTrapCellCount,
        int OneWayTrapBasinCount);

    public sealed record MapAuditRoadBuildingOverlap(
        string Id,
        int BuildingId,
        string BuildingName,
        uint Egid,
        string MicroZone,
        int AreaSqM,
        float ArenaX,
        float ArenaZ,
        double Lv95E,
        double Lv95N);

    public sealed record MapAuditSteepRoadDrop(
        string Id,
        int AreaSqM,
        float MaxSlope,
        float MaxStepDropM,
        float ArenaX,
        float ArenaZ,
        double Lv95E,
        double Lv95N);

    public sealed record MapAuditOneWayTrap(
        string Id,
        string Mobility,
        int CellCount,
        int AreaSqM,
        float ArenaX,
        float ArenaZ,
        double Lv95E,
        double Lv95N);

    public sealed record MapAuditSealedPocket(
        string Id,
        string Mobility,
        int ComponentId,
        int CellCount,
        int AreaSqM,
        float ArenaX,
        float ArenaZ,
        double Lv95E,
        double Lv95N);

    public sealed record MapAuditCounts(
        int RoadBuildingOverlapCount,
        int RoadBuildingOverlapAreaSqM,
        int SteepRoadDropCount,
        int SteepRoadDropAreaSqM,
        int OneWayTrapBasinCount,
        int SealedPocket12PlusCount);

    public sealed record MapAuditReport(
        string Map,
        int Seed,
        float HalfExtentM,
        MapAuditCrop? Crop,
        double CenterE,
        double CenterN,
        double BaseElevationM,
        IReadOnlyList<MapAuditMobilitySummary> MobilitySummary,
        IReadOnlyList<MapAuditRoadBuildingOverlap> RoadBuildingOverlaps,
        IReadOnlyList<MapAuditSteepRoadDrop> SteepRoadDrops,
        IReadOnlyList<MapAuditOneWayTrap> OneWayTraps,
        IReadOnlyList<MapAuditSealedPocket> SealedPockets12Plus,
        MapAuditCounts Counts);

    public static class MapAuditCommand
    {
        private static readonly MobilityKind[] GroundMobilities =
        {
            MobilityKind.Wheeled,
            MobilityKind.Tracked,
            MobilityKind.Walker
        };

        private static readonly int[] Dx8 = { 1, -1, 0, 0, 1, -1, 1, -1 };
        private static readonly int[] Dz8 = { 0, 0, 1, -1, 1, 1, -1, -1 };

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static int Run(string[] args)
        {
            ArenaMapKind mapKind = ArenaMapKind.Sion;
            string? outDir = null;
            MapAuditCrop? crop = null;
            int seed = 42;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "-h":
                    case "--help":
                        PrintUsage();
                        return 0;
                    case "--map":
                        if (!TryReadArg(args, ref i, out string mapVal, out string? mapErr))
                        {
                            Console.Error.WriteLine($"Error: {mapErr}");
                            return 1;
                        }
                        if (string.Equals(mapVal, "sion", StringComparison.OrdinalIgnoreCase))
                            mapKind = ArenaMapKind.Sion;
                        else if (string.Equals(mapVal, "desert", StringComparison.OrdinalIgnoreCase))
                            mapKind = ArenaMapKind.Desert;
                        else
                        {
                            Console.Error.WriteLine($"Error: Unknown --map '{mapVal}'. Expected sion|desert.");
                            return 1;
                        }
                        break;
                    case "--out":
                        if (!TryReadArg(args, ref i, out outDir, out string? outErr))
                        {
                            Console.Error.WriteLine($"Error: {outErr}");
                            return 1;
                        }
                        break;
                    case "--crop":
                        if (!TryReadArg(args, ref i, out string cropRaw, out string? cropErr))
                        {
                            Console.Error.WriteLine($"Error: {cropErr}");
                            return 1;
                        }
                        if (!TryParseCrop(cropRaw, out crop, out string? parseErr))
                        {
                            Console.Error.WriteLine($"Error: {parseErr}");
                            return 1;
                        }
                        break;
                    case "--seed":
                        if (!TryReadArg(args, ref i, out string seedRaw, out string? seedErr))
                        {
                            Console.Error.WriteLine($"Error: {seedErr}");
                            return 1;
                        }
                        if (!int.TryParse(seedRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                        {
                            Console.Error.WriteLine($"Error: Invalid --seed '{seedRaw}'.");
                            return 1;
                        }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown map-audit argument '{arg}'.");
                        PrintUsage();
                        return 1;
                }
            }

            string resolvedOut = Path.GetFullPath(string.IsNullOrWhiteSpace(outDir)
                ? Path.Combine(Environment.CurrentDirectory, $"map_audit_{mapKind.ToString().ToLowerInvariant()}")
                : outDir);

            try
            {
                var report = Execute(mapKind, resolvedOut, crop, seed, out string summary);
                Console.WriteLine(summary);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"map-audit failed: {ex.Message}");
                return 1;
            }
        }

        public static MapAuditReport Execute(
            ArenaMapKind mapKind,
            string outDir,
            MapAuditCrop? crop = null,
            int seed = 42) => Execute(mapKind, outDir, crop, seed, out _);

        public static MapAuditReport Execute(
            ArenaMapKind mapKind,
            string outDir,
            MapAuditCrop? crop,
            int seed,
            out string stdoutSummary)
        {
            Directory.CreateDirectory(outDir);

            var state = new MatchState(seed: seed, mapKind: mapKind, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var occ = state.Occupancy;
            float half = state.Terrain.MapHalfExtent;
            int occRes = occ.GridRes;

            double centerE = state.SionMap?.Metadata.CenterE ?? SionLv95Transform.DefaultCenterE;
            double centerN = state.SionMap?.Metadata.CenterN ?? SionLv95Transform.DefaultCenterN;
            double baseElev = state.SionMap?.Metadata.BaseElevationM ?? SionLv95Transform.DefaultBaseElevationM;

            float x0 = crop is not null ? Math.Clamp(crop.X0, -half, half) : -half;
            float x1 = crop is not null ? Math.Clamp(crop.X1, -half, half) : half;
            float z0 = crop is not null ? Math.Clamp(crop.Z0, -half, half) : -half;
            float z1 = crop is not null ? Math.Clamp(crop.Z1, -half, half) : half;
            if (x1 <= x0 || z1 <= z0)
            {
                throw new ArgumentException($"Invalid crop bounds after clamping to [-{half},{half}]: x=[{x0},{x1}], z=[{z0},{z1}].");
            }

            int pxMinX = Math.Clamp((int)MathF.Floor(x0 + half), 0, occRes - 1);
            int pxMaxX = Math.Clamp((int)MathF.Ceiling(x1 + half) - 1, pxMinX, occRes - 1);
            int pxMinZ = Math.Clamp((int)MathF.Floor(z0 + half), 0, occRes - 1);
            int pxMaxZ = Math.Clamp((int)MathF.Ceiling(z1 + half) - 1, pxMinZ, occRes - 1);
            int imgW = pxMaxX - pxMinX + 1;
            int imgH = pxMaxZ - pxMinZ + 1;

            bool[] pavedRoad1m = BuildPavedRoadMask1m(state, half, occRes);
            bool[] trunk1m = BuildTrunkMask1m(state, occ, half, occRes);
            bool[] cover1m = BuildCoverMask1m(state, occ, half, occRes);

            // Detect road-building overlaps & steep paved-road DEM drops on 1 m grid
            bool[] overlap1m = new bool[occRes * occRes];
            bool[] steepRoad1m = new bool[occRes * occRes];
            float[] roadSlope1m = new float[occRes * occRes];
            float[] roadDrop1m = new float[occRes * occRes];
            float wheeledMaxSlope = GroundTraversal.MaxGrade(MobilityKind.Wheeled);

            if (mapKind == ArenaMapKind.Sion && state.SionCity is { } city)
            {
                for (int gz = 0; gz < occRes; gz++)
                {
                    float wz = -half + gz + 0.5f;
                    int row = gz * occRes;
                    for (int gx = 0; gx < occRes; gx++)
                    {
                        int idx = row + gx;
                        if (!pavedRoad1m[idx]) continue;

                        float wx = -half + gx + 0.5f;
                        if (occ.IsBuildingInterior(wx, wz) || city.IsSolidBuildingAtXz(wx, wz, 0f))
                        {
                            overlap1m[idx] = true;
                            continue;
                        }

                        float hC = state.Terrain.SampleHeight(wx, wz);
                        float hW = state.Terrain.SampleHeight(wx - 1f, wz);
                        float hE = state.Terrain.SampleHeight(wx + 1f, wz);
                        float hN = state.Terrain.SampleHeight(wx, wz - 1f);
                        float hS = state.Terrain.SampleHeight(wx, wz + 1f);
                        float dhx = (hE - hW) * 0.5f;
                        float dhz = (hS - hN) * 0.5f;
                        float slope2m = MathF.Sqrt(dhx * dhx + dhz * dhz);

                        float hL4 = state.Terrain.SampleHeight(wx - 4f, wz);
                        float hR4 = state.Terrain.SampleHeight(wx + 4f, wz);
                        float hD4 = state.Terrain.SampleHeight(wx, wz - 4f);
                        float hU4 = state.Terrain.SampleHeight(wx, wz + 4f);
                        float rx8 = (hR4 - hL4) * 0.125f;
                        float rz8 = (hU4 - hD4) * 0.125f;
                        float slope8m = MathF.Sqrt(rx8 * rx8 + rz8 * rz8);

                        float maxSlope = MathF.Max(slope2m, slope8m);
                        if (maxSlope > wheeledMaxSlope)
                        {
                            steepRoad1m[idx] = true;
                            roadSlope1m[idx] = maxSlope;
                            roadDrop1m[idx] = MathF.Max(
                                MathF.Max(MathF.Abs(hW - hC), MathF.Abs(hE - hC)),
                                MathF.Max(MathF.Abs(hN - hC), MathF.Abs(hS - hC)));
                        }
                    }
                }
            }

            var roadOverlaps = ClusterRoadBuildingOverlaps(state, overlap1m, occRes, half, centerE, centerN);
            var steepDrops = ClusterSteepRoadDrops(steepRoad1m, roadSlope1m, roadDrop1m, occRes, half, centerE, centerN);

            // NavField per-class connectivity, sealed pockets, and one-way traps
            int navCount = nav.CellCount;
            bool[] isOpenNav = new bool[navCount];
            int openTotal = 0;
            float openBound = half - GroundTraversal.ObstaclePadMeters;
            for (int i = 0; i < navCount; i++)
            {
                nav.CellToWorld(i, out float wx, out float wz);
                if (MathF.Abs(wx) <= openBound && MathF.Abs(wz) <= openBound && !occ.IsBlocked(wx, wz, 0f))
                {
                    isOpenNav[i] = true;
                    openTotal++;
                }
            }

            var mobilitySummaries = new List<MapAuditMobilitySummary>(GroundMobilities.Length);
            var allSealedPockets12Plus = new List<MapAuditSealedPocket>();
            var allOneWayTraps = new List<MapAuditOneWayTrap>();
            var trapMaskByMobility = new bool[GroundMobilities.Length][];
            var pocket12PlusMaskByMobility = new bool[GroundMobilities.Length][];

            for (int mi = 0; mi < GroundMobilities.Length; mi++)
            {
                MobilityKind mob = GroundMobilities[mi];
                int passable = 0;
                int giant = 0;
                int openInGiant = 0;

                var pocketCells = new Dictionary<int, List<int>>();
                for (int i = 0; i < navCount; i++)
                {
                    if (!nav.IsCellPassable(i, mob)) continue;
                    passable++;
                    if (nav.IsInGiantComponent(i, mob))
                    {
                        giant++;
                        if (isOpenNav[i]) openInGiant++;
                    }
                    else
                    {
                        int compId = nav.GetComponentId(i, mob);
                        if (compId > 0)
                        {
                            if (!pocketCells.TryGetValue(compId, out var list))
                            {
                                list = new List<int>(8);
                                pocketCells[compId] = list;
                            }
                            list.Add(i);
                        }
                    }
                }

                var pocket12Mask = new bool[navCount];
                int pocket12Count = 0;
                foreach (var kv in pocketCells.OrderByDescending(k => k.Value.Count).ThenBy(k => k.Key))
                {
                    if (kv.Value.Count >= 12)
                    {
                        pocket12Count++;
                        double sumX = 0, sumZ = 0;
                        foreach (int c in kv.Value)
                        {
                            pocket12Mask[c] = true;
                            nav.CellToWorld(c, out float cx, out float cz);
                            sumX += cx;
                            sumZ += cz;
                        }
                        float ax = (float)(sumX / kv.Value.Count);
                        float az = (float)(sumZ / kv.Value.Count);
                        var (e, n) = SionLv95Transform.ArenaToLv95(ax, az, centerE, centerN);
                        allSealedPockets12Plus.Add(new MapAuditSealedPocket(
                            Id: $"pocket_{mob.ToString().ToLowerInvariant()}_{pocket12Count:D3}",
                            Mobility: mob.ToString(),
                            ComponentId: kv.Key,
                            CellCount: kv.Value.Count,
                            AreaSqM: kv.Value.Count * 64,
                            ArenaX: ax,
                            ArenaZ: az,
                            Lv95E: e,
                            Lv95N: n));
                    }
                }
                pocket12PlusMaskByMobility[mi] = pocket12Mask;

                bool[] trapMask = DetectOneWayTraps(state, nav, occ, mob, out int trapCellsCount);
                trapMaskByMobility[mi] = trapMask;
                var trapBasins = ClusterNavMaskBasins(nav, trapMask, mob, centerE, centerN);
                allOneWayTraps.AddRange(trapBasins);

                double passablePct = passable > 0 ? 100.0 * giant / passable : 0.0;
                double giantPct = openTotal > 0 ? 100.0 * openInGiant / openTotal : 0.0;
                mobilitySummaries.Add(new MapAuditMobilitySummary(
                    Mobility: mob.ToString(),
                    PassableCells: passable,
                    GiantComponentCells: giant,
                    PassableInGiantPct: Math.Round(passablePct, 2),
                    OpenGroundCells: openTotal,
                    OpenGroundInGiantCells: openInGiant,
                    OpenGroundInGiantPct: Math.Round(giantPct, 2),
                    SealedPocketCount: pocketCells.Count,
                    SealedPocket12PlusCount: pocket12Count,
                    OneWayTrapCellCount: trapCellsCount,
                    OneWayTrapBasinCount: trapBasins.Count));
            }

            // Render North-at-top PNGs
            RenderOccupancyPng(
                Path.Combine(outDir, "occupancy.png"),
                state, occ, pavedRoad1m, trunk1m, cover1m,
                half, occRes, pxMinX, pxMinZ, imgW, imgH);

            for (int mi = 0; mi < GroundMobilities.Length; mi++)
            {
                MobilityKind mob = GroundMobilities[mi];
                RenderComponentPng(
                    Path.Combine(outDir, $"components_{mob}.png"),
                    nav, occ, mob, trapMaskByMobility[mi], pocket12PlusMaskByMobility[mi],
                    half, pxMinX, pxMinZ, imgW, imgH);
            }

            // defects.png uses Wheeled pockets/traps + union of traps across classes
            bool[] anyTrapMask = new bool[navCount];
            bool[] anyPocket12Mask = new bool[navCount];
            for (int i = 0; i < navCount; i++)
            {
                anyTrapMask[i] = trapMaskByMobility[0][i] || trapMaskByMobility[1][i] || trapMaskByMobility[2][i];
                anyPocket12Mask[i] = pocket12PlusMaskByMobility[0][i];
            }

            RenderDefectsPng(
                Path.Combine(outDir, "defects.png"),
                nav, pavedRoad1m, overlap1m, steepRoad1m, anyTrapMask, anyPocket12Mask,
                half, occRes, pxMinX, pxMinZ, imgW, imgH);

            var counts = new MapAuditCounts(
                RoadBuildingOverlapCount: roadOverlaps.Count,
                RoadBuildingOverlapAreaSqM: roadOverlaps.Sum(r => r.AreaSqM),
                SteepRoadDropCount: steepDrops.Count,
                SteepRoadDropAreaSqM: steepDrops.Sum(r => r.AreaSqM),
                OneWayTrapBasinCount: allOneWayTraps.Count,
                SealedPocket12PlusCount: allSealedPockets12Plus.Count);

            var report = new MapAuditReport(
                Map: mapKind.ToString().ToLowerInvariant(),
                Seed: seed,
                HalfExtentM: half,
                Crop: crop,
                CenterE: centerE,
                CenterN: centerN,
                BaseElevationM: baseElev,
                MobilitySummary: mobilitySummaries,
                RoadBuildingOverlaps: roadOverlaps,
                SteepRoadDrops: steepDrops,
                OneWayTraps: allOneWayTraps,
                SealedPockets12Plus: allSealedPockets12Plus,
                Counts: counts);

            string auditJsonPath = Path.Combine(outDir, "audit.json");
            File.WriteAllText(auditJsonPath, JsonSerializer.Serialize(report, JsonOpts) + Environment.NewLine, new UTF8Encoding(false));

            var waypoints = BuildTourWaypoints(state, nav, occ, pavedRoad1m, half, occRes, centerE, centerN, roadOverlaps, steepDrops, allOneWayTraps, allSealedPockets12Plus);
            string waypointsPath = Path.Combine(outDir, "tour_waypoints.json");
            File.WriteAllText(waypointsPath, JsonSerializer.Serialize(waypoints, JsonOpts) + Environment.NewLine, new UTF8Encoding(false));

            var sb = new StringBuilder();
            sb.AppendLine($"[map-audit] map={report.Map} seed={seed} out={outDir} image={imgW}x{imgH} (North-at-top)");
            foreach (var ms in mobilitySummaries)
            {
                sb.AppendLine($"  {ms.Mobility,-8}: passableInGiant={ms.GiantComponentCells}/{ms.PassableCells} ({ms.PassableInGiantPct:F2}%), openInGiant(pad=0)={ms.OpenGroundInGiantCells}/{ms.OpenGroundCells} ({ms.OpenGroundInGiantPct:F2}%), pockets={ms.SealedPocketCount} (>=12 cells: {ms.SealedPocket12PlusCount}), oneWayTraps={ms.OneWayTrapBasinCount} basins ({ms.OneWayTrapCellCount} cells)");
            }
            sb.AppendLine($"  Defects: roadBuildingOverlaps={counts.RoadBuildingOverlapCount} ({counts.RoadBuildingOverlapAreaSqM} m^2), steepRoadDrops={counts.SteepRoadDropCount} ({counts.SteepRoadDropAreaSqM} m^2), oneWayTraps={counts.OneWayTrapBasinCount}, sealedPockets12Plus={counts.SealedPocket12PlusCount}");
            sb.AppendLine($"  Waypoints: {waypoints.Count} poses -> {waypointsPath}");
            stdoutSummary = sb.ToString().TrimEnd();

            return report;
        }

        internal static bool[] BuildPavedRoadMask1m(MatchState state, float half, int gridRes)
        {
            var mask = new bool[gridRes * gridRes];
            var streets = state.SionMap?.Streets;
            if (streets is null || streets.PopulatedTileCount == 0)
            {
                return mask;
            }

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;
                        if (surf is not (SionStreetSurfaceClass.Asphalt or SionStreetSurfaceClass.OldTownPaves or SionStreetSurfaceClass.PlazaPaves))
                        {
                            continue;
                        }

                        Vector3 a = tile.Positions[i0];
                        Vector3 b = tile.Positions[tile.CwRenderIndices[i + 1]];
                        Vector3 c = tile.Positions[tile.CwRenderIndices[i + 2]];
                        RasterizeTriangleXz(a.X, a.Z, b.X, b.Z, c.X, c.Z, half, gridRes, mask);
                    }
                }
            }
            return mask;
        }

        private static void RasterizeTriangleXz(
            float ax, float az, float bx, float bz, float cx, float cz,
            float half, int gridRes, bool[] mask)
        {
            float minX = MathF.Min(ax, MathF.Min(bx, cx));
            float maxX = MathF.Max(ax, MathF.Max(bx, cx));
            float minZ = MathF.Min(az, MathF.Min(bz, cz));
            float maxZ = MathF.Max(az, MathF.Max(bz, cz));

            int gx0 = Math.Clamp((int)MathF.Floor(minX + half), 0, gridRes - 1);
            int gx1 = Math.Clamp((int)MathF.Floor(maxX + half), 0, gridRes - 1);
            int gz0 = Math.Clamp((int)MathF.Floor(minZ + half), 0, gridRes - 1);
            int gz1 = Math.Clamp((int)MathF.Floor(maxZ + half), 0, gridRes - 1);

            float area2 = (bx - ax) * (cz - az) - (bz - az) * (cx - ax);
            if (MathF.Abs(area2) < 1e-6f) return;
            float sign = area2 > 0f ? 1f : -1f;

            for (int gz = gz0; gz <= gz1; gz++)
            {
                float pz = -half + gz + 0.5f;
                int row = gz * gridRes;
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    if (mask[row + gx]) continue;
                    float px = -half + gx + 0.5f;
                    float e0 = ((bx - ax) * (pz - az) - (bz - az) * (px - ax)) * sign;
                    float e1 = ((cx - bx) * (pz - bz) - (cz - bz) * (px - bx)) * sign;
                    float e2 = ((ax - cx) * (pz - cz) - (az - cz) * (px - cx)) * sign;
                    if (e0 >= -1e-4f && e1 >= -1e-4f && e2 >= -1e-4f)
                    {
                        mask[row + gx] = true;
                    }
                }
            }
        }

        private static bool[] BuildTrunkMask1m(MatchState state, StaticOccupancy occ, float half, int gridRes)
        {
            var mask = new bool[gridRes * gridRes];
            var trees = state.SionMap?.Trees.Trees;
            if (trees is null || trees.Count == 0) return mask;

            for (int i = 0; i < trees.Count; i++)
            {
                var t = trees[i];
                if (!t.IsMonumental && t.TrunkRadiusM < SionTreeDestructionState.MonumentalRamResistanceRadiusM)
                {
                    continue;
                }
                float r = t.TrunkRadiusM + 0.75f;
                float rSq = r * r;
                int gx0 = Math.Clamp((int)MathF.Floor(t.X - r + half), 0, gridRes - 1);
                int gx1 = Math.Clamp((int)MathF.Floor(t.X + r + half), 0, gridRes - 1);
                int gz0 = Math.Clamp((int)MathF.Floor(t.Z - r + half), 0, gridRes - 1);
                int gz1 = Math.Clamp((int)MathF.Floor(t.Z + r + half), 0, gridRes - 1);
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float wz = -half + gz + 0.5f;
                    float dz = wz - t.Z;
                    int row = gz * gridRes;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float wx = -half + gx + 0.5f;
                        float dx = wx - t.X;
                        if (dx * dx + dz * dz <= rSq && occ.IsBlocked(wx, wz, 0f))
                        {
                            mask[row + gx] = true;
                        }
                    }
                }
            }
            return mask;
        }

        private static bool[] BuildCoverMask1m(MatchState state, StaticOccupancy occ, float half, int gridRes)
        {
            var mask = new bool[gridRes * gridRes];
            var boxes = state.ArenaCoverBoxes;
            if (boxes.Count == 0) return mask;

            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                float hx = b.HalfX + 0.75f;
                float hz = b.HalfZ + 0.75f;
                int gx0 = Math.Clamp((int)MathF.Floor(b.X - hx + half), 0, gridRes - 1);
                int gx1 = Math.Clamp((int)MathF.Floor(b.X + hx + half), 0, gridRes - 1);
                int gz0 = Math.Clamp((int)MathF.Floor(b.Z - hz + half), 0, gridRes - 1);
                int gz1 = Math.Clamp((int)MathF.Floor(b.Z + hz + half), 0, gridRes - 1);
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float wz = -half + gz + 0.5f;
                    int row = gz * gridRes;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float wx = -half + gx + 0.5f;
                        if (occ.IsBlocked(wx, wz, 0f))
                        {
                            mask[row + gx] = true;
                        }
                    }
                }
            }
            return mask;
        }

        internal static List<MapAuditRoadBuildingOverlap> ClusterRoadBuildingOverlaps(
            MatchState state,
            bool[] overlap1m,
            int gridRes,
            float half,
            double centerE,
            double centerN)
        {
            var result = new List<MapAuditRoadBuildingOverlap>();
            var city = state.SionCity;
            if (city is null) return result;

            var visited = new bool[overlap1m.Length];
            var queue = new Queue<int>(256);
            ReadOnlySpan<int> dxs = stackalloc int[] { 1, -1, 0, 0 };
            ReadOnlySpan<int> dzs = stackalloc int[] { 0, 0, 1, -1 };

            var rawClusters = new List<(int Area, float Ax, float Az, int BldgId, string Name, uint Egid, string Zone)>();
            for (int start = 0; start < overlap1m.Length; start++)
            {
                if (!overlap1m[start] || visited[start]) continue;

                visited[start] = true;
                queue.Enqueue(start);
                int count = 0;
                double sumX = 0, sumZ = 0;
                float sampleWx = 0, sampleWz = 0;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int gx = cur % gridRes;
                    int gz = cur / gridRes;
                    float wx = -half + gx + 0.5f;
                    float wz = -half + gz + 0.5f;
                    if (count == 0) { sampleWx = wx; sampleWz = wz; }
                    count++;
                    sumX += wx;
                    sumZ += wz;

                    for (int d = 0; d < 4; d++)
                    {
                        int nx = gx + dxs[d];
                        int nz = gz + dzs[d];
                        if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes) continue;
                        int nb = nz * gridRes + nx;
                        if (overlap1m[nb] && !visited[nb])
                        {
                            visited[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }

                float cx = (float)(sumX / count);
                float cz = (float)(sumZ / count);
                var bMeta = FindBuildingAt(city.Catalog, cx, cz, half) ?? FindBuildingAt(city.Catalog, sampleWx, sampleWz, half);
                rawClusters.Add((
                    count, cx, cz,
                    bMeta?.BuildingId ?? -1,
                    bMeta?.Name ?? string.Empty,
                    bMeta?.Egid ?? 0u,
                    bMeta?.MicroZone.ToString() ?? string.Empty));
            }

            int idx = 0;
            foreach (var c in rawClusters.OrderByDescending(x => x.Area).ThenBy(x => x.BldgId))
            {
                idx++;
                var (e, n) = SionLv95Transform.ArenaToLv95(c.Ax, c.Az, centerE, centerN);
                result.Add(new MapAuditRoadBuildingOverlap(
                    Id: $"road_bldg_{idx:D3}",
                    BuildingId: c.BldgId,
                    BuildingName: c.Name,
                    Egid: c.Egid,
                    MicroZone: c.Zone,
                    AreaSqM: c.Area,
                    ArenaX: c.Ax,
                    ArenaZ: c.Az,
                    Lv95E: e,
                    Lv95N: n));
            }
            return result;
        }

        private static CgaBuildingMeta? FindBuildingAt(SionCityCatalog catalog, float x, float z, float half)
        {
            int tx = Math.Clamp((int)MathF.Floor((x + half) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((z + half) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);

            CgaBuildingMeta? bestAabb = null;
            for (int dtz = -1; dtz <= 1; dtz++)
            {
                int ntz = tz + dtz;
                if ((uint)ntz >= SionCityCatalog.TileGrid) continue;
                for (int dtx = -1; dtx <= 1; dtx++)
                {
                    int ntx = tx + dtx;
                    if ((uint)ntx >= SionCityCatalog.TileGrid) continue;
                    var ids = catalog.GetBuildingIdsForTile(ntx, ntz);
                    for (int i = 0; i < ids.Count; i++)
                    {
                        ushort bid = (ushort)ids[i];
                        var bm = catalog.Buildings[bid];
                        if (x < bm.BoundsMin.X - 1f || x > bm.BoundsMax.X + 1f ||
                            z < bm.BoundsMin.Z - 1f || z > bm.BoundsMax.Z + 1f)
                        {
                            continue;
                        }
                        if (catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bid, x, z, 1.0f))
                        {
                            return bm;
                        }
                        bestAabb ??= bm;
                    }
                }
            }
            return bestAabb;
        }

        internal static List<MapAuditSteepRoadDrop> ClusterSteepRoadDrops(
            bool[] steepRoad1m,
            float[] roadSlope1m,
            float[] roadDrop1m,
            int gridRes,
            float half,
            double centerE,
            double centerN)
        {
            var visited = new bool[steepRoad1m.Length];
            var queue = new Queue<int>(256);
            ReadOnlySpan<int> dxs = stackalloc int[] { 1, -1, 0, 0 };
            ReadOnlySpan<int> dzs = stackalloc int[] { 0, 0, 1, -1 };

            var raw = new List<(int Area, float MaxSlope, float MaxDrop, float Ax, float Az)>();
            for (int start = 0; start < steepRoad1m.Length; start++)
            {
                if (!steepRoad1m[start] || visited[start]) continue;
                visited[start] = true;
                queue.Enqueue(start);
                int count = 0;
                float maxSlope = 0f, maxDrop = 0f;
                double sumX = 0, sumZ = 0;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int gx = cur % gridRes;
                    int gz = cur / gridRes;
                    float wx = -half + gx + 0.5f;
                    float wz = -half + gz + 0.5f;
                    count++;
                    sumX += wx;
                    sumZ += wz;
                    if (roadSlope1m[cur] > maxSlope) maxSlope = roadSlope1m[cur];
                    if (roadDrop1m[cur] > maxDrop) maxDrop = roadDrop1m[cur];

                    for (int d = 0; d < 4; d++)
                    {
                        int nx = gx + dxs[d];
                        int nz = gz + dzs[d];
                        if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes) continue;
                        int nb = nz * gridRes + nx;
                        if (steepRoad1m[nb] && !visited[nb])
                        {
                            visited[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }

                raw.Add((count, maxSlope, maxDrop, (float)(sumX / count), (float)(sumZ / count)));
            }

            var result = new List<MapAuditSteepRoadDrop>(raw.Count);
            int idx = 0;
            foreach (var r in raw.OrderByDescending(x => x.Area).ThenByDescending(x => x.MaxSlope))
            {
                idx++;
                var (e, n) = SionLv95Transform.ArenaToLv95(r.Ax, r.Az, centerE, centerN);
                result.Add(new MapAuditSteepRoadDrop(
                    Id: $"steep_road_{idx:D3}",
                    AreaSqM: r.Area,
                    MaxSlope: MathF.Round(r.MaxSlope, 3),
                    MaxStepDropM: MathF.Round(r.MaxDrop, 3),
                    ArenaX: r.Ax,
                    ArenaZ: r.Az,
                    Lv95E: e,
                    Lv95N: n));
            }
            return result;
        }

        internal static bool[] DetectOneWayTraps(
            MatchState state,
            NavField nav,
            StaticOccupancy occ,
            MobilityKind mob,
            out int trapCount)
        {
            int n = nav.CellCount;
            var unblocked = new bool[n];
            var heights = new float[n];
            var giantMask = new bool[n];
            var passableMask = new bool[n];

            for (int i = 0; i < n; i++)
            {
                nav.CellToWorld(i, out float wx, out float wz);
                heights[i] = state.Terrain.SampleHeight(wx, wz);
                if (MathF.Abs(wx) <= nav.HalfExtent - GroundTraversal.ObstaclePadMeters &&
                    MathF.Abs(wz) <= nav.HalfExtent - GroundTraversal.ObstaclePadMeters &&
                    !occ.IsBlocked(wx, wz, GroundTraversal.ObstaclePadMeters))
                {
                    unblocked[i] = true;
                }
                giantMask[i] = nav.IsInGiantComponent(i, mob);
                passableMask[i] = nav.IsCellPassable(i, mob);
            }

            return DetectOneWayTrapsFromGrid(
                nav.GridRes,
                NavField.CellSizeMeters,
                heights,
                unblocked,
                giantMask,
                passableMask,
                GroundTraversal.MaxGrade(mob),
                out trapCount);
        }

        internal static bool[] DetectOneWayTrapsFromGrid(
            int gridRes,
            float cellSizeMeters,
            float[] heights,
            bool[] unblocked,
            bool[] giantMask,
            bool[] passableMask,
            float maxSlope,
            out int trapCount)
        {
            int n = gridRes * gridRes;
            var dropReach = new bool[n];
            var escapeReach = new bool[n];
            var qDrop = new Queue<int>(Math.Min(4096, n));
            var qEsc = new Queue<int>(Math.Min(4096, n));

            for (int i = 0; i < n; i++)
            {
                if (giantMask[i])
                {
                    dropReach[i] = true;
                    escapeReach[i] = true;
                    qDrop.Enqueue(i);
                    qEsc.Enqueue(i);
                }
            }

            // Forward BFS: giant -> downhill/walkable into pocket
            while (qDrop.Count > 0)
            {
                int cur = qDrop.Dequeue();
                int cx = cur % gridRes;
                int cz = cur / gridRes;
                float hc = heights[cur];
                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes) continue;
                    int next = nz * gridRes + nx;
                    if (!unblocked[next] || dropReach[next]) continue;
                    float dist = d < 4 ? cellSizeMeters : cellSizeMeters * 1.41421356f;
                    if ((heights[next] - hc) <= maxSlope * dist)
                    {
                        dropReach[next] = true;
                        qDrop.Enqueue(next);
                    }
                }
            }

            // Reverse BFS: can a rig at 'next' climb out into 'cur' toward giant component?
            while (qEsc.Count > 0)
            {
                int cur = qEsc.Dequeue();
                int cx = cur % gridRes;
                int cz = cur / gridRes;
                float hc = heights[cur];
                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes) continue;
                    int next = nz * gridRes + nx;
                    if (!unblocked[next] || escapeReach[next]) continue;
                    float dist = d < 4 ? cellSizeMeters : cellSizeMeters * 1.41421356f;
                    if ((hc - heights[next]) <= maxSlope * dist)
                    {
                        escapeReach[next] = true;
                        qEsc.Enqueue(next);
                    }
                }
            }

            var traps = new bool[n];
            trapCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (passableMask[i] && dropReach[i] && !escapeReach[i])
                {
                    traps[i] = true;
                    trapCount++;
                }
            }
            return traps;
        }

        private static List<MapAuditOneWayTrap> ClusterNavMaskBasins(
            NavField nav,
            bool[] mask,
            MobilityKind mob,
            double centerE,
            double centerN)
        {
            int gridRes = nav.GridRes;
            var visited = new bool[mask.Length];
            var queue = new Queue<int>(64);
            var raw = new List<(int Count, float Ax, float Az)>();

            for (int start = 0; start < mask.Length; start++)
            {
                if (!mask[start] || visited[start]) continue;
                visited[start] = true;
                queue.Enqueue(start);
                int count = 0;
                double sumX = 0, sumZ = 0;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cx = cur % gridRes;
                    int cz = cur / gridRes;
                    nav.CellToWorld(cur, out float wx, out float wz);
                    count++;
                    sumX += wx;
                    sumZ += wz;

                    for (int d = 0; d < 8; d++)
                    {
                        int nx = cx + Dx8[d];
                        int nz = cz + Dz8[d];
                        if ((uint)nx >= (uint)gridRes || (uint)nz >= (uint)gridRes) continue;
                        int nb = nz * gridRes + nx;
                        if (mask[nb] && !visited[nb])
                        {
                            visited[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }

                raw.Add((count, (float)(sumX / count), (float)(sumZ / count)));
            }

            var result = new List<MapAuditOneWayTrap>(raw.Count);
            int idx = 0;
            foreach (var r in raw.OrderByDescending(x => x.Count))
            {
                idx++;
                var (e, n) = SionLv95Transform.ArenaToLv95(r.Ax, r.Az, centerE, centerN);
                result.Add(new MapAuditOneWayTrap(
                    Id: $"trap_{mob.ToString().ToLowerInvariant()}_{idx:D3}",
                    Mobility: mob.ToString(),
                    CellCount: r.Count,
                    AreaSqM: r.Count * 64,
                    ArenaX: r.Ax,
                    ArenaZ: r.Az,
                    Lv95E: e,
                    Lv95N: n));
            }
            return result;
        }

        private static void RenderOccupancyPng(
            string path,
            MatchState state,
            StaticOccupancy occ,
            bool[] pavedRoad1m,
            bool[] trunk1m,
            bool[] cover1m,
            float half,
            int occRes,
            int pxMinX,
            int pxMinZ,
            int imgW,
            int imgH)
        {
            byte[] rgb = new byte[imgW * imgH * 3];
            for (int row = 0; row < imgH; row++)
            {
                int gz = pxMinZ + row;
                float wz = -half + gz + 0.5f;
                int occRow = gz * occRes;
                int dstRow = row * imgW * 3;
                for (int col = 0; col < imgW; col++)
                {
                    int gx = pxMinX + col;
                    float wx = -half + gx + 0.5f;
                    int occIdx = occRow + gx;

                    byte r = 28, g = 32, b = 36;
                    if (pavedRoad1m[occIdx])
                    {
                        r = 86; g = 94; b = 108;
                    }
                    if (occ.IsBuildingInterior(wx, wz))
                    {
                        r = 180; g = 124; b = 80;
                    }
                    else if (trunk1m[occIdx])
                    {
                        r = 56; g = 168; b = 72;
                    }
                    else if (cover1m[occIdx])
                    {
                        r = 168; g = 152; b = 92;
                    }
                    else if (occ.IsBlocked(wx, wz, 0f))
                    {
                        r = 222; g = 226; b = 234;
                    }

                    int dst = dstRow + col * 3;
                    rgb[dst] = r;
                    rgb[dst + 1] = g;
                    rgb[dst + 2] = b;
                }
            }
            PngWriter.WriteRgb24(path, imgW, imgH, rgb);
        }

        private static void RenderComponentPng(
            string path,
            NavField nav,
            StaticOccupancy occ,
            MobilityKind mob,
            bool[] trapMask,
            bool[] pocket12Mask,
            float half,
            int pxMinX,
            int pxMinZ,
            int imgW,
            int imgH)
        {
            byte[] rgb = new byte[imgW * imgH * 3];
            for (int row = 0; row < imgH; row++)
            {
                int gz = pxMinZ + row;
                float wz = -half + gz + 0.5f;
                int dstRow = row * imgW * 3;
                for (int col = 0; col < imgW; col++)
                {
                    int gx = pxMinX + col;
                    float wx = -half + gx + 0.5f;
                    int cell = nav.WorldToCellIndex(wx, wz);

                    byte r, g, b;
                    if (!nav.IsCellPassable(cell, mob))
                    {
                        if (occ.IsBlocked(wx, wz, GroundTraversal.ObstaclePadMeters))
                        {
                            r = 38; g = 42; b = 50;
                        }
                        else
                        {
                            r = 74; g = 86; b = 112;
                        }
                    }
                    else if (trapMask[cell])
                    {
                        r = 225; g = 45; b = 215;
                    }
                    else if (nav.IsInGiantComponent(cell, mob))
                    {
                        r = 46; g = 178; b = 86;
                    }
                    else if (pocket12Mask[cell])
                    {
                        r = 240; g = 215; b = 35;
                    }
                    else
                    {
                        r = 205; g = 140; b = 40;
                    }

                    int dst = dstRow + col * 3;
                    rgb[dst] = r;
                    rgb[dst + 1] = g;
                    rgb[dst + 2] = b;
                }
            }
            PngWriter.WriteRgb24(path, imgW, imgH, rgb);
        }

        private static void RenderDefectsPng(
            string path,
            NavField nav,
            bool[] pavedRoad1m,
            bool[] overlap1m,
            bool[] steepRoad1m,
            bool[] anyTrapMask,
            bool[] anyPocket12Mask,
            float half,
            int occRes,
            int pxMinX,
            int pxMinZ,
            int imgW,
            int imgH)
        {
            byte[] rgb = new byte[imgW * imgH * 3];
            for (int row = 0; row < imgH; row++)
            {
                int gz = pxMinZ + row;
                float wz = -half + gz + 0.5f;
                int occRow = gz * occRes;
                int dstRow = row * imgW * 3;
                int iz = (int)MathF.Floor(wz);
                bool gridZ = (iz % 100) == 0;
                bool axisZ = iz == 0;

                for (int col = 0; col < imgW; col++)
                {
                    int gx = pxMinX + col;
                    float wx = -half + gx + 0.5f;
                    int occIdx = occRow + gx;
                    int cell = nav.WorldToCellIndex(wx, wz);

                    byte r = 24, g = 28, b = 34;
                    if (pavedRoad1m[occIdx])
                    {
                        r = 68; g = 74; b = 86;
                    }

                    if (anyPocket12Mask[cell])
                    {
                        r = 240; g = 215; b = 35; // Yellow: sealed pockets >= 12 cells
                    }
                    if (anyTrapMask[cell])
                    {
                        r = 225; g = 45; b = 215; // Magenta: one-way traps
                    }
                    if (steepRoad1m[occIdx])
                    {
                        r = 245; g = 145; b = 25; // Orange: steep paved-road DEM drops
                    }
                    if (overlap1m[occIdx])
                    {
                        r = 235; g = 45; b = 45; // Red: road-building overlaps
                    }

                    int ix = (int)MathF.Floor(wx);
                    bool gridX = (ix % 100) == 0;
                    bool axisX = ix == 0;
                    if (axisX || axisZ)
                    {
                        r = (byte)Math.Min(255, r + 55);
                        g = (byte)Math.Min(255, g + 55);
                        b = (byte)Math.Min(255, b + 55);
                    }
                    else if (gridX || gridZ)
                    {
                        r = (byte)Math.Min(255, r + 28);
                        g = (byte)Math.Min(255, g + 28);
                        b = (byte)Math.Min(255, b + 28);
                    }

                    int dst = dstRow + col * 3;
                    rgb[dst] = r;
                    rgb[dst + 1] = g;
                    rgb[dst + 2] = b;
                }
            }
            PngWriter.WriteRgb24(path, imgW, imgH, rgb);
        }

        private static List<SionCameraPoseSpec> BuildTourWaypoints(
            MatchState state,
            NavField nav,
            StaticOccupancy occ,
            bool[] pavedRoad1m,
            float half,
            int occRes,
            double centerE,
            double centerN,
            List<MapAuditRoadBuildingOverlap> roadOverlaps,
            List<MapAuditSteepRoadDrop> steepDrops,
            List<MapAuditOneWayTrap> traps,
            List<MapAuditSealedPocket> pockets)
        {
            var poses = new List<SionCameraPoseSpec>(16);

            if (state.MapKind == ArenaMapKind.Sion)
            {
                // Deterministic Sion street anchor waypoints across distinct districts
                (string Id, float AnchorX, float AnchorZ, float YawDeg, string Note)[] anchors =
                {
                    ("sion_street_grand_pont", -156.65f, -306.82f, 205f, "Rue du Grand-Pont Old Town street corridor"),
                    ("sion_street_planta", -407.98f, -76.19f, 55f, "Place de la Planta civic plaza"),
                    ("sion_street_station_n", -320f, 340f, 15f, "Sion station / Av. de la Gare north corridor"),
                    ("sion_street_rhone_east", 320f, 320f, 315f, "East Rhone / industrial approach"),
                };

                foreach (var a in anchors)
                {
                    var (wx, wz) = SnapToNearestPassableStreet(nav, occ, pavedRoad1m, half, occRes, a.AnchorX, a.AnchorZ);
                    var (e, n) = SionLv95Transform.ArenaToLv95(wx, wz, centerE, centerN);
                    poses.Add(new SionCameraPoseSpec(a.Id, wx, wz, e, n, 2.2f, a.YawDeg, -4f, 56f, "map-audit:street", a.Note));
                }
            }
            else
            {
                (string Id, float X, float Z, float YawDeg, string Note)[] desertAnchors =
                {
                    ("desert_center_north", 0f, -120f, 0f, "Desert center looking North"),
                    ("desert_center_east", 120f, 0f, 90f, "Desert east quadrant looking East"),
                    ("desert_center_south", 0f, 120f, 180f, "Desert south quadrant looking South"),
                    ("desert_center_west", -120f, 0f, 270f, "Desert west quadrant looking West"),
                };
                foreach (var a in desertAnchors)
                {
                    var (wx, wz) = SnapToNearestPassableStreet(nav, occ, pavedRoad1m, half, occRes, a.X, a.Z);
                    var (e, n) = SionLv95Transform.ArenaToLv95(wx, wz, centerE, centerN);
                    poses.Add(new SionCameraPoseSpec(a.Id, wx, wz, e, n, 3.0f, a.YawDeg, -6f, 56f, "map-audit:desert", a.Note));
                }
            }

            // Append top flagged defect hotspots (up to 2 per category)
            foreach (var ov in roadOverlaps.Take(2))
            {
                AddHotspotPose(poses, nav, occ, centerE, centerN, ov.Id, ov.ArenaX, ov.ArenaZ,
                    "map-audit:road-building-overlap",
                    $"Road-building overlap ({ov.AreaSqM} m^2) bldg #{ov.BuildingId} {ov.BuildingName} ({ov.MicroZone})");
            }
            foreach (var sd in steepDrops.Take(2))
            {
                AddHotspotPose(poses, nav, occ, centerE, centerN, sd.Id, sd.ArenaX, sd.ArenaZ,
                    "map-audit:steep-road-drop",
                    $"Steep paved-road DEM drop ({sd.AreaSqM} m^2, maxSlope={sd.MaxSlope:F2}, drop={sd.MaxStepDropM:F2}m)");
            }
            foreach (var tr in traps.Take(2))
            {
                AddHotspotPose(poses, nav, occ, centerE, centerN, tr.Id, tr.ArenaX, tr.ArenaZ,
                    "map-audit:one-way-trap",
                    $"One-way trap basin ({tr.Mobility}, {tr.CellCount} cells / {tr.AreaSqM} m^2)");
            }
            foreach (var pk in pockets.Take(2))
            {
                AddHotspotPose(poses, nav, occ, centerE, centerN, pk.Id, pk.ArenaX, pk.ArenaZ,
                    "map-audit:sealed-pocket",
                    $"Sealed pocket >=12 cells ({pk.Mobility}, {pk.CellCount} cells / {pk.AreaSqM} m^2)");
            }

            return poses;
        }

        private static void AddHotspotPose(
            List<SionCameraPoseSpec> poses,
            NavField nav,
            StaticOccupancy occ,
            double centerE,
            double centerN,
            string id,
            float targetX,
            float targetZ,
            string source,
            string note)
        {
            // Place camera ~16 m away in an unblocked spot looking at the defect, or elevated above if fully surrounded
            float camX = targetX;
            float camZ = targetZ - 16f;
            float yawDeg = 180f;
            float heightM = 6.0f;
            float pitchDeg = -18f;

            bool foundVantage = false;
            for (int ring = 0; ring < 3 && !foundVantage; ring++)
            {
                float dist = 14f + ring * 8f;
                for (int k = 0; k < 16; k++)
                {
                    float ang = k * (MathF.PI * 2f / 16f);
                    float tx = targetX + MathF.Cos(ang) * dist;
                    float tz = targetZ + MathF.Sin(ang) * dist;
                    if (MathF.Abs(tx) < nav.HalfExtent - 8f &&
                        MathF.Abs(tz) < nav.HalfExtent - 8f &&
                        !occ.IsBlocked(tx, tz, 2.0f))
                    {
                        camX = tx;
                        camZ = tz;
                        float dx = targetX - camX;
                        float dz = targetZ - camZ;
                        yawDeg = (MathF.Atan2(dx, -dz) * (180f / MathF.PI) + 360f) % 360f;
                        foundVantage = true;
                        break;
                    }
                }
            }

            if (!foundVantage)
            {
                camX = targetX;
                camZ = targetZ;
                heightM = 18f;
                pitchDeg = -45f;
            }

            var (e, n) = SionLv95Transform.ArenaToLv95(camX, camZ, centerE, centerN);
            poses.Add(new SionCameraPoseSpec(id, camX, camZ, e, n, heightM, MathF.Round(yawDeg, 1), pitchDeg, 56f, source, note));
        }

        private static (float X, float Z) SnapToNearestPassableStreet(
            NavField nav,
            StaticOccupancy occ,
            bool[] pavedRoad1m,
            float half,
            int occRes,
            float anchorX,
            float anchorZ)
        {
            float bestDistSq = float.PositiveInfinity;
            float bestX = anchorX;
            float bestZ = anchorZ;
            bool foundRoad = false;

            for (int radius = 0; radius <= 96; radius += 4)
            {
                for (int dz = -radius; dz <= radius; dz += 4)
                {
                    for (int dx = -radius; dx <= radius; dx += 4)
                    {
                        float wx = anchorX + dx;
                        float wz = anchorZ + dz;
                        if (MathF.Abs(wx) >= half - 8f || MathF.Abs(wz) >= half - 8f) continue;
                        if (occ.IsBlocked(wx, wz, 1.5f)) continue;
                        if (!nav.IsWorldPassable(wx, wz, MobilityKind.Wheeled)) continue;

                        int gx = Math.Clamp((int)MathF.Floor(wx + half), 0, occRes - 1);
                        int gz = Math.Clamp((int)MathF.Floor(wz + half), 0, occRes - 1);
                        bool onRoad = pavedRoad1m[gz * occRes + gx];
                        float d2 = dx * dx + dz * dz;
                        if ((onRoad && !foundRoad) || (onRoad == foundRoad && d2 < bestDistSq))
                        {
                            foundRoad = onRoad;
                            bestDistSq = d2;
                            bestX = wx;
                            bestZ = wz;
                        }
                    }
                }
                if (foundRoad) break;
            }

            return (bestX, bestZ);
        }

        private static bool TryReadArg(string[] args, ref int index, out string value, out string? error)
        {
            if (index + 1 >= args.Length)
            {
                value = string.Empty;
                error = $"Missing value after '{args[index]}'.";
                return false;
            }
            value = args[++index];
            error = null;
            return true;
        }

        private static bool TryParseCrop(string raw, out MapAuditCrop? crop, out string? error)
        {
            crop = null;
            error = null;
            string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 4)
            {
                error = $"Expected --crop x0,x1,z0,z1 (4 numbers), got '{raw}'.";
                return false;
            }
            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x0) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x1) ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z0) ||
                !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z1) ||
                !float.IsFinite(x0) || !float.IsFinite(x1) || !float.IsFinite(z0) || !float.IsFinite(z1) ||
                x1 <= x0 || z1 <= z0)
            {
                error = $"Invalid --crop bounds '{raw}'; require finite x0 < x1 and z0 < z1.";
                return false;
            }
            crop = new MapAuditCrop(x0, x1, z0, z1);
            return true;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: arenabench map-audit --map <sion|desert> --out <dir> [--crop x0,x1,z0,z1] [--seed <N>]");
        }
    }
}
