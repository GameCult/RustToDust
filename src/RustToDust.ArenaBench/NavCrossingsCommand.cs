using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RustToDust.Core;
using RustToDust.Core.Navigation;

namespace RustToDust.ArenaBench
{
    public static class NavCrossingsCommand
    {
        private const string GeneratorVersion = "cut37q2.h2-v9";
        private const float MaxRampGrade = 0.38f; // drivable uphill by Wheeled/Walker without stalling in Box3D physics
        private const float PreferredTrackedGrade = 0.30f;
        private static readonly float[] WideHalfWidths = { 7.5f, 6.0f, 5.0f, 4.0f, 3.0f };
        private static readonly float[] RoadHalfWidths = { 8.0f, 7.0f, 6.0f, 5.0f, 4.0f, 3.5f, 3.0f };
        private static readonly int[] Dx8 = { 1, -1, 0, 0, 1, -1, 1, -1 };
        private static readonly int[] Dz8 = { 0, 0, 1, -1, 1, 1, -1, -1 };

        public static int Run(string[] args)
        {
            string? outPath = null;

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
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: Missing value after '--map'.");
                            return 1;
                        }
                        string mapVal = args[++i];
                        if (!string.Equals(mapVal, "sion", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine($"Error: nav-crossings currently supports '--map sion' only, got '{mapVal}'.");
                            return 1;
                        }
                        break;
                    case "--out":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: Missing value after '--out'.");
                            return 1;
                        }
                        outPath = args[++i];
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown nav-crossings argument '{arg}'.");
                        PrintUsage();
                        return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("Error: '--out <json>' is required.");
                PrintUsage();
                return 1;
            }

            string resolvedOut = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(resolvedOut)!);

            try
            {
                var doc = GenerateSionCrossings(out string summary);
                string json = JsonSerializer.Serialize(doc, SionCrossingCatalog.JsonOptions).Replace("\r\n", "\n") + "\n";
                File.WriteAllText(resolvedOut, json, new UTF8Encoding(false));
                Console.WriteLine(summary);
                Console.WriteLine($"  Wrote {doc.Ramps.Count} ramps, {doc.RoadBuildingOverlaps.Count} overlaps, {doc.Rejected.Count} rejected -> {resolvedOut}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"nav-crossings failed: {ex}");
                return 1;
            }
        }

        public static SionCrossingDocument GenerateSionCrossings(out string summary)
        {
            var pristineMap = SionMapLoader.Load().WithCrossings(SionCrossingCatalog.Empty);
            var baseState = new MatchState(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableCameraDrones: false,
                sionMapOverride: pristineMap);

            float half = baseState.Terrain.MapHalfExtent;
            int occRes = baseState.Occupancy.GridRes;
            var ramps = new List<SionCrossingRamp>(256);
            var overlapRecords = new List<SionRoadBuildingOverlapRecord>(256);
            var rejected = new List<SionRejectedCrossing>(64);

            bool[] pavedRoad1m = MapAuditCommand.BuildPavedRoadMask1m(baseState, half, occRes);

            // Pass 1A: Road-continuity pass (road-grade across steep paved DEM drops)
            GenerateRoadGradeRamps(baseState, pavedRoad1m, ramps, rejected);

            // Pass 1B: Road-vs-building overlap ledger & bypass ramps
            GenerateRoadBuildingOverlapsAndBypasses(baseState, pavedRoad1m, ramps, overlapRecords);

            // Pass 2A: Iterative sealed-pocket + castle-hill ('c') + embankment ('b') ramps
            // Multiple rounds allow upper hillside/terrace pockets (Valere, Tourbillon, Clavau) to connect
            // into newly joined lower terraces without skipping over intermediate ground.
            // Prefer ramps that steepen zero paved road cells first; only allow tiny paved-road margin in later rescue rounds.
            MatchState curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            var unconnectablePockets = new HashSet<int>();
            var triedRampKeys = new HashSet<(int P, int G)>();
            for (int round = 0; round < 10; round++)
            {
                int maxNewSteep = round < 6 ? 0 : 6;
                int added = GeneratePocketRampsRound(
                    curState, pavedRoad1m, ramps, rejected, unconnectablePockets, triedRampKeys,
                    minPocketSize: 12, round: round, maxNewlySteepRoadCells: maxNewSteep, preferTrackedPreserving: true, recordRejects: false);
                if (added == 0)
                {
                    if (round < 6)
                    {
                        round = 5;
                        continue;
                    }
                    break;
                }
                curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            }

            // Pass 2A-small: bridge 4..11-cell hillside terrace pockets (strictly preserving Tracked & never steepening paved roads)
            for (int round = 0; round < 3; round++)
            {
                int added = GeneratePocketRampsRound(
                    curState, pavedRoad1m, ramps, rejected, unconnectablePockets, triedRampKeys,
                    minPocketSize: 4, round: round, maxNewlySteepRoadCells: 0, preferTrackedPreserving: true, requireTrackedPreserving: true, recordRejects: false);
                if (added == 0) break;
                curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            }

            // Pass 2B: Ditch exits / enclosed downhill pits & one-way traps
            for (int round = 0; round < 2; round++)
            {
                int added = GenerateDitchAndTrapExits(curState, pavedRoad1m, ramps, rejected, recordRejects: round == 1);
                if (added == 0) break;
                curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            }

            // Pass 2C: Long one-way walls > 60 m inside the giant component every ~200 m
            GenerateLongWallCrossings(curState, pavedRoad1m, ramps);
            curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);

            // Final audit & rescue of any remaining Wheeled non-giant component >= 12 cells:
            // Try one final pass (up to 256 m reach); any remaining >=12 pocket is recorded in rejected.
            for (int round = 0; round < 3; round++)
            {
                int added = GeneratePocketRampsRound(
                    curState, pavedRoad1m, ramps, rejected, unconnectablePockets, triedRampKeys,
                    minPocketSize: 12, round: 10 + round, maxNewlySteepRoadCells: 6, preferTrackedPreserving: true, recordRejects: false);
                if (added == 0) break;
                curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            }

            // Post-ramp belt-and-suspenders occupancy guard on the final ramped state:
            // if any ramp shifted terrainY into a StaticOccupancy ground-band collider, prune it to rejected
            // and iterate to a fixed point because pruning one ramp can shift terrain under a neighbor.
            for (int prunePass = 0; prunePass < 8; prunePass++)
            {
                int pruned = 0;
                for (int i = ramps.Count - 1; i >= 0; i--)
                {
                    var r = ramps[i];
                    if (!IsRampClearOfBuildingsAndOccupancy(curState, r.X, r.Z, r.YawRad, r.HalfLen, r.HalfWidth))
                    {
                        ramps.RemoveAt(i);
                        rejected.Add(new SionRejectedCrossing(
                            r.X, r.Z, r.YawRad, r.HalfLen, r.HalfWidth, r.Kind, r.Reason, "post-ramp-occupancy-band-shift"));
                        pruned++;
                    }
                }
                if (pruned == 0)
                {
                    break;
                }
                curState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            }

            AuditRemainingLargePocketsIntoRejected(curState, rejected);

            string genHash = ComputeGeneratorHash(pristineMap.AssetFingerprint);
            var doc = new SionCrossingDocument(
                Version: 1,
                GeneratorHash: genHash,
                Ramps: ramps,
                RoadBuildingOverlaps: overlapRecords,
                Rejected: rejected);

            var finalState = BuildStateWithRamps(pristineMap, ramps, overlapRecords, rejected);
            summary = FormatSummary(baseState, finalState, doc);
            return doc;
        }

        private static MatchState BuildStateWithRamps(
            SionMapData pristineMap,
            List<SionCrossingRamp> ramps,
            List<SionRoadBuildingOverlapRecord> overlapRecords,
            List<SionRejectedCrossing> rejected)
        {
            var cat = SionCrossingCatalog.FromDocument(new SionCrossingDocument(1, "build", ramps, overlapRecords, rejected));
            return new MatchState(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableCameraDrones: false,
                sionMapOverride: pristineMap.WithCrossings(cat));
        }

        private static void GenerateRoadGradeRamps(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> ramps,
            List<SionRejectedCrossing> rejected)
        {
            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            var occ = state.Occupancy;
            var city = state.SionCity;
            float wheeledMax = GroundTraversal.MaxGrade(MobilityKind.Wheeled);

            bool[] steepRoad1m = new bool[occRes * occRes];
            float[] roadSlope1m = new float[occRes * occRes];
            float[] roadDrop1m = new float[occRes * occRes];

            for (int gz = 0; gz < occRes; gz++)
            {
                float wz = -half + gz + 0.5f;
                int row = gz * occRes;
                for (int gx = 0; gx < occRes; gx++)
                {
                    int idx = row + gx;
                    if (!pavedRoad1m[idx]) continue;
                    float wx = -half + gx + 0.5f;
                    if (occ.IsBuildingInterior(wx, wz) || (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0f)))
                    {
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
                    if (maxSlope > wheeledMax)
                    {
                        steepRoad1m[idx] = true;
                        roadSlope1m[idx] = maxSlope;
                        roadDrop1m[idx] = MathF.Max(
                            MathF.Max(MathF.Abs(hW - hC), MathF.Abs(hE - hC)),
                            MathF.Max(MathF.Abs(hN - hC), MathF.Abs(hS - hC)));
                    }
                }
            }

            double centerE = state.SionMap?.Metadata.CenterE ?? SionLv95Transform.DefaultCenterE;
            double centerN = state.SionMap?.Metadata.CenterN ?? SionLv95Transform.DefaultCenterN;
            var clusters = MapAuditCommand.ClusterSteepRoadDrops(steepRoad1m, roadSlope1m, roadDrop1m, occRes, half, centerE, centerN);

            var targets = new List<(float X, float Z, float Slope, int Area, string Tag, bool Priority)>(clusters.Count + 8)
            {
                (-66.0f, -305.9f, 2.13f, 999, "oldtown-66-306", true),
                (-72.3f, -329.8f, 1.88f, 999, "oldtown-72-330", true)
            };

            // Add significant steep clusters (>= 8 m^2) and impassable NavField paved-road edges
            foreach (var c in clusters)
            {
                if (c.AreaSqM >= 8)
                {
                    targets.Add((c.ArenaX, c.ArenaZ, c.MaxSlope, c.AreaSqM, c.Id, false));
                }
            }

            var nav = state.Nav;
            for (int cur = 0; cur < nav.CellCount; cur++)
            {
                if (!nav.IsCellPassable(cur, MobilityKind.Wheeled)) continue;
                nav.CellToWorld(cur, out float cx, out float cz);
                if (!IsNearPavedRoad(pavedRoad1m, half, occRes, cx, cz, radiusM: 1)) continue;

                int gx = cur % nav.GridRes;
                int gz = cur / nav.GridRes;
                for (int d = 0; d < 4; d++)
                {
                    int nx = gx + Dx8[d];
                    int nz = gz + Dz8[d];
                    if ((uint)nx >= (uint)nav.GridRes || (uint)nz >= (uint)nav.GridRes) continue;
                    int nb = nz * nav.GridRes + nx;
                    if (nb <= cur || !nav.IsCellPassable(nb, MobilityKind.Wheeled)) continue;
                    if (nav.IsEdgePassable(cur, d, MobilityKind.Wheeled)) continue;

                    nav.CellToWorld(nb, out float nbx, out float nbz);
                    if (!IsNearPavedRoad(pavedRoad1m, half, occRes, nbx, nbz, radiusM: 1)) continue;

                    float mx = 0.5f * (cx + nbx);
                    float mz = 0.5f * (cz + nbz);
                    targets.Add((mx, mz, 1.0f, 16, $"road-edge-{cur}-{nb}", true));
                }
            }

            foreach (var t in targets)
            {
                if (IsCoveredByExistingRamp(ramps, t.X, t.Z, extraPad: 1.5f) &&
                    HasPassableRoadCrossingAt(state, ramps, t.X, t.Z))
                {
                    continue;
                }

                if (TryBuildRoadGradeRamp(state, pavedRoad1m, steepRoad1m, ramps, t.X, t.Z, t.Tag, t.Priority, out var ramp, out var rej))
                {
                    ramps.Add(ramp);
                }
                else if (rej is not null && t.Priority)
                {
                    rejected.Add(rej);
                }
            }
        }

        private static bool TryBuildRoadGradeRamp(
            MatchState state,
            bool[] pavedRoad1m,
            bool[] steepRoad1m,
            List<SionCrossingRamp> existingRamps,
            float sx,
            float sz,
            string tag,
            bool allowNarrowerAndLonger,
            out SionCrossingRamp ramp,
            out SionRejectedCrossing? rejected)
        {
            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            ComputeRoadTangent(state.Terrain, pavedRoad1m, half, occRes, sx, sz, out float tx, out float tz);

            float baseAngle = MathF.Atan2(tz, tx);
            float[] angleOffsets = allowNarrowerAndLonger
                ? new[] { 0f, 0.22f, -0.22f, 0.50f, -0.50f, 0.85f, -0.85f, MathF.PI * 0.5f }
                : new[] { 0f, 0.22f, -0.22f, MathF.PI * 0.5f };

            (float Ox, float Oz)[] centerShifts = allowNarrowerAndLonger
                ? new[] { (0f, 0f), (2f, 0f), (-2f, 0f), (0f, 2f), (0f, -2f) }
                : new[] { (0f, 0f) };

            SionCrossingRamp? best = null;
            float bestScore = float.PositiveInfinity;
            int bestNetSteep = int.MaxValue;
            bool isOldTown = tag.StartsWith("oldtown-", StringComparison.Ordinal);

            int[] reachSteps = allowNarrowerAndLonger
                ? new[] { 0, 2, 4, 6, 8, 10, 12, 16, 20, 24, 30, 36 }
                : new[] { 2, 4, 6, 8, 10, 12, 16, 20, 24 };

            foreach (var (ox, oz) in centerShifts)
            {
                float cx0 = sx + ox;
                float cz0 = sz + oz;
                foreach (float angOff in angleOffsets)
                {
                    float ang = baseAngle + angOff;
                    float ux = MathF.Cos(ang);
                    float uz = MathF.Sin(ang);

                    foreach (int rA in reachSteps)
                    {
                        foreach (int rB in reachSteps)
                        {
                            if (rA + rB < 8 || Math.Abs(rA - rB) > 20) continue;
                            float ax = cx0 - rA * ux;
                            float az = cz0 - rA * uz;
                            float bx = cx0 + rB * ux;
                            float bz = cz0 + rB * uz;

                            if (DistanceToSegment2D(sx, sz, ax, az, bx, bz) > 4.4f) continue;

                            if (!IsNearPavedRoad(pavedRoad1m, half, occRes, ax, az, 3) &&
                                !IsNearPavedRoad(pavedRoad1m, half, occRes, bx, bz, 3))
                            {
                                continue;
                            }

                            // Cheap pre-checks before full 0.25m/1m occupancy scan
                            float hA = state.Terrain.SampleBaseHeight(ax, az);
                            float hB = state.Terrain.SampleBaseHeight(bx, bz);
                            float len = rA + rB;
                            float grade = MathF.Abs(hB - hA) / len;
                            if (grade > MaxRampGrade) continue;

                            float slopeA = LocalSlope2m(state.Terrain, ax, az);
                            float slopeB = LocalSlope2m(state.Terrain, bx, bz);
                            if (slopeA > 0.52f || slopeB > 0.52f) continue;

                            if (OverlapsAnyExistingRampCorridor(existingRamps, ax, az, bx, bz, pad: 1.5f))
                            {
                                continue;
                            }

                            if (CountTreesNearSegment(state, ax, az, bx, bz, 3.0f) > 0)
                            {
                                continue;
                            }

                            if (!TryCreateClearRamp(
                                    state,
                                    ax, az, bx, bz,
                                    maxGrade: MaxRampGrade,
                                    halfWidths: RoadHalfWidths,
                                    kind: "road-grade",
                                    reason: $"road-grade {tag} at ({sx:F1},{sz:F1})",
                                    out var cand,
                                    out _,
                                    checkProfile: false))
                            {
                                continue;
                            }

                            // Ensure ramp actually spans across the target drop (sx, sz)
                            if (DistanceToSegment2D(sx, sz, ax, az, bx, bz) > cand.HalfWidth * 0.55f) continue;

                            // Ensure ramp centerline makes a step across the steep center passable
                            var rampBrush = SionCrossingCatalog.ToTerrainBrush(cand);
                            if (!IsLinePassableWithCandidateRamp(state, rampBrush, ax, az, bx, bz, MobilityKind.Wheeled))
                            {
                                continue;
                            }

                            // Avoid placing road-grade ramps underneath an elevated viaduct/bridge deck where streetY sits > 1.5m above terrain
                            float midX = 0.5f * (ax + bx);
                            float midZ = 0.5f * (az + bz);
                            bool underElevatedDeck = false;
                            foreach (var (qx, qz) in new[] { (ax, az), (midX, midZ), (bx, bz) })
                            {
                                float syQ = state.SionMap?.Streets.SampleStreetMaxY(qx, qz) ?? float.NegativeInfinity;
                                float thQ = state.Terrain.SampleHeightWithAdditionalRamp(qx, qz, in rampBrush);
                                if (float.IsFinite(syQ) && syQ > thQ + 1.5f)
                                {
                                    underElevatedDeck = true;
                                    break;
                                }
                            }
                            if (underElevatedDeck)
                            {
                                continue;
                            }

                            // Preserve Tracked connectivity where Tracked already connected the endpoints
                            bool trackedBefore = GroundTraversal.IsStepPassable(state, ax, az, bx, bz, MobilityKind.Tracked);
                            if (trackedBefore && !IsLinePassableWithCandidateRamp(state, rampBrush, ax, az, bx, bz, MobilityKind.Tracked))
                            {
                                continue;
                            }
                            if (!HasDrivableRampProfile(state, in rampBrush))
                            {
                                continue;
                            }

                            int netSteep = EvaluateRampPavedRoadSteepDelta(state, pavedRoad1m, steepRoad1m, in rampBrush, out int newlySteep, out int newlyCleared);
                            if (isOldTown)
                            {
                                if (newlySteep > newlyCleared + 12) continue;
                            }
                            else
                            {
                                // Non-OldTown road-grade ramps must strictly reduce steep paved road area (never create net-new steep berm cells)
                                if (netSteep >= 0 || newlyCleared == 0) continue;
                            }

                            float roadBonus = (IsNearPavedRoad(pavedRoad1m, half, occRes, ax, az, 2) ? 0f : 25f) +
                                              (IsNearPavedRoad(pavedRoad1m, half, occRes, bx, bz, 2) ? 0f : 25f);
                            float trackedPenalty = grade <= PreferredTrackedGrade ? 0f : 25f;
                            float shiftPenalty = (MathF.Abs(ox) + MathF.Abs(oz)) * 2f;
                            float steepPenalty = newlySteep * 25f - newlyCleared * 15f;
                            float score = cand.HalfLen * 2f + grade * 30f + trackedPenalty + MathF.Abs(angOff) * 35f + roadBonus + shiftPenalty + steepPenalty - cand.HalfWidth * 3f;

                            if (score < bestScore)
                            {
                                bestScore = score;
                                best = cand;
                                bestNetSteep = netSteep;
                            }
                        }
                    }
                    if (best is not null && angOff == 0f && ox == 0f && oz == 0f && bestNetSteep < 0) break;
                }
                if (best is not null && bestNetSteep < 0) break;
            }

            if (best is not null)
            {
                ramp = best;
                rejected = null;
                return true;
            }

            ramp = default!;
            rejected = new SionRejectedCrossing(sx, sz, baseAngle, 8f, 2.0f, "road-grade", $"road-grade {tag}", "touches-occupancy-or-no-flat-endpoint");
            return false;
        }

        private static void GenerateRoadBuildingOverlapsAndBypasses(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> ramps,
            List<SionRoadBuildingOverlapRecord> overlapRecords)
        {
            var city = state.SionCity;
            if (city is null) return;

            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            var occ = state.Occupancy;

            bool[] overlap1m = new bool[occRes * occRes];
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
                    }
                }
            }

            double centerE = state.SionMap?.Metadata.CenterE ?? SionLv95Transform.DefaultCenterE;
            double centerN = state.SionMap?.Metadata.CenterN ?? SionLv95Transform.DefaultCenterN;
            var clusters = MapAuditCommand.ClusterRoadBuildingOverlaps(state, overlap1m, occRes, half, centerE, centerN);

            var visited = new int[state.Nav.CellCount];
            int stamp = 1;
            var bfsQ = new Queue<(int Cell, int Depth)>(256);

            foreach (var ov in clusters)
            {
                if (ov.AreaSqM < 8) continue;

                bool severs = CheckOverlapSeversRoad(
                    state, pavedRoad1m, ov.ArenaX, ov.ArenaZ, visited, ref stamp, bfsQ, out var sideA, out var sideB);
                bool bypassed = false;
                if (severs && sideA.HasValue && sideB.HasValue)
                {
                    if (TryBuildBypassRamp(state, pavedRoad1m, ramps, sideA.Value, sideB.Value, ov.ArenaX, ov.ArenaZ, ov.BuildingId, out var bypassRamp))
                    {
                        ramps.Add(bypassRamp);
                        bypassed = true;
                    }
                }

                overlapRecords.Add(new SionRoadBuildingOverlapRecord(
                    BuildingId: ov.BuildingId,
                    X: ov.ArenaX,
                    Z: ov.ArenaZ,
                    AreaSqM: ov.AreaSqM,
                    SeversRoad: severs,
                    Bypassed: bypassed));
            }
        }

        private static bool CheckOverlapSeversRoad(
            MatchState state,
            bool[] pavedRoad1m,
            float cx,
            float cz,
            int[] visited,
            ref int stamp,
            Queue<(int Cell, int Depth)> bfsQ,
            out (float X, float Z)? sideA,
            out (float X, float Z)? sideB)
        {
            sideA = null;
            sideB = null;
            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            int minGx = Math.Clamp((int)MathF.Floor(cx - 28f + half), 0, occRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(cx + 28f + half), 0, occRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(cz - 28f + half), 0, occRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(cz + 28f + half), 0, occRes - 1);
            int w = maxGx - minGx + 1;
            int h = maxGz - minGz + 1;

            var comp = new int[w * h];
            var q = new Queue<int>(256);
            var compCentroids = new List<(int Count, float X, float Z)>();
            int nextId = 1;

            for (int lz = 0; lz < h; lz++)
            {
                for (int lx = 0; lx < w; lx++)
                {
                    int li = lz * w + lx;
                    if (comp[li] != 0) continue;
                    int gx = minGx + lx;
                    int gz = minGz + lz;
                    if (!pavedRoad1m[gz * occRes + gx]) continue;
                    float wx = -half + gx + 0.5f;
                    float wz = -half + gz + 0.5f;
                    if (!GroundTraversal.IsOpen(state, wx, wz)) continue;

                    int id = nextId++;
                    comp[li] = id;
                    q.Enqueue(li);
                    int cnt = 0;
                    double sx = 0, sz = 0;
                    while (q.Count > 0)
                    {
                        int cur = q.Dequeue();
                        int clx = cur % w;
                        int clz = cur / w;
                        float pwx = -half + (minGx + clx) + 0.5f;
                        float pwz = -half + (minGz + clz) + 0.5f;
                        cnt++;
                        sx += pwx;
                        sz += pwz;
                        for (int d = 0; d < 4; d++)
                        {
                            int nlx = clx + Dx8[d];
                            int nlz = clz + Dz8[d];
                            if ((uint)nlx >= (uint)w || (uint)nlz >= (uint)h) continue;
                            int nli = nlz * w + nlx;
                            if (comp[nli] != 0) continue;
                            int ngx = minGx + nlx;
                            int ngz = minGz + nlz;
                            if (!pavedRoad1m[ngz * occRes + ngx]) continue;
                            float nwx = -half + ngx + 0.5f;
                            float nwz = -half + ngz + 0.5f;
                            if (!GroundTraversal.IsOpen(state, nwx, nwz)) continue;
                            comp[nli] = id;
                            q.Enqueue(nli);
                        }
                    }
                    if (cnt >= 16)
                    {
                        compCentroids.Add((cnt, (float)(sx / cnt), (float)(sz / cnt)));
                    }
                }
            }

            if (compCentroids.Count < 2)
            {
                return false;
            }

            var ordered = compCentroids.OrderByDescending(c => c.Count).ToList();
            var nav = state.Nav;
            int cellA = nav.WorldToCellIndex(ordered[0].X, ordered[0].Z);
            int cellB = nav.WorldToCellIndex(ordered[1].X, ordered[1].Z);
            if (!nav.IsCellPassable(cellA, MobilityKind.Wheeled) || !nav.IsCellPassable(cellB, MobilityKind.Wheeled))
            {
                return false;
            }

            // Only counts as severing if NavField cannot connect the two sides locally within 12 hops (~96 m)
            if (IsReachableWithinHops(nav, cellA, cellB, maxHops: 12, visited, ref stamp, bfsQ))
            {
                return false;
            }

            sideA = (ordered[0].X, ordered[0].Z);
            sideB = (ordered[1].X, ordered[1].Z);
            return true;
        }

        private static bool TryBuildBypassRamp(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> existingRamps,
            (float X, float Z) a,
            (float X, float Z) b,
            float ox,
            float oz,
            int buildingId,
            out SionCrossingRamp ramp)
        {
            float dx = b.X - a.X;
            float dz = b.Z - a.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist < 4f)
            {
                ramp = default!;
                return false;
            }
            float ux = dx / dist;
            float uz = dz / dist;
            float px = -uz;
            float pz = ux;

            int[] offsets = { 0, 6, -6, 12, -12, 18, -18, 24, -24 };
            foreach (int off in offsets)
            {
                float ax = a.X + px * off;
                float az = a.Z + pz * off;
                float bx = b.X + px * off;
                float bz = b.Z + pz * off;
                if (OverlapsAnyExistingRampCorridor(existingRamps, ax, az, bx, bz, pad: 1.5f)) continue;
                if (LocalSlope2m(state.Terrain, ax, az) > 0.38f || LocalSlope2m(state.Terrain, bx, bz) > 0.38f) continue;
                if (CountTreesNearSegment(state, ax, az, bx, bz, 3.0f) > 0) continue;
                if (TryCreateClearRamp(
                        state, ax, az, bx, bz,
                        maxGrade: PreferredTrackedGrade,
                        halfWidths: RoadHalfWidths,
                        kind: "road-bypass",
                        reason: $"road-bypass bldg #{buildingId} ({ox:F1},{oz:F1})",
                        out ramp,
                        out _))
                {
                    var brush = SionCrossingCatalog.ToTerrainBrush(ramp);
                    if (!IsLinePassableWithCandidateRamp(state, brush, ax, az, bx, bz, MobilityKind.Wheeled)) continue;
                    // Avoid crossing under an elevated viaduct/bridge deck where streetY sits > 1.5m above terrain
                    float midX = 0.5f * (ax + bx);
                    float midZ = 0.5f * (az + bz);
                    float syMid = state.SionMap?.Streets.SampleStreetMaxY(midX, midZ) ?? float.NegativeInfinity;
                    float thMid = state.Terrain.SampleHeightWithAdditionalRamp(midX, midZ, in brush);
                    if (float.IsFinite(syMid) && syMid > thMid + 1.5f) continue;
                    int bypassNetSteep = EvaluateRampPavedRoadSteepDelta(state, pavedRoad1m, steepRoadMask1m: null, in brush, out int bypassNewlySteep, out _);
                    if (bypassNewlySteep > 4 && bypassNetSteep > 4) continue;
                    return true;
                }
            }

            ramp = default!;
            return false;
        }

        private static int GeneratePocketRampsRound(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> ramps,
            List<SionRejectedCrossing> rejected,
            HashSet<int> unconnectableSeeds,
            HashSet<(int P, int G)> triedRampKeys,
            int minPocketSize,
            int round,
            int maxNewlySteepRoadCells = 0,
            bool preferTrackedPreserving = true,
            bool requireTrackedPreserving = false,
            bool recordRejects = false)
        {
            var nav = state.Nav;
            var terrain = state.Terrain;
            int r = nav.GridRes;
            int n = nav.CellCount;

            var pockets = new Dictionary<int, List<int>>();
            var giantCells = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                if (!nav.IsCellPassable(i, MobilityKind.Wheeled)) continue;
                if (nav.IsInGiantComponent(i, MobilityKind.Wheeled))
                {
                    giantCells.Add(i);
                }
                else
                {
                    int compId = nav.GetComponentId(i, MobilityKind.Wheeled);
                    if (compId > 0)
                    {
                        if (!pockets.TryGetValue(compId, out var list))
                        {
                            list = new List<int>(16);
                            pockets[compId] = list;
                        }
                        list.Add(i);
                    }
                }
            }

            // Spatial bucket over giant cells (16 m buckets -> 192x192)
            const int bucketShift = 1;
            int bRes = (r + 1) >> bucketShift;
            var giantBuckets = new List<int>[bRes * bRes];
            foreach (int g in giantCells)
            {
                int bx = (g % r) >> bucketShift;
                int bz = (g / r) >> bucketShift;
                int bi = bz * bRes + bx;
                giantBuckets[bi] ??= new List<int>(4);
                giantBuckets[bi].Add(g);
            }

            var largePockets = pockets
                .Where(kv => kv.Value.Count >= minPocketSize)
                .OrderByDescending(kv => kv.Value.Count)
                .ThenBy(kv => kv.Key)
                .ToList();

            bool[]? curSteepRoad1m = largePockets.Count > 0 ? BuildSteepRoadMask1m(state, pavedRoad1m) : null;

            int addedThisRound = 0;
            foreach (var (compId, cells) in largePockets)
            {
                if (cells.All(unconnectableSeeds.Contains))
                {
                    continue;
                }

                float sumX = 0f, sumZ = 0f, maxY = float.NegativeInfinity;
                foreach (int c in cells)
                {
                    nav.CellToWorld(c, out float wx, out float wz);
                    sumX += wx;
                    sumZ += wz;
                    float y = terrain.SampleBaseHeight(wx, wz);
                    if (y > maxY) maxY = y;
                }
                float cx = sumX / cells.Count;
                float cz = sumZ / cells.Count;
                bool isCastleHill = IsCastleHillRegion(cx, cz, maxY);
                string kind = isCastleHill ? "c" : "b";

                var candidates = FindPocketToGiantCandidates(
                    state, nav, pavedRoad1m, curSteepRoad1m!, cells, giantBuckets, bRes, bucketShift, kind, compId, ramps, triedRampKeys,
                    maxNewlySteepRoadCells, preferTrackedPreserving, requireTrackedPreserving);

                if (candidates.Count == 0)
                {
                    if (recordRejects)
                    {
                        foreach (int c in cells) unconnectableSeeds.Add(c);
                        rejected.Add(new SionRejectedCrossing(
                            cx, cz, 0f, 8f, 3f, kind,
                            $"pocket-{compId} ({cells.Count} cells)",
                            "no-clear-occupancy-free-corridor-to-giant"));
                    }
                    continue;
                }

                var first = candidates[0];
                ramps.Add(first.Ramp);
                triedRampKeys.Add((first.PCell, first.GCell));
                addedThisRound++;

                if (minPocketSize >= 12)
                {
                    SionCrossingRamp? second = null;
                    (int P, int G) secondKey = default;
                    foreach (var c in candidates)
                    {
                        if (Distance2D(c.Ramp.X, c.Ramp.Z, first.Ramp.X, first.Ramp.Z) >= 120f)
                        {
                            second = c.Ramp;
                            secondKey = (c.PCell, c.GCell);
                            break;
                        }
                    }
                    if (second is null)
                    {
                        float bestDist = 24f;
                        foreach (var c in candidates)
                        {
                            float d = Distance2D(c.Ramp.X, c.Ramp.Z, first.Ramp.X, first.Ramp.Z);
                            if (d > bestDist)
                            {
                                bestDist = d;
                                second = c.Ramp;
                                secondKey = (c.PCell, c.GCell);
                            }
                        }
                    }
                    if (second is not null)
                    {
                        ramps.Add(second);
                        triedRampKeys.Add(secondKey);
                        addedThisRound++;
                    }

                    if (cells.Count >= 300)
                    {
                        var selected = new List<SionCrossingRamp> { first.Ramp };
                        if (second is not null) selected.Add(second);
                        foreach (var c in candidates)
                        {
                            if (selected.Count >= 4) break;
                            if (selected.All(s => Distance2D(c.Ramp.X, c.Ramp.Z, s.X, s.Z) >= 160f))
                            {
                                ramps.Add(c.Ramp);
                                triedRampKeys.Add((c.PCell, c.GCell));
                                selected.Add(c.Ramp);
                                addedThisRound++;
                            }
                        }
                    }
                }
            }

            return addedThisRound;
        }

        private static void AuditRemainingLargePocketsIntoRejected(
            MatchState state,
            List<SionRejectedCrossing> rejected)
        {
            var nav = state.Nav;
            var terrain = state.Terrain;
            var pockets = new Dictionary<int, List<int>>();
            for (int i = 0; i < nav.CellCount; i++)
            {
                if (!nav.IsCellPassable(i, MobilityKind.Wheeled) || nav.IsInGiantComponent(i, MobilityKind.Wheeled))
                {
                    continue;
                }
                int cid = nav.GetComponentId(i, MobilityKind.Wheeled);
                if (cid > 0)
                {
                    if (!pockets.TryGetValue(cid, out var list))
                    {
                        list = new List<int>(16);
                        pockets[cid] = list;
                    }
                    list.Add(i);
                }
            }

            foreach (var (cid, cells) in pockets.Where(kv => kv.Value.Count >= 12).OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key))
            {
                float sumX = 0f, sumZ = 0f, maxY = float.NegativeInfinity;
                foreach (int c in cells)
                {
                    nav.CellToWorld(c, out float wx, out float wz);
                    sumX += wx;
                    sumZ += wz;
                    float y = terrain.SampleBaseHeight(wx, wz);
                    if (y > maxY) maxY = y;
                }
                float cx = sumX / cells.Count;
                float cz = sumZ / cells.Count;
                bool alreadyRecorded = rejected.Any(r =>
                    (r.Kind == "b" || r.Kind == "c") &&
                    cells.Any(c =>
                    {
                        nav.CellToWorld(c, out float wx, out float wz);
                        return Distance2D(r.X, r.Z, wx, wz) <= 16f;
                    }));
                if (!alreadyRecorded)
                {
                    string kind = IsCastleHillRegion(cx, cz, maxY) ? "c" : "b";
                    rejected.Add(new SionRejectedCrossing(
                        MathF.Round(cx, 3),
                        MathF.Round(cz, 3),
                        0f, 8f, 3f, kind,
                        $"pocket-{cid} ({cells.Count} cells)",
                        "no-clear-occupancy-free-corridor-to-giant"));
                }
            }
        }

        private readonly record struct ScoredRamp(SionCrossingRamp Ramp, float Score, int PCell, int GCell);

        private static List<ScoredRamp> FindPocketToGiantCandidates(
            MatchState state,
            NavField nav,
            bool[] pavedRoad1m,
            bool[] curSteepRoad1m,
            List<int> pocketCells,
            List<int>[] giantBuckets,
            int bRes,
            int bucketShift,
            string kind,
            int compId,
            List<SionCrossingRamp> existingRamps,
            HashSet<(int P, int G)> triedRampKeys,
            int maxNewlySteepRoadCells,
            bool preferTrackedPreserving,
            bool requireTrackedPreserving)
        {
            int r = nav.GridRes;
            var terrain = state.Terrain;

            var sortedCells = new List<int>(pocketCells);
            sortedCells.Sort();
            int stride = Math.Max(1, sortedCells.Count / 140);

            var candidates = new List<ScoredRamp>(64);

            for (int pi = 0; pi < sortedCells.Count; pi += stride)
            {
                int pCell = sortedCells[pi];
                int px = pCell % r;
                int pz = pCell / r;
                nav.CellToWorld(pCell, out float wx0, out float wz0);
                float h0 = terrain.SampleBaseHeight(wx0, wz0);

                int pbx = px >> bucketShift;
                int pbz = pz >> bucketShift;
                const int searchBucketRad = 14; // up to ~224 m for tall hillsides/terraces

                int minBx = Math.Max(0, pbx - searchBucketRad);
                int maxBx = Math.Min(bRes - 1, pbx + searchBucketRad);
                int minBz = Math.Max(0, pbz - searchBucketRad);
                int maxBz = Math.Min(bRes - 1, pbz + searchBucketRad);

                float bestLocalScore = float.PositiveInfinity;
                SionCrossingRamp? bestLocalRamp = null;
                int bestGCell = -1;

                var nearbyGiant = new List<(float DistSq, int Cell)>(48);
                for (int bz = minBz; bz <= maxBz; bz++)
                {
                    for (int bx = minBx; bx <= maxBx; bx++)
                    {
                        var bucket = giantBuckets[bz * bRes + bx];
                        if (bucket is null) continue;
                        foreach (int gCell in bucket)
                        {
                            nav.CellToWorld(gCell, out float gx, out float gz);
                            float dx = gx - wx0;
                            float dz = gz - wz0;
                            float d2 = dx * dx + dz * dz;
                            if (d2 >= 60f && d2 <= 225f * 225f)
                            {
                                nearbyGiant.Add((d2, gCell));
                            }
                        }
                    }
                }
                nearbyGiant.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

                int tested = 0;
                foreach (var (d2, gCell) in nearbyGiant)
                {
                    if (tested >= 24) break;
                    if (triedRampKeys.Contains((pCell, gCell))) continue;
                    nav.CellToWorld(gCell, out float wx1, out float wz1);
                    float h1 = terrain.SampleBaseHeight(wx1, wz1);
                    float dist = MathF.Sqrt(d2);
                    float grade = MathF.Abs(h1 - h0) / dist;
                    if (grade > MaxRampGrade) continue;

                    // Avoid piling a new pocket ramp onto an already-emitted ramp corridor
                    if (OverlapsAnyExistingRampCorridor(existingRamps, wx0, wz0, wx1, wz1, pad: 2f)) continue;

                    tested++;
                    if (!TryCreateClearRamp(
                            state, wx0, wz0, wx1, wz1,
                            maxGrade: MaxRampGrade,
                            halfWidths: WideHalfWidths,
                            kind: kind,
                            reason: $"pocket-{compId} ({pocketCells.Count} cells) -> giant",
                            out var cand,
                            out _,
                            checkProfile: false))
                    {
                        continue;
                    }

                    // Verify 8 m NavField grid actually connects pCell to gCell with this ramp applied
                    // and check whether it preserves Tracked giant connectivity in the local box
                    var brush = SionCrossingCatalog.ToTerrainBrush(cand);
                    if (!DoesCandidateConnectNavCells(state, nav, brush, pCell, gCell, requireTrackedPreserving, out bool preservesTracked))
                    {
                        continue;
                    }

                    int treeHits = CountTreesNearSegment(state, wx0, wz0, wx1, wz1, MathF.Max(3.0f, MathF.Min(cand.HalfWidth * 0.65f, 4.5f)));
                    if (treeHits > 0)
                    {
                        continue;
                    }
                    int netSteep = EvaluateRampPavedRoadSteepDelta(state, pavedRoad1m, curSteepRoad1m, in brush, out int newlySteep, out _);
                    if (newlySteep > maxNewlySteepRoadCells && netSteep > maxNewlySteepRoadCells)
                    {
                        continue;
                    }
                    if (!HasDrivableRampProfile(state, in brush)
                        || !PreservesOverlappingExistingRamps(state, existingRamps, in brush))
                    {
                        continue;
                    }
                    float gradePenalty = grade <= PreferredTrackedGrade ? grade * 10f : 30f + grade * 40f;
                    float trackedBonus = (preferTrackedPreserving && !preservesTracked) ? 80f : 0f;
                    float steepPenalty = newlySteep * 80f;
                    float localScore = dist + gradePenalty + trackedBonus + steepPenalty + treeHits * 120f - cand.HalfWidth * 3f;
                    if (localScore < bestLocalScore)
                    {
                        bestLocalScore = localScore;
                        bestLocalRamp = cand;
                        bestGCell = gCell;
                    }
                }

                if (bestLocalRamp is not null && bestGCell >= 0)
                {
                    candidates.Add(new ScoredRamp(bestLocalRamp, bestLocalScore, pCell, bestGCell));
                }
            }

            candidates.Sort((a, b) =>
            {
                int cmp = a.Score.CompareTo(b.Score);
                if (cmp != 0) return cmp;
                cmp = a.Ramp.X.CompareTo(b.Ramp.X);
                return cmp != 0 ? cmp : a.Ramp.Z.CompareTo(b.Ramp.Z);
            });
            return candidates;
        }

        private static bool DoesCandidateConnectNavCells(
            MatchState state,
            NavField nav,
            in TerrainBrush rampBrush,
            int startCell,
            int goalCell,
            bool requireTrackedPreserving,
            out bool preservesTracked)
        {
            preservesTracked = true;
            int r = nav.GridRes;
            int sx = startCell % r;
            int sz = startCell / r;
            int gx = goalCell % r;
            int gz = goalCell / r;

            int minX = Math.Max(0, Math.Min(sx, gx) - 3);
            int maxX = Math.Min(r - 1, Math.Max(sx, gx) + 3);
            int minZ = Math.Max(0, Math.Min(sz, gz) - 3);
            int maxZ = Math.Min(r - 1, Math.Max(sz, gz) + 3);
            int w = maxX - minX + 1;
            int h = maxZ - minZ + 1;
            if (w * h > 2500) return false;

            var visited = new bool[w * h];
            var q = new Queue<int>(64);
            int startLocal = (sz - minZ) * w + (sx - minX);
            visited[startLocal] = true;
            q.Enqueue(startCell);

            float maxRise = GroundTraversal.ClimbRise2m(MobilityKind.Wheeled);
            float maxGrade = GroundTraversal.MaxGrade(MobilityKind.Wheeled);
            bool connected = false;

            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                if (cur == goalCell)
                {
                    connected = true;
                    break;
                }

                int cx = cur % r;
                int cz = cur / r;
                nav.CellToWorld(cur, out float wx0, out float wz0);

                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if (nx < minX || nx > maxX || nz < minZ || nz > maxZ) continue;
                    int nLocal = (nz - minZ) * w + (nx - minX);
                    if (visited[nLocal]) continue;

                    int nb = nz * r + nx;
                    if (!nav.IsCellPassable(nb, MobilityKind.Wheeled)) continue;

                    nav.CellToWorld(nb, out float wx1, out float wz1);
                    if (IsSegmentPassableWithRamp(state.Terrain, in rampBrush, wx0, wz0, wx1, wz1, maxRise, maxGrade))
                    {
                        visited[nLocal] = true;
                        q.Enqueue(nb);
                    }
                }
            }

            if (!connected) return false;

            if (!PreservesGiantInBox(state, nav, in rampBrush, goalCell, MobilityKind.Wheeled, minX, maxX, minZ, maxZ, w, h))
            {
                return false;
            }

            if (nav.IsInGiantComponent(goalCell, MobilityKind.Tracked))
            {
                preservesTracked = PreservesGiantInBox(state, nav, in rampBrush, goalCell, MobilityKind.Tracked, minX, maxX, minZ, maxZ, w, h);
                if (requireTrackedPreserving && !preservesTracked)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool PreservesGiantInBox(
            MatchState state,
            NavField nav,
            in TerrainBrush rampBrush,
            int goalCell,
            MobilityKind mob,
            int minX, int maxX, int minZ, int maxZ, int w, int h)
        {
            if (!nav.IsInGiantComponent(goalCell, mob)) return true;

            int r = nav.GridRes;
            int gx = goalCell % r;
            int gz = goalCell / r;
            int goalLocal = (gz - minZ) * w + (gx - minX);
            var beforeReach = new bool[w * h];
            var afterReach = new bool[w * h];
            var q = new Queue<int>(64);

            beforeReach[goalLocal] = true;
            q.Enqueue(goalCell);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                int cx = cur % r;
                int cz = cur / r;
                for (int d = 0; d < 8; d++)
                {
                    if (!nav.IsEdgePassable(cur, d, mob)) continue;
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if (nx < minX || nx > maxX || nz < minZ || nz > maxZ) continue;
                    int nLocal = (nz - minZ) * w + (nx - minX);
                    if (beforeReach[nLocal]) continue;
                    int nb = nz * r + nx;
                    if (!nav.IsInGiantComponent(nb, mob)) continue;
                    beforeReach[nLocal] = true;
                    q.Enqueue(nb);
                }
            }

            float maxRise = GroundTraversal.ClimbRise2m(mob);
            float maxGrade = GroundTraversal.MaxGrade(mob);
            afterReach[goalLocal] = true;
            q.Enqueue(goalCell);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                int cx = cur % r;
                int cz = cur / r;
                nav.CellToWorld(cur, out float wx0, out float wz0);
                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if (nx < minX || nx > maxX || nz < minZ || nz > maxZ) continue;
                    int nLocal = (nz - minZ) * w + (nx - minX);
                    if (afterReach[nLocal]) continue;
                    int nb = nz * r + nx;
                    if (!nav.IsCellPassable(nb, mob)) continue;
                    nav.CellToWorld(nb, out float wx1, out float wz1);
                    if (IsSegmentPassableWithRamp(state.Terrain, in rampBrush, wx0, wz0, wx1, wz1, maxRise, maxGrade))
                    {
                        afterReach[nLocal] = true;
                        q.Enqueue(nb);
                    }
                }
            }

            for (int i = 0; i < w * h; i++)
            {
                if (beforeReach[i] && !afterReach[i]) return false;
            }
            return true;
        }

        private static bool IsLinePassableWithCandidateRamp(
            MatchState state,
            in TerrainBrush rampBrush,
            float ax,
            float az,
            float bx,
            float bz,
            MobilityKind mobility)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist < 1e-3f) return true;
            float maxRise = GroundTraversal.ClimbRise2m(mobility);
            float maxGrade = GroundTraversal.MaxGrade(mobility);
            return IsSegmentPassableWithRamp(state.Terrain, in rampBrush, ax, az, bx, bz, maxRise, maxGrade);
        }

        private static bool IsSegmentPassableWithRamp(
            TerrainField terrain,
            in TerrainBrush rampBrush,
            float x0,
            float z0,
            float x1,
            float z1,
            float maxRiseLimit,
            float maxGradeLimit)
        {
            if (x0 > x1 || (x0 == x1 && z0 > z1))
            {
                (x0, x1) = (x1, x0);
                (z0, z1) = (z1, z0);
            }

            float dx = x1 - x0;
            float dz = z1 - z0;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= 1e-4f) return true;

            int steps = Math.Max(1, (int)MathF.Ceiling(dist * (1f / GroundTraversal.StepSampleIntervalMeters)));
            float step = dist / steps;
            int windowSteps = Math.Min(steps, Math.Max(1, (int)MathF.Round(GroundTraversal.StepWindowMeters / step)));
            int bufSize = windowSteps + 1;
            Span<float> ring = bufSize <= 32 ? stackalloc float[bufSize] : new float[bufSize];

            float h0 = terrain.SampleHeightWithAdditionalRamp(x0, z0, in rampBrush);
            float hLast = terrain.SampleHeightWithAdditionalRamp(x1, z1, in rampBrush);
            ring[0] = h0;

            float invSteps = 1f / steps;
            float maxRise = 0f;
            for (int s = 1; s <= steps; s++)
            {
                float hs = s == steps
                    ? hLast
                    : terrain.SampleHeightWithAdditionalRamp(x0 + dx * (s * invSteps), z0 + dz * (s * invSteps), in rampBrush);
                ring[s % bufSize] = hs;
                int prevS = Math.Max(0, s - windowSteps);
                float hPrev = ring[prevS % bufSize];
                float rise = MathF.Abs(hs - hPrev);
                if (rise > maxRise) maxRise = rise;
            }

            float overallGrade = MathF.Abs(hLast - h0) / dist;
            return maxRise <= maxRiseLimit && overallGrade <= maxGradeLimit;
        }

        private static int GenerateDitchAndTrapExits(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> ramps,
            List<SionRejectedCrossing> rejected,
            bool recordRejects)
        {
            var nav = state.Nav;
            var occ = state.Occupancy;
            var terrain = state.Terrain;
            int r = nav.GridRes;
            int n = nav.CellCount;

            bool[] trapMask = MapAuditCommand.DetectOneWayTraps(state, nav, occ, MobilityKind.Wheeled, out _);
            bool[] curSteepRoad1m = BuildSteepRoadMask1m(state, pavedRoad1m);

            int added = 0;
            var handled = new bool[n];
            for (int start = 0; start < n; start++)
            {
                if (!trapMask[start] || handled[start]) continue;

                var basin = new List<int>(8);
                var q = new Queue<int>(8);
                handled[start] = true;
                q.Enqueue(start);
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    basin.Add(cur);
                    int cx = cur % r;
                    int cz = cur / r;
                    for (int d = 0; d < 8; d++)
                    {
                        int nx = cx + Dx8[d];
                        int nz = cz + Dz8[d];
                        if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;
                        int nb = nz * r + nx;
                        if (trapMask[nb] && !handled[nb])
                        {
                            handled[nb] = true;
                            q.Enqueue(nb);
                        }
                    }
                }

                if (TryConnectSmallBasinToGiant(state, nav, terrain, pavedRoad1m, curSteepRoad1m, basin, "ditch-exit", out var ramp))
                {
                    ramps.Add(ramp);
                    added++;
                }
                else if (recordRejects)
                {
                    nav.CellToWorld(basin[0], out float bx, out float bz);
                    rejected.Add(new SionRejectedCrossing(
                        bx, bz, 0f, 8f, 3f, "b",
                        $"ditch-exit ({basin.Count} cells)",
                        "no-clear-exit-to-giant"));
                }
            }
            return added;
        }

        private static bool TryConnectSmallBasinToGiant(
            MatchState state,
            NavField nav,
            TerrainField terrain,
            bool[] pavedRoad1m,
            bool[] curSteepRoad1m,
            List<int> basinCells,
            string tag,
            out SionCrossingRamp ramp)
        {
            int r = nav.GridRes;
            SionCrossingRamp? best = null;
            float bestScore = float.PositiveInfinity;

            foreach (int c in basinCells)
            {
                int cx = c % r;
                int cz = c / r;
                nav.CellToWorld(c, out float wx0, out float wz0);
                float h0 = terrain.SampleBaseHeight(wx0, wz0);

                for (int dz = -12; dz <= 12; dz++)
                {
                    int nz = cz + dz;
                    if ((uint)nz >= (uint)r) continue;
                    for (int dx = -12; dx <= 12; dx++)
                    {
                        int nx = cx + dx;
                        if ((uint)nx >= (uint)r) continue;
                        int gCell = nz * r + nx;
                        if (!nav.IsInGiantComponent(gCell, MobilityKind.Wheeled)) continue;

                        nav.CellToWorld(gCell, out float wx1, out float wz1);
                        float dist = Distance2D(wx0, wz0, wx1, wz1);
                        if (dist < 7f || dist > 96f) continue;

                        float h1 = terrain.SampleBaseHeight(wx1, wz1);
                        float grade = MathF.Abs(h1 - h0) / dist;
                        if (grade > MaxRampGrade) continue;

                        if (!TryCreateClearRamp(
                                state, wx0, wz0, wx1, wz1,
                                maxGrade: MaxRampGrade,
                                halfWidths: WideHalfWidths,
                                kind: "b",
                                reason: $"{tag} ({wx0:F1},{wz0:F1})",
                                out var cand,
                                out _,
                                checkProfile: false))
                        {
                            continue;
                        }

                        var brush = SionCrossingCatalog.ToTerrainBrush(cand);
                        if (!DoesCandidateConnectNavCells(state, nav, brush, c, gCell, requireTrackedPreserving: false, out _))
                        {
                            continue;
                        }
                        int netSteep = EvaluateRampPavedRoadSteepDelta(state, pavedRoad1m, curSteepRoad1m, in brush, out int newlySteep, out _);
                        if (newlySteep > 0 && netSteep > 0)
                        {
                            continue;
                        }

                        float score = dist + grade * 25f - cand.HalfWidth * 2f;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            best = cand;
                        }
                    }
                }
            }

            if (best is not null)
            {
                ramp = best;
                return true;
            }
            ramp = default!;
            return false;
        }

        private static void GenerateLongWallCrossings(
            MatchState state,
            bool[] pavedRoad1m,
            List<SionCrossingRamp> ramps)
        {
            var nav = state.Nav;
            var terrain = state.Terrain;
            bool[] curSteepRoad1m = BuildSteepRoadMask1m(state, pavedRoad1m);
            int r = nav.GridRes;
            int n = nav.CellCount;

            var wallPairs = new Dictionary<int, int>();
            var visited = new int[n];
            int stamp = 1;
            var bfsQ = new Queue<(int Cell, int Depth)>(256);

            for (int c = 0; c < n; c++)
            {
                if (!nav.IsInGiantComponent(c, MobilityKind.Wheeled)) continue;
                int cx = c % r;
                int cz = c / r;

                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + Dx8[d];
                    int nz = cz + Dz8[d];
                    if ((uint)nx >= (uint)r || (uint)nz >= (uint)r) continue;
                    int nb = nz * r + nx;
                    if (nb <= c) continue;
                    if (!nav.IsInGiantComponent(nb, MobilityKind.Wheeled)) continue;
                    if (nav.IsEdgePassable(c, d, MobilityKind.Wheeled)) continue;

                    if (!IsReachableWithinHops(nav, c, nb, maxHops: 18, visited, ref stamp, bfsQ))
                    {
                        wallPairs.TryAdd(c, nb);
                        break;
                    }
                }
            }

            var seen = new HashSet<int>();
            var wallClusters = new List<List<int>>();
            var q = new Queue<int>(64);
            foreach (int start in wallPairs.Keys.OrderBy(k => k))
            {
                if (!seen.Add(start)) continue;
                var cluster = new List<int>(16);
                q.Enqueue(start);
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    cluster.Add(cur);
                    int cx = cur % r;
                    int cz = cur / r;
                    for (int dz = -2; dz <= 2; dz++)
                    {
                        int nz = cz + dz;
                        if ((uint)nz >= (uint)r) continue;
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int nx = cx + dx;
                            if ((uint)nx >= (uint)r) continue;
                            int nb = nz * r + nx;
                            if (wallPairs.ContainsKey(nb) && seen.Add(nb))
                            {
                                q.Enqueue(nb);
                            }
                        }
                    }
                }
                if (cluster.Count >= 8)
                {
                    wallClusters.Add(cluster);
                }
            }

            foreach (var cluster in wallClusters.OrderByDescending(c => c.Count))
            {
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
                foreach (int c in cluster)
                {
                    nav.CellToWorld(c, out float wx, out float wz);
                    if (wx < minX) minX = wx;
                    if (wx > maxX) maxX = wx;
                    if (wz < minZ) minZ = wz;
                    if (wz > maxZ) maxZ = wz;
                }
                float span = MathF.Sqrt((maxX - minX) * (maxX - minX) + (maxZ - minZ) * (maxZ - minZ));
                if (span <= 60f) continue;

                bool sortByX = (maxX - minX) >= (maxZ - minZ);
                cluster.Sort((a, b) =>
                {
                    nav.CellToWorld(a, out float ax, out float az);
                    nav.CellToWorld(b, out float bx, out float bz);
                    return sortByX ? ax.CompareTo(bx) : az.CompareTo(bz);
                });

                var placedForWall = new List<SionCrossingRamp>();
                foreach (int c in cluster)
                {
                    if (!wallPairs.TryGetValue(c, out int nb)) continue;
                    nav.CellToWorld(c, out float ax, out float az);
                    nav.CellToWorld(nb, out float bx, out float bz);

                    if (placedForWall.Any(p => Distance2D(p.X, p.Z, ax, az) < 200f)) continue;
                    if (ramps.Any(p => Distance2D(p.X, p.Z, 0.5f * (ax + bx), 0.5f * (az + bz)) < 80f)) continue;

                    float dx = bx - ax;
                    float dz = bz - az;
                    float baseDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (baseDist < 1e-3f) continue;
                    float ux = dx / baseDist;
                    float uz = dz / baseDist;

                    foreach (int ext in new[] { 0, 8, 16, 24, 32 })
                    {
                        float eax = ax - ext * ux;
                        float eaz = az - ext * uz;
                        float ebx = bx + ext * ux;
                        float ebz = bz + ext * uz;
                        float hA = terrain.SampleBaseHeight(eax, eaz);
                        float hB = terrain.SampleBaseHeight(ebx, ebz);
                        float len = Distance2D(eax, eaz, ebx, ebz);
                        if (MathF.Abs(hB - hA) / len > MaxRampGrade) continue;

                        if (TryCreateClearRamp(
                                state, eax, eaz, ebx, ebz,
                                maxGrade: MaxRampGrade,
                                halfWidths: WideHalfWidths,
                                kind: "b",
                                reason: $"one-way-wall-crossing span={span:F0}m",
                                out var cand,
                                out _,
                                checkProfile: false))
                        {
                            var brush = SionCrossingCatalog.ToTerrainBrush(cand);
                            if (DoesCandidateConnectNavCells(state, nav, brush, c, nb, requireTrackedPreserving: true, out _))
                            {
                                int netSteep = EvaluateRampPavedRoadSteepDelta(state, pavedRoad1m, curSteepRoad1m, in brush, out int newlySteep, out _);
                                if (newlySteep == 0 || netSteep <= 0)
                                {
                                    ramps.Add(cand);
                                    placedForWall.Add(cand);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        private static bool IsReachableWithinHops(
            NavField nav,
            int start,
            int goal,
            int maxHops,
            int[] visited,
            ref int stamp,
            Queue<(int Cell, int Depth)> q)
        {
            stamp++;
            if (stamp == int.MaxValue - 1)
            {
                Array.Clear(visited);
                stamp = 1;
            }

            q.Clear();
            visited[start] = stamp;
            q.Enqueue((start, 0));
            int r = nav.GridRes;

            while (q.Count > 0)
            {
                var (cur, depth) = q.Dequeue();
                if (cur == goal) return true;
                if (depth >= maxHops) continue;

                int cx = cur % r;
                int cz = cur / r;
                for (int d = 0; d < 8; d++)
                {
                    if (!nav.IsEdgePassable(cur, d, MobilityKind.Wheeled)) continue;
                    int nb = (cz + Dz8[d]) * r + (cx + Dx8[d]);
                    if (visited[nb] == stamp) continue;
                    visited[nb] = stamp;
                    q.Enqueue((nb, depth + 1));
                }
            }
            return false;
        }

        private static bool TryCreateClearRamp(
            MatchState state,
            float ax,
            float az,
            float bx,
            float bz,
            float maxGrade,
            float[] halfWidths,
            string kind,
            string reason,
            out SionCrossingRamp ramp,
            out string? rejectReason,
            bool checkProfile = true)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 4f || len > 80f)
            {
                ramp = default!;
                rejectReason = len < 4f ? "too-short" : "too-long";
                return false;
            }

            float hA = state.Terrain.SampleBaseHeight(ax, az);
            float hB = state.Terrain.SampleBaseHeight(bx, bz);
            float grade = MathF.Abs(hB - hA) / len;
            if (grade > maxGrade || grade * 2f > GroundTraversal.ClimbRise2m(MobilityKind.Wheeled) - 0.05f)
            {
                ramp = default!;
                rejectReason = "grade-exceeds-limit";
                return false;
            }

            float cx = 0.5f * (ax + bx);
            float cz = 0.5f * (az + bz);
            float halfLen = 0.5f * len;
            float yawRad = MathF.Atan2(dz, dx);

            if (LocalSlope2m(state.Terrain, ax, az) > 0.52f || LocalSlope2m(state.Terrain, bx, bz) > 0.52f)
            {
                ramp = default!;
                rejectReason = "steep-endpoint";
                return false;
            }

            bool sawTree = false;
            bool sawOcc = false;
            bool sawProfile = false;
            foreach (float hw in halfWidths)
            {
                float treeRadius = MathF.Max(3.0f, MathF.Min(hw * 0.65f, 4.5f));
                if (CountTreesNearSegment(state, ax, az, bx, bz, treeRadius) > 0)
                {
                    sawTree = true;
                    continue;
                }
                if (!IsRampClearOfBuildingsAndOccupancy(state, cx, cz, yawRad, halfLen, hw))
                {
                    sawOcc = true;
                    continue;
                }
                var cand = new SionCrossingRamp(
                    X: MathF.Round(cx, 3),
                    Z: MathF.Round(cz, 3),
                    YawRad: MathF.Round(yawRad, 5),
                    HalfLen: MathF.Round(halfLen, 3),
                    HalfWidth: hw,
                    Kind: kind,
                    Reason: reason);
                var brush = SionCrossingCatalog.ToTerrainBrush(cand);
                if (checkProfile && !HasDrivableRampProfile(state, in brush))
                {
                    sawProfile = true;
                    continue;
                }
                ramp = cand;
                rejectReason = null;
                return true;
            }

            ramp = default!;
            rejectReason = sawProfile
                ? "non-drivable-profile"
                : (sawTree && !sawOcc ? "touches-tree-trunk" : "touches-occupancy-or-building");
            return false;
        }

        private static bool HasDrivableRampProfile(MatchState state, in TerrainBrush brush)
        {
            return HasDrivableRampProfileCore(state, in brush, hasExtra: false, default);
        }

        private static bool PreservesOverlappingExistingRamps(
            MatchState state,
            List<SionCrossingRamp> existingRamps,
            in TerrainBrush extraBrush)
        {
            for (int i = 0; i < existingRamps.Count; i++)
            {
                var ex = existingRamps[i];
                if (ex.Kind is not ("c" or "b"))
                {
                    continue;
                }
                float dx = ex.X - extraBrush.X;
                float dz = ex.Z - extraBrush.Z;
                float reach = ex.HalfLen + extraBrush.RadiusX + ex.HalfWidth + extraBrush.RadiusZ + 2f;
                if (dx * dx + dz * dz > reach * reach)
                {
                    continue;
                }
                var exBrush = SionCrossingCatalog.ToTerrainBrush(ex);
                if (!HasDrivableRampProfileCore(state, in exBrush, hasExtra: true, in extraBrush))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasDrivableRampProfileCore(
            MatchState state,
            in TerrainBrush target,
            bool hasExtra,
            in TerrainBrush extra)
        {
            var terrain = state.Terrain;
            var streets = state.SionMap?.Streets;
            float cosR = MathF.Cos(target.RotationRad);
            float sinR = MathF.Sin(target.RotationRad);
            float len = 2f * target.RadiusX;
            int steps = Math.Max(4, (int)MathF.Ceiling(len / 2.5f));
            float ds = len / steps;

            float prevC = 0f;
            for (int k = 0; k <= steps; k++)
            {
                float s = -target.RadiusX + k * ds;
                float cx = target.X + s * cosR;
                float cz = target.Z + s * sinR;
                float hc = hasExtra
                    ? terrain.SampleHeightWithAdditionalRamp(cx, cz, in extra)
                    : terrain.SampleHeightWithAdditionalRamp(cx, cz, in target);

                // Reject ramps grading underneath elevated bridge/viaduct decks (e.g. road-grade under bridge collision mesh)
                if (!hasExtra && streets is not null)
                {
                    float sy = streets.SampleStreetMaxY(cx, cz);
                    if (float.IsFinite(sy) && sy > hc + 1.2f && sy < hc + 8.0f)
                    {
                        return false;
                    }
                }

                if (k > 0 && MathF.Abs(hc - prevC) / ds > 0.60f)
                {
                    return false;
                }

                prevC = hc;
            }
            return true;
        }

        public static bool IsRampClearOfBuildingsAndOccupancy(
            MatchState state,
            float cx,
            float cz,
            float yawRad,
            float halfLen,
            float halfWidth)
        {
            var occ = state.Occupancy;
            var city = state.SionCity;
            float half = state.Terrain.MapHalfExtent;
            int occRes = occ.GridRes;
            float bound = half - GroundTraversal.ObstaclePadMeters;
            float cosR = MathF.Cos(yawRad);
            float sinR = MathF.Sin(yawRad);

            // Both endpoints + midpoint must satisfy 2m GroundTraversal.IsOpen and IsSolidBuildingAtXz(..., 2m)
            foreach (float sx in new[] { -halfLen, 0f, halfLen })
            {
                float px = cx + sx * cosR;
                float pz = cz + sx * sinR;
                if (!GroundTraversal.IsOpen(state, px, pz))
                {
                    return false;
                }
                if (city is not null && city.IsSolidBuildingAtXz(px, pz, 2.5f))
                {
                    return false;
                }
            }

            // Fast coarse 0.5m pass before full 0.25m + 1m-cell rasterization
            float maxLx = halfLen + halfWidth + 0.05f;
            float maxLz = halfWidth + 0.05f;
            for (float lx = -maxLx; lx <= maxLx + 0.01f; lx += 0.5f)
            {
                float clampedLx = Math.Clamp(lx, -maxLx, maxLx);
                float endGap = MathF.Max(0f, MathF.Abs(clampedLx) - halfLen);
                for (float lz = -maxLz; lz <= maxLz + 0.01f; lz += 0.5f)
                {
                    float clampedLz = Math.Clamp(lz, -maxLz, maxLz);
                    float distCap = MathF.Sqrt(endGap * endGap + clampedLz * clampedLz);
                    if (distCap > halfWidth + 0.05f) continue;

                    float wx = cx + clampedLx * cosR - clampedLz * sinR;
                    float wz = cz + clampedLx * sinR + clampedLz * cosR;
                    if (MathF.Abs(wx) > bound || MathF.Abs(wz) > bound) return false;
                    if (occ.IsBlocked(wx, wz, 0f) || occ.IsBuildingInterior(wx, wz)) return false;
                    if (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0.25f)) return false;
                }
            }

            // Full 0.25m 2m-radius endpoint disks (matches GroundTraversal circular 2m pad without grid misses)
            foreach (float sx in new[] { -halfLen, halfLen })
            {
                float ex = cx + sx * cosR;
                float ez = cz + sx * sinR;
                for (float dx = -2.0f; dx <= 2.001f; dx += 0.25f)
                {
                    for (float dz = -2.0f; dz <= 2.001f; dz += 0.25f)
                    {
                        if (dx * dx + dz * dz > 4.001f) continue;
                        float wx = ex + dx;
                        float wz = ez + dz;
                        if (MathF.Abs(wx) > half - 0.5f || MathF.Abs(wz) > half - 0.5f) return false;
                        if (occ.IsBlocked(wx, wz, 0f) || occ.IsBuildingInterior(wx, wz)) return false;
                        if (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0f)) return false;
                    }
                }
            }

            // Full 0.25m rotated capsule lattice (d < 1.0 + safety epsilon)
            for (float lx = -maxLx; lx <= maxLx + 0.005f; lx += 0.25f)
            {
                float clampedLx = Math.Clamp(lx, -maxLx, maxLx);
                float endGap = MathF.Max(0f, MathF.Abs(clampedLx) - halfLen);
                for (float lz = -maxLz; lz <= maxLz + 0.005f; lz += 0.25f)
                {
                    float clampedLz = Math.Clamp(lz, -maxLz, maxLz);
                    float distCap = MathF.Sqrt(endGap * endGap + clampedLz * clampedLz);
                    if (distCap > halfWidth + 0.05f) continue;

                    float wx = cx + clampedLx * cosR - clampedLz * sinR;
                    float wz = cz + clampedLx * sinR + clampedLz * cosR;
                    if (MathF.Abs(wx) > bound || MathF.Abs(wz) > bound) return false;
                    if (occ.IsBlocked(wx, wz, 0f) || occ.IsBuildingInterior(wx, wz)) return false;
                    if (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0.25f)) return false;
                }
            }

            // Every 1m StaticOccupancy cell whose square [gx,gx+1]x[gz,gz+1] intersects the capsule (d < 1.0)
            float extX = MathF.Abs(cosR) * halfLen + halfWidth + 1.0f;
            float extZ = MathF.Abs(sinR) * halfLen + halfWidth + 1.0f;
            int minGx = Math.Clamp((int)MathF.Floor(cx - extX + half), 0, occRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(cx + extX + half), 0, occRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(cz - extZ + half), 0, occRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(cz + extZ + half), 0, occRes - 1);
            float hwSq = halfWidth * halfWidth;

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -half + gz + 0.5f;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -half + gx + 0.5f;
                    // Test center + cell corners against capsule; a convex 1m square intersecting capsule d < 1
                    // either contains a segment sample (already covered at 0.25m) or has a corner or center inside d < 1.0.
                    float dxC = wx - cx;
                    float dzC = wz - cz;
                    float lxC = dxC * cosR + dzC * sinR;
                    float lzC = -dxC * sinR + dzC * cosR;
                    float egC = MathF.Max(0f, MathF.Abs(lxC) - halfLen);
                    bool touches = egC * egC + lzC * lzC < hwSq;
                    if (!touches && egC * egC + lzC * lzC <= (halfWidth + 0.72f) * (halfWidth + 0.72f))
                    {
                        for (int ci = 0; ci < 4 && !touches; ci++)
                        {
                            float sx = wx + ((ci & 1) == 0 ? -0.5f : 0.5f);
                            float sz = wz + ((ci & 2) == 0 ? -0.5f : 0.5f);
                            float dx = sx - cx;
                            float dz = sz - cz;
                            float lx = dx * cosR + dz * sinR;
                            float lz = -dx * sinR + dz * cosR;
                            float eg = MathF.Max(0f, MathF.Abs(lx) - halfLen);
                            touches = eg * eg + lz * lz < hwSq;
                        }
                    }
                    if (!touches) continue;

                    if (occ.IsBlocked(wx, wz, 0f) || occ.IsBuildingInterior(wx, wz)) return false;
                    if (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0f)) return false;
                }
            }

            return true;
        }

        private static bool[] BuildSteepRoadMask1m(MatchState state, bool[] pavedRoad1m)
        {
            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            var occ = state.Occupancy;
            var city = state.SionCity;
            float wheeledMax = GroundTraversal.MaxGrade(MobilityKind.Wheeled);
            bool[] steep1m = new bool[occRes * occRes];

            for (int gz = 0; gz < occRes; gz++)
            {
                float wz = -half + gz + 0.5f;
                int row = gz * occRes;
                for (int gx = 0; gx < occRes; gx++)
                {
                    int idx = row + gx;
                    if (!pavedRoad1m[idx]) continue;
                    float wx = -half + gx + 0.5f;
                    if (occ.IsBuildingInterior(wx, wz) || (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0f)))
                    {
                        continue;
                    }
                    if (ComputePavedSlopeBefore(state.Terrain, wx, wz) > wheeledMax)
                    {
                        steep1m[idx] = true;
                    }
                }
            }
            return steep1m;
        }

        private static int EvaluateRampPavedRoadSteepDelta(
            MatchState state,
            bool[] pavedRoad1m,
            bool[]? steepRoadMask1m,
            in TerrainBrush rampBrush,
            out int newlySteep,
            out int newlyCleared)
        {
            newlySteep = 0;
            newlyCleared = 0;

            float half = state.Terrain.MapHalfExtent;
            int occRes = state.Occupancy.GridRes;
            var occ = state.Occupancy;
            var city = state.SionCity;
            var terrain = state.Terrain;
            float wheeledMax = GroundTraversal.MaxGrade(MobilityKind.Wheeled);

            float cosR = MathF.Cos(rampBrush.RotationRad);
            float sinR = MathF.Sin(rampBrush.RotationRad);
            float halfLen = MathF.Max(0.1f, rampBrush.RadiusX);
            float affectRad = rampBrush.RadiusZ + 4.5f;
            float affectRadSq = affectRad * affectRad;

            float extent = rampBrush.RadiusX + rampBrush.RadiusZ + 5.5f;
            int minGx = Math.Clamp((int)MathF.Floor(rampBrush.X - extent + half), 0, occRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(rampBrush.X + extent + half), 0, occRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(rampBrush.Z - extent + half), 0, occRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(rampBrush.Z + extent + half), 0, occRes - 1);

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                int row = gz * occRes;
                float wz = -half + gz + 0.5f;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    int idx = row + gx;
                    if (!pavedRoad1m[idx]) continue;

                    float wx = -half + gx + 0.5f;
                    float dx = wx - rampBrush.X;
                    float dz = wz - rampBrush.Z;
                    float lx = dx * cosR + dz * sinR;
                    float lz = -dx * sinR + dz * cosR;
                    float eg = MathF.Max(0f, MathF.Abs(lx) - halfLen);
                    if (eg * eg + lz * lz > affectRadSq) continue;

                    if (occ.IsBuildingInterior(wx, wz) || (city is not null && city.IsSolidBuildingAtXz(wx, wz, 0f)))
                    {
                        continue;
                    }

                    bool steepBefore = steepRoadMask1m is not null
                        ? steepRoadMask1m[idx]
                        : ComputePavedSlopeBefore(terrain, wx, wz) > wheeledMax;
                    bool steepAfter = ComputePavedSlopeAfter(terrain, in rampBrush, wx, wz) > wheeledMax;
                    if (!steepBefore && steepAfter) newlySteep++;
                    else if (steepBefore && !steepAfter) newlyCleared++;
                }
            }

            return newlySteep - newlyCleared;
        }

        private static float ComputePavedSlopeBefore(TerrainField terrain, float wx, float wz)
        {
            float dhx = (terrain.SampleHeight(wx + 1f, wz) - terrain.SampleHeight(wx - 1f, wz)) * 0.5f;
            float dhz = (terrain.SampleHeight(wx, wz + 1f) - terrain.SampleHeight(wx, wz - 1f)) * 0.5f;
            float slope2m = MathF.Sqrt(dhx * dhx + dhz * dhz);
            float rx8 = (terrain.SampleHeight(wx + 4f, wz) - terrain.SampleHeight(wx - 4f, wz)) * 0.125f;
            float rz8 = (terrain.SampleHeight(wx, wz + 4f) - terrain.SampleHeight(wx, wz - 4f)) * 0.125f;
            return MathF.Max(slope2m, MathF.Sqrt(rx8 * rx8 + rz8 * rz8));
        }

        private static float ComputePavedSlopeAfter(TerrainField terrain, in TerrainBrush rampBrush, float wx, float wz)
        {
            float dhx = (terrain.SampleHeightWithAdditionalRamp(wx + 1f, wz, in rampBrush) - terrain.SampleHeightWithAdditionalRamp(wx - 1f, wz, in rampBrush)) * 0.5f;
            float dhz = (terrain.SampleHeightWithAdditionalRamp(wx, wz + 1f, in rampBrush) - terrain.SampleHeightWithAdditionalRamp(wx, wz - 1f, in rampBrush)) * 0.5f;
            float slope2m = MathF.Sqrt(dhx * dhx + dhz * dhz);
            float rx8 = (terrain.SampleHeightWithAdditionalRamp(wx + 4f, wz, in rampBrush) - terrain.SampleHeightWithAdditionalRamp(wx - 4f, wz, in rampBrush)) * 0.125f;
            float rz8 = (terrain.SampleHeightWithAdditionalRamp(wx, wz + 4f, in rampBrush) - terrain.SampleHeightWithAdditionalRamp(wx, wz - 4f, in rampBrush)) * 0.125f;
            return MathF.Max(slope2m, MathF.Sqrt(rx8 * rx8 + rz8 * rz8));
        }

        private static bool IsCastleHillRegion(float cx, float cz, float maxY)
        {
            float dValere = Distance2D(cx, cz, 113f, -211f);
            float dTourbillon = Distance2D(cx, cz, 330f, -510f);
            return dValere <= 220f || dTourbillon <= 260f || (maxY >= 80f && cx >= 20f && cx <= 600f && cz >= -680f && cz <= -80f);
        }

        private static void ComputeRoadTangent(
            TerrainField terrain,
            bool[] pavedRoad1m,
            float half,
            int occRes,
            float sx,
            float sz,
            out float tx,
            out float tz)
        {
            int cx = Math.Clamp((int)MathF.Floor(sx + half), 0, occRes - 1);
            int cz = Math.Clamp((int)MathF.Floor(sz + half), 0, occRes - 1);
            const int win = 10;
            double sumX = 0, sumZ = 0;
            int cnt = 0;

            for (int dz = -win; dz <= win; dz++)
            {
                int gz = cz + dz;
                if ((uint)gz >= (uint)occRes) continue;
                int row = gz * occRes;
                for (int dx = -win; dx <= win; dx++)
                {
                    int gx = cx + dx;
                    if ((uint)gx >= (uint)occRes) continue;
                    if (!pavedRoad1m[row + gx]) continue;
                    sumX += dx;
                    sumZ += dz;
                    cnt++;
                }
            }

            if (cnt >= 10)
            {
                double mx = sumX / cnt;
                double mz = sumZ / cnt;
                double sxx = 0, szz = 0, sxz = 0;
                for (int dz = -win; dz <= win; dz++)
                {
                    int gz = cz + dz;
                    if ((uint)gz >= (uint)occRes) continue;
                    int row = gz * occRes;
                    for (int dx = -win; dx <= win; dx++)
                    {
                        int gx = cx + dx;
                        if ((uint)gx >= (uint)occRes) continue;
                        if (!pavedRoad1m[row + gx]) continue;
                        double rx = dx - mx;
                        double rz = dz - mz;
                        sxx += rx * rx;
                        szz += rz * rz;
                        sxz += rx * rz;
                    }
                }
                double trace = sxx + szz;
                double diff = sxx - szz;
                double disc = Math.Sqrt(diff * diff + 4.0 * sxz * sxz);
                double lambda = 0.5 * (trace + disc);
                double vx = Math.Abs(sxz) > 1e-6 ? sxz : (sxx >= szz ? 1.0 : 0.0);
                double vz = Math.Abs(sxz) > 1e-6 ? (lambda - sxx) : (sxx >= szz ? 0.0 : 1.0);
                double vlen = Math.Sqrt(vx * vx + vz * vz);
                if (vlen > 1e-6)
                {
                    tx = (float)(vx / vlen);
                    tz = (float)(vz / vlen);
                    return;
                }
            }

            float gxH = terrain.SampleBaseHeight(sx + 2f, sz) - terrain.SampleBaseHeight(sx - 2f, sz);
            float gzH = terrain.SampleBaseHeight(sx, sz + 2f) - terrain.SampleBaseHeight(sx, sz - 2f);
            float gLen = MathF.Sqrt(gxH * gxH + gzH * gzH);
            if (gLen > 1e-4f)
            {
                tx = gxH / gLen;
                tz = gzH / gLen;
            }
            else
            {
                tx = 1f;
                tz = 0f;
            }
        }

        private static bool IsNearPavedRoad(bool[] pavedRoad1m, float half, int occRes, float wx, float wz, int radiusM)
        {
            int cx = Math.Clamp((int)MathF.Floor(wx + half), 0, occRes - 1);
            int cz = Math.Clamp((int)MathF.Floor(wz + half), 0, occRes - 1);
            for (int dz = -radiusM; dz <= radiusM; dz++)
            {
                int gz = cz + dz;
                if ((uint)gz >= (uint)occRes) continue;
                int row = gz * occRes;
                for (int dx = -radiusM; dx <= radiusM; dx++)
                {
                    int gx = cx + dx;
                    if ((uint)gx >= (uint)occRes) continue;
                    if (pavedRoad1m[row + gx]) return true;
                }
            }
            return false;
        }

        private static bool IsCoveredByExistingRamp(List<SionCrossingRamp> ramps, float wx, float wz, float extraPad)
        {
            for (int i = 0; i < ramps.Count; i++)
            {
                var r = ramps[i];
                float dx = wx - r.X;
                float dz = wz - r.Z;
                float cosR = MathF.Cos(r.YawRad);
                float sinR = MathF.Sin(r.YawRad);
                float lx = dx * cosR + dz * sinR;
                float lz = -dx * sinR + dz * cosR;
                if (MathF.Abs(lx) <= r.HalfLen + extraPad && MathF.Abs(lz) <= r.HalfWidth + extraPad)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool OverlapsAnyExistingRampCorridor(
            List<SionCrossingRamp> ramps,
            float ax, float az, float bx, float bz, float pad)
        {
            for (int k = 0; k <= 4; k++)
            {
                float t = k * 0.25f;
                float px = ax + (bx - ax) * t;
                float pz = az + (bz - az) * t;
                if (IsCoveredByExistingRamp(ramps, px, pz, pad))
                {
                    return true;
                }
            }
            return false;
        }

        private static int CountTreesNearSegment(MatchState state, float ax, float az, float bx, float bz, float radius)
        {
            var trees = state.SionMap?.Trees.Trees;
            if (trees is null || trees.Count == 0) return 0;
            float minX = MathF.Min(ax, bx) - radius;
            float maxX = MathF.Max(ax, bx) + radius;
            float minZ = MathF.Min(az, bz) - radius;
            float maxZ = MathF.Max(az, bz) + radius;
            int cnt = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                var tr = trees[i];
                if (tr.X < minX || tr.X > maxX || tr.Z < minZ || tr.Z > maxZ) continue;
                if (DistanceToSegment2D(tr.X, tr.Z, ax, az, bx, bz) <= radius + tr.TrunkRadiusM)
                {
                    cnt++;
                }
            }
            return cnt;
        }

        private static bool HasPassableRoadCrossingAt(MatchState state, List<SionCrossingRamp> ramps, float sx, float sz)
        {
            for (int i = 0; i < ramps.Count; i++)
            {
                var r = ramps[i];
                if (r.Kind != "road-grade") continue;
                if (Distance2D(r.X, r.Z, sx, sz) <= r.HalfLen + 2f)
                {
                    float cosR = MathF.Cos(r.YawRad);
                    float sinR = MathF.Sin(r.YawRad);
                    float hA = state.Terrain.SampleBaseHeight(r.X - r.HalfLen * cosR, r.Z - r.HalfLen * sinR);
                    float hB = state.Terrain.SampleBaseHeight(r.X + r.HalfLen * cosR, r.Z + r.HalfLen * sinR);
                    if (MathF.Abs(hB - hA) / (2f * r.HalfLen) <= MaxRampGrade)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static float LocalSlope2m(TerrainField terrain, float wx, float wz)
        {
            float dhx = (terrain.SampleBaseHeight(wx + 1f, wz) - terrain.SampleBaseHeight(wx - 1f, wz)) * 0.5f;
            float dhz = (terrain.SampleBaseHeight(wx, wz + 1f) - terrain.SampleBaseHeight(wx, wz - 1f)) * 0.5f;
            return MathF.Sqrt(dhx * dhx + dhz * dhz);
        }

        private static float Distance2D(float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        private static float DistanceToSegment2D(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float lenSq = dx * dx + dz * dz;
            if (lenSq < 1e-6f) return Distance2D(px, pz, ax, az);
            float t = Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lenSq, 0f, 1f);
            float qx = ax + t * dx;
            float qz = az + t * dz;
            return Distance2D(px, pz, qx, qz);
        }

        private static string ComputeGeneratorHash(string baseFingerprint)
        {
            string input = string.Create(
                CultureInfo.InvariantCulture,
                $"{GeneratorVersion}|{baseFingerprint}|{MaxRampGrade:F3}|{PreferredTrackedGrade:F3}|{GroundTraversal.MaxGrade(MobilityKind.Wheeled):F3}|{GroundTraversal.ClimbRise2m(MobilityKind.Wheeled):F3}");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).Substring(0, 16).ToLowerInvariant();
        }

        private static string FormatSummary(MatchState before, MatchState after, SionCrossingDocument doc)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[nav-crossings] generatorHash={doc.GeneratorHash} ramps={doc.Ramps.Count} overlaps={doc.RoadBuildingOverlaps.Count} rejected={doc.Rejected.Count}");
            var byKind = doc.Ramps.GroupBy(r => r.Kind).OrderBy(g => g.Key);
            sb.AppendLine("  Ramp kinds: " + string.Join(", ", byKind.Select(g => $"{g.Key}={g.Count()}")));
            int sev = doc.RoadBuildingOverlaps.Count(o => o.SeversRoad);
            int byp = doc.RoadBuildingOverlaps.Count(o => o.Bypassed);
            sb.AppendLine($"  Road-building overlaps >=8 m^2: total={doc.RoadBuildingOverlaps.Count}, seversRoad={sev}, bypassed={byp}");

            foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
            {
                ComputeMobStats(before.Nav, mob, out int bPass, out int bGiant, out int bP12);
                ComputeMobStats(after.Nav, mob, out int aPass, out int aGiant, out int aP12);
                double bPct = bPass > 0 ? 100.0 * bGiant / bPass : 0.0;
                double aPct = aPass > 0 ? 100.0 * aGiant / aPass : 0.0;
                sb.AppendLine($"  {mob,-8}: before={bGiant}/{bPass} ({bPct:F2}%, >=12 pockets={bP12}) -> after={aGiant}/{aPass} ({aPct:F2}%, >=12 pockets={aP12})");
            }
            return sb.ToString().TrimEnd();
        }

        private static void ComputeMobStats(NavField nav, MobilityKind mob, out int passable, out int giant, out int pockets12Plus)
        {
            passable = 0;
            giant = 0;
            var counts = new Dictionary<int, int>();
            for (int i = 0; i < nav.CellCount; i++)
            {
                if (!nav.IsCellPassable(i, mob)) continue;
                passable++;
                if (nav.IsInGiantComponent(i, mob))
                {
                    giant++;
                }
                else
                {
                    int cid = nav.GetComponentId(i, mob);
                    if (cid > 0)
                    {
                        counts[cid] = counts.GetValueOrDefault(cid) + 1;
                    }
                }
            }
            pockets12Plus = counts.Values.Count(c => c >= 12);
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: arenabench nav-crossings --map sion --out <json>");
        }
    }
}
