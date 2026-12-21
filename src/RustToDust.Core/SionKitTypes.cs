using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
    public enum SionKitId : byte
    {
        OldTownHeritage = 0,
        SwissCrepis = 1,
        VissigenConcrete = 2,
        RonquozIndustrial = 3,
        ModernCommercial = 4,
    }

    public readonly record struct OptionalKitPieceSpec(
        SionKitId Kit,
        string VariantKey,
        string RelativeDir,
        string FileStem)
    {
        public string RelativeGlbPath => $"assets/kits/sion/{RelativeDir}/{FileStem}.glb";
    }

    public enum SionKitPieceRole : byte
    {
        GroundShop = 0,
        WallWindowA = 1,
        WallWindowB = 2,
        WallBalcony = 3,
        WallSolid = 4,
        CornerPilaster = 5,
        CorniceEave = 6,
    }

    public readonly record struct StagedKitInstance(
        Vector3 Position,
        float YawRad,
        Vector3 Scale,
        Vector4 CustomData);

    public sealed class StagedKitTile
    {
        private static readonly StagedKitInstance[][] EmptySlots = CreateEmptySlots();

        public static readonly StagedKitTile Empty = new(-1, -1, 0, EmptySlots, 0);

        public StagedKitTile(
            int tx,
            int tz,
            int renderVer,
            StagedKitInstance[][] slotInstances,
            int totalInstanceCount,
            IReadOnlyDictionary<string, StagedKitInstance[]>? optionalSlotInstances = null,
            ulong[]? buildingCollapsedMasks = null)
        {
            Tx = tx;
            Tz = tz;
            RenderVer = renderVer;
            SlotInstances = slotInstances;
            TotalInstanceCount = totalInstanceCount;
            OptionalSlotInstances = optionalSlotInstances;
            BuildingCollapsedMasks = buildingCollapsedMasks;
        }

        public int Tx { get; }
        public int Tz { get; }
        public int RenderVer { get; }
        public StagedKitInstance[][] SlotInstances { get; }
        public IReadOnlyDictionary<string, StagedKitInstance[]>? OptionalSlotInstances { get; }
        public ulong[]? BuildingCollapsedMasks { get; }
        public int TotalInstanceCount { get; }
        public bool IsEmpty => TotalInstanceCount == 0;

        public StagedKitInstance[] GetOptionalSlotInstances(string variantKey) =>
            OptionalSlotInstances is not null && OptionalSlotInstances.TryGetValue(variantKey, out var arr)
                ? arr
                : Array.Empty<StagedKitInstance>();

        public static StagedKitInstance[][] CreateEmptySlots()
        {
            var slots = new StagedKitInstance[SionKitCatalog.TotalSlotCount][];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = Array.Empty<StagedKitInstance>();
            }
            return slots;
        }
    }

    public static class SionKitCatalog
    {
        public const int KitCount = 5;
        public const int RoleCount = 7;
        public const int TotalSlotCount = KitCount * RoleCount; // 35

        public const byte PalInstanceWall = 31;
        public const byte PalInstanceShutter = 30;
        public const byte PalInstanceAwning = 29;

        private static readonly Dictionary<string, byte> SemanticMaterialMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["wall_primary"] = PalInstanceWall,       // 31 -> substituted per building from INSTANCE_CUSTOM.g
            ["shutter_primary"] = PalInstanceShutter, // 30 -> substituted per building from INSTANCE_CUSTOM.b (low 5 bits)
            ["awning_primary"] = PalInstanceAwning,   // 29 -> substituted per shopfront from INSTANCE_CUSTOM.b (high 3 bits)
            ["stone_trim"] = 10,
            ["plinth_stone"] = 0,
            ["concrete_slab"] = 8,
            ["window_glass"] = 11,
            ["frame_light"] = 18,
            ["metal_dark"] = 24,
            ["metal_galv"] = 20,
            ["interior_plaster"] = 18,
            ["hazard_yellow"] = 27,
            ["rubber_black"] = 24,
        };

        public static IReadOnlyList<OptionalKitPieceSpec> OptionalPieces { get; } = new OptionalKitPieceSpec[]
        {
            new(SionKitId.OldTownHeritage, OldTownGroundNoAwningKey, "oldtown_heritage", "oldtown_heritage_ground_arch_no_awning"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_eave_timber_bracket", "oldtown_expansion", "oldtown_heritage_eave_timber_bracket"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_ground_arcade_colonnade", "oldtown_expansion", "oldtown_heritage_ground_arcade_colonnade"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_ground_rusticated_arch", "oldtown_expansion", "oldtown_heritage_ground_rusticated_arch"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_roof_chimney_valais", "oldtown_expansion", "oldtown_heritage_roof_chimney_valais"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_roof_dormer_lucarne", "oldtown_expansion", "oldtown_heritage_roof_dormer_lucarne"),
            new(SionKitId.OldTownHeritage, "oldtown_heritage_wall_juliette_balcony", "oldtown_expansion", "oldtown_heritage_wall_juliette_balcony"),
            new(SionKitId.RonquozIndustrial, "ronquoz_industrial_clerestory_bay", "ronquoz_expansion", "ronquoz_industrial_clerestory_bay"),
            new(SionKitId.RonquozIndustrial, "ronquoz_industrial_loading_canopy", "ronquoz_expansion", "ronquoz_industrial_loading_canopy"),
            new(SionKitId.RonquozIndustrial, "ronquoz_industrial_office_entry", "ronquoz_expansion", "ronquoz_industrial_office_entry"),
            new(SionKitId.RonquozIndustrial, "ronquoz_industrial_roof_hvac", "ronquoz_expansion", "ronquoz_industrial_roof_hvac"),
        };

        public static int SlotIndex(SionKitId kit, SionKitPieceRole role) =>
            (int)kit * RoleCount + (int)role;

        public static void DecodeSlotIndex(int slotIndex, out SionKitId kit, out SionKitPieceRole role)
        {
            kit = (SionKitId)(slotIndex / RoleCount);
            role = (SionKitPieceRole)(slotIndex % RoleCount);
        }

        public static float GetBayWidthM(SionKitId kit) =>
            kit == SionKitId.RonquozIndustrial ? 5.0f : 2.5f;

        public static float GetStoryHeightM(SionKitId kit) =>
            kit == SionKitId.RonquozIndustrial ? 4.0f : 3.1f;

        public static float GetCorniceHeightM(SionKitId kit) =>
            kit == SionKitId.RonquozIndustrial ? 0.85f : 0.75f;

        public static ConstructiveFacadeStyle GetFacadeStyle(SionKitId kit) => kit switch
        {
            SionKitId.OldTownHeritage => ConstructiveFacadeStyle.HeritageOldTown,
            SionKitId.SwissCrepis => ConstructiveFacadeStyle.SwissCrepis,
            SionKitId.VissigenConcrete => ConstructiveFacadeStyle.VissigenConcrete,
            SionKitId.RonquozIndustrial => ConstructiveFacadeStyle.IndustrialSteel,
            SionKitId.ModernCommercial => ConstructiveFacadeStyle.VissigenConcrete,
            _ => ConstructiveFacadeStyle.SwissCrepis,
        };

        public static byte GetDefaultWallPalette(SionKitId kit) => kit switch
        {
            SionKitId.OldTownHeritage => 3,  // crepis_cream
            SionKitId.SwissCrepis => 6,      // crepis_sand
            SionKitId.VissigenConcrete => 7, // concrete_aggregate
            SionKitId.RonquozIndustrial => 9,// corrugated_steel
            SionKitId.ModernCommercial => 8, // architectural precast/glass
            _ => 6,
        };

        public static string GetKitFolderName(SionKitId kit) => kit switch
        {
            SionKitId.OldTownHeritage => "oldtown_heritage",
            SionKitId.SwissCrepis => "swiss_crepis",
            SionKitId.VissigenConcrete => "vissigen_concrete",
            SionKitId.RonquozIndustrial => "ronquoz_industrial",
            SionKitId.ModernCommercial => "modern_commercial",
            _ => "swiss_crepis",
        };

        public static string GetRoleFileSuffix(SionKitPieceRole role) => role switch
        {
            SionKitPieceRole.GroundShop => "ground_shop",
            SionKitPieceRole.WallWindowA => "wall_window_a",
            SionKitPieceRole.WallWindowB => "wall_window_b",
            SionKitPieceRole.WallBalcony => "wall_balcony",
            SionKitPieceRole.WallSolid => "wall_solid",
            SionKitPieceRole.CornerPilaster => "corner_pilaster",
            SionKitPieceRole.CorniceEave => "cornice_eave",
            _ => "wall_solid",
        };

        public const string OldTownGroundNoAwningKey = "oldtown_heritage_ground_arch_no_awning";

        public static string? GetOptionalGroundNoAwningKey(SionKitId kit) =>
            kit == SionKitId.OldTownHeritage ? OldTownGroundNoAwningKey : null;

        public static string GetOptionalRelativeGlbPath(SionKitId kit, string variantKey)
        {
            for (int i = 0; i < OptionalPieces.Count; i++)
            {
                if (OptionalPieces[i].Kit == kit &&
                    string.Equals(OptionalPieces[i].VariantKey, variantKey, StringComparison.Ordinal))
                {
                    return OptionalPieces[i].RelativeGlbPath;
                }
            }
            return $"assets/kits/sion/{GetKitFolderName(kit)}/{variantKey}.glb";
        }

        public static string GetRelativeGlbPath(SionKitId kit, SionKitPieceRole role)
        {
            if (kit == SionKitId.ModernCommercial)
            {
                string fileStem = role switch
                {
                    SionKitPieceRole.GroundShop => "modern_commercial_ground_arcade_glass",
                    SionKitPieceRole.WallWindowA => "modern_commercial_wall_curtain_glass",
                    SionKitPieceRole.WallWindowB => "modern_commercial_wall_precast_grid",
                    SionKitPieceRole.WallBalcony => "modern_commercial_wall_balcony_curved",
                    SionKitPieceRole.WallSolid => "modern_commercial_wall_precast_grid",
                    SionKitPieceRole.CornerPilaster => "modern_commercial_corner_chamfer_loggia",
                    SionKitPieceRole.CorniceEave => "modern_commercial_roof_parapet_louver",
                    _ => "modern_commercial_wall_precast_grid",
                };
                return $"assets/kits/sion/modern_commercial/{fileStem}.glb";
            }

            string folder = GetKitFolderName(kit);
            string suffix = GetRoleFileSuffix(role);
            return $"assets/kits/sion/{folder}/{folder}_{suffix}.glb";
        }

        public static bool TryMapMicroZoneToKit(CgaMicroZone microZone, out SionKitId kit)
        {
            switch (microZone)
            {
                case CgaMicroZone.OldTown:
                case CgaMicroZone.Civic:
                    kit = SionKitId.OldTownHeritage;
                    return true;
                case CgaMicroZone.Clavau:
                case CgaMicroZone.Suburban:
                    kit = SionKitId.SwissCrepis;
                    return true;
                case CgaMicroZone.Vissigen:
                    kit = SionKitId.VissigenConcrete;
                    return true;
                case CgaMicroZone.Ronquoz:
                    kit = SionKitId.RonquozIndustrial;
                    return true;
                case CgaMicroZone.ModernCommercial:
                    kit = SionKitId.ModernCommercial;
                    return true;
                default:
                    kit = SionKitId.OldTownHeritage;
                    return false;
            }
        }

        private static readonly Lazy<HashSet<int>> CachedReplacedLandmarkBids = new(LoadDefaultReplacedLandmarkBids);

        public static IReadOnlySet<int> GetReplacedLandmarkBids() => CachedReplacedLandmarkBids.Value;

        private static HashSet<int> LoadDefaultReplacedLandmarkBids()
        {
            try
            {
                string kitsDir = AssetPathResolver.LocateSubdirectory(
                    Path.Combine("kits", "sion"),
                    dir => Directory.Exists(Path.Combine(dir, "landmarks")),
                    "containing 'kits/sion/landmarks'");
                return DiscoverReplacedLandmarkBids(kitsDir);
            }
            catch (DirectoryNotFoundException)
            {
                return new HashSet<int>();
            }
        }

        public static HashSet<int> DiscoverReplacedLandmarkBids(string kitsDir)
        {
            var result = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(kitsDir))
            {
                return result;
            }

            string landmarksRoot = Path.Combine(kitsDir, "landmarks");
            if (!Directory.Exists(landmarksRoot))
            {
                return result;
            }

            string[] landmarkDirs = Directory.GetDirectories(landmarksRoot);
            Array.Sort(landmarkDirs, StringComparer.OrdinalIgnoreCase);
            for (int d = 0; d < landmarkDirs.Length; d++)
            {
                string landmarkDir = landmarkDirs[d];
                string manifestPath = Path.Combine(landmarkDir, "placements.json");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = doc.RootElement;
                if (!root.TryGetProperty("replaces_cga_bids", out var bidsEl) || bidsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                if (!root.TryGetProperty("placements", out var placementsEl) || placementsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string rootKit = root.TryGetProperty("kit", out var rk) && rk.ValueKind == JsonValueKind.String
                    ? rk.GetString() ?? string.Empty
                    : $"landmarks/{Path.GetFileName(landmarkDir)}";

                int placementCount = 0;
                bool allGlbsExist = true;
                foreach (var pl in placementsEl.EnumerateArray())
                {
                    placementCount++;
                    string kit = pl.TryGetProperty("kit", out var kp) && kp.ValueKind == JsonValueKind.String
                        ? kp.GetString() ?? rootKit
                        : rootKit;
                    string asset = pl.TryGetProperty("asset", out var ap) && ap.ValueKind == JsonValueKind.String
                        ? ap.GetString() ?? string.Empty
                        : string.Empty;
                    string? glb = pl.TryGetProperty("glb", out var gp) && gp.ValueKind == JsonValueKind.String
                        ? gp.GetString()
                        : null;

                    string fullGlbPath;
                    if (!string.IsNullOrWhiteSpace(glb))
                    {
                        string normGlb = glb.Replace('\\', '/').TrimStart('/');
                        if (!normGlb.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                        {
                            normGlb += ".glb";
                        }
                        fullGlbPath = normGlb.Contains('/')
                            ? Path.Combine(kitsDir, normGlb.Replace('/', Path.DirectorySeparatorChar))
                            : Path.Combine(kitsDir, kit.Replace('/', Path.DirectorySeparatorChar), normGlb);
                    }
                    else
                    {
                        fullGlbPath = Path.Combine(kitsDir, kit.Replace('/', Path.DirectorySeparatorChar), $"{asset}.glb");
                    }

                    if (!File.Exists(fullGlbPath))
                    {
                        allGlbsExist = false;
                        break;
                    }
                }

                if (placementCount == 0 || !allGlbsExist)
                {
                    continue;
                }

                foreach (var bidEl in bidsEl.EnumerateArray())
                {
                    if (bidEl.ValueKind == JsonValueKind.Number && bidEl.TryGetInt32(out int bid))
                    {
                        result.Add(bid);
                    }
                }
            }

            return result;
        }

        public static byte ResolveSemanticMaterialPaletteId(string? materialName)
        {
            if (!string.IsNullOrWhiteSpace(materialName) &&
                SemanticMaterialMap.TryGetValue(materialName.Trim(), out byte palId))
            {
                return palId;
            }
            return PalInstanceWall;
        }

        /// <summary>
        /// Packs shutter palette ID (0..28 in bits 0..4) and awning palette choice (0..7 in bits 5..7)
        /// into a single normalized [0..1] float for INSTANCE_CUSTOM.b.
        /// </summary>
        public static float PackShutterAwningChannel(byte shutterPalId, int awningChoice)
        {
            int sh = Math.Clamp((int)shutterPalId, 0, 28);
            int aw = (awningChoice & 7) << 5;
            return (sh | aw) / 255f;
        }
    }

    /// <summary>
    /// Immutable per-tile snapshot of <see cref="SionCityDestructionState"/> for lock-free
    /// background <c>DamagedKit</c> staging on worker threads.
    /// </summary>
    public sealed class SionTileKitSnapshot
    {
        private readonly ushort[] _buildingIds;
        private readonly ulong[] _collapsedMasks;
        private readonly bool[] _bldgHasDecomp;
        private readonly Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? _cellStates;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex)>? _decompZones;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? _decompSegs;
        private readonly HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? _decompQuoins;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? _structurallyBreachedCells;

        private SionTileKitSnapshot(
            int tx,
            int tz,
            ushort[] buildingIds,
            ulong[] collapsedMasks,
            bool[] bldgHasDecomp,
            Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? cellStates,
            HashSet<(ushort BuildingId, byte ZoneIndex)>? decompZones,
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? decompSegs,
            HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? decompQuoins,
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? structurallyBreachedCells)
        {
            Tx = tx;
            Tz = tz;
            _buildingIds = buildingIds;
            _collapsedMasks = collapsedMasks;
            _bldgHasDecomp = bldgHasDecomp;
            _cellStates = cellStates;
            _decompZones = decompZones;
            _decompSegs = decompSegs;
            _decompQuoins = decompQuoins;
            _structurallyBreachedCells = structurallyBreachedCells;
        }

        public int Tx { get; }
        public int Tz { get; }

        public static SionTileKitSnapshot Capture(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
            {
                return new SionTileKitSnapshot(
                    tx, tz,
                    Array.Empty<ushort>(), Array.Empty<ulong>(), Array.Empty<bool>(),
                    null, null, null, null, null);
            }

            int count = tile.Buildings.Length;
            var buildingIds = new ushort[count];
            var collapsedMasks = new ulong[count];
            var bldgHasDecomp = new bool[count];
            Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? cellStates = null;
            HashSet<(ushort BuildingId, byte ZoneIndex)>? decompZones = null;
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? decompSegs = null;
            HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? decompQuoins = null;
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? structurallyBreachedCells = null;

            for (int bi = 0; bi < count; bi++)
            {
                ushort bId = tile.Buildings[bi].BuildingId;
                buildingIds[bi] = bId;
                if (destruction is null)
                {
                    continue;
                }
                collapsedMasks[bi] = destruction.GetCollapsedMask(bId);
                if (!destruction.HasBuildingDecomposedCells(bId))
                {
                    continue;
                }
                bldgHasDecomp[bi] = true;
                var keys = destruction.GetDecomposedCellKeysForBuilding(bId);
                if (keys.Count == 0)
                {
                    continue;
                }
                cellStates ??= new Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>();
                decompZones ??= new HashSet<(ushort BuildingId, byte ZoneIndex)>();
                decompSegs ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>();
                decompQuoins ??= new HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>();

                var topo = catalog.GetConstructiveTopology(bId);
                for (int ki = 0; ki < keys.Count; ki++)
                {
                    var k = keys[ki];
                    if (!destruction.TryGetWallCellState(in k, out var st) || st is null)
                    {
                        continue;
                    }
                    cellStates[k] = (st.MissingLo, st.MissingHi);
                    decompZones.Add((bId, k.ZoneIndex));
                    if (k.Kind == ConstructiveMemberKind.WallCell || k.Kind == ConstructiveMemberKind.FramedWindowUnit)
                    {
                        decompSegs.Add((bId, k.ZoneIndex, k.SegIndex));
                        if (ConstructiveGeometryKernel.IsCellStructurallyBreached(destruction, bId, k.ZoneIndex, k.SegIndex, k.CellU, k.CellV))
                        {
                            structurallyBreachedCells ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>();
                            structurallyBreachedCells.Add((bId, k.ZoneIndex, k.SegIndex, k.CellU, k.CellV));
                        }
                    }
                    else if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn && st.MissingCount > 0)
                    {
                        ushort qi = k.CornerQuoinIndex;
                        decompQuoins.Add((bId, qi, k.CellV));
                        if (topo.TryGetQuoinNode(qi, out var qn))
                        {
                            decompZones.Add((bId, qn.ZoneB));
                            decompSegs.Add((bId, qn.ZoneA, qn.SegA));
                            decompSegs.Add((bId, qn.ZoneB, qn.SegB));
                        }
                    }
                }
            }

            return new SionTileKitSnapshot(
                tx, tz, buildingIds, collapsedMasks, bldgHasDecomp,
                cellStates, decompZones, decompSegs, decompQuoins, structurallyBreachedCells);
        }

        internal ulong GetCollapsedMaskForTileSlot(int bi, ushort buildingId) =>
            (uint)bi < (uint)_collapsedMasks.Length && _buildingIds[bi] == buildingId ? _collapsedMasks[bi] : 0UL;

        internal bool HasBuildingDecomposedCellsForTileSlot(int bi, ushort buildingId) =>
            (uint)bi < (uint)_bldgHasDecomp.Length && _buildingIds[bi] == buildingId && _bldgHasDecomp[bi];

        internal bool HasZoneDecomposedCells(ushort buildingId, byte zoneIndex) =>
            _decompZones is not null && _decompZones.Contains((buildingId, zoneIndex));

        internal bool HasSegmentDecomposedCells(ushort buildingId, byte zoneIndex, byte segIndex) =>
            _decompSegs is not null && _decompSegs.Contains((buildingId, zoneIndex, segIndex));

        internal bool HasAnyActiveQuoin(ushort[] quoins, ushort buildingId, float cellY0, float cellY1)
        {
            if (quoins.Length == 0 || _decompQuoins is null)
            {
                return false;
            }
            short minQv = (short)MathF.Floor(cellY0 / ConstructiveGeometryKernel.CellHeightM);
            short maxQv = (short)MathF.Floor((cellY1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
            for (int i = 0; i < quoins.Length; i++)
            {
                ushort qi = quoins[i];
                for (short qv = minQv; qv <= maxQv; qv++)
                {
                    if (_decompQuoins.Contains((buildingId, qi, qv)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal bool HasActiveQuoinColumn(ushort buildingId, ushort quoinIndex, float cellY0, float cellY1)
        {
            if (_decompQuoins is null)
            {
                return false;
            }
            short minQv = (short)MathF.Floor(cellY0 / ConstructiveGeometryKernel.CellHeightM);
            short maxQv = (short)MathF.Floor((cellY1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
            for (short qv = minQv; qv <= maxQv; qv++)
            {
                if (_decompQuoins.Contains((buildingId, quoinIndex, qv)))
                {
                    return true;
                }
            }
            return false;
        }

        internal bool IsCellDecomposed(ushort buildingId, byte zoneIndex, byte segIndex, short cu, short cv)
        {
            if (_cellStates is null)
            {
                return false;
            }
            var wallKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv);
            if (_cellStates.ContainsKey(wallKey))
            {
                return true;
            }
            var winKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
            return _cellStates.ContainsKey(winKey);
        }

        internal bool IsCellStructurallyBreached(ushort buildingId, byte zoneIndex, byte segIndex, short cu, short cv) =>
            _structurallyBreachedCells is not null &&
            _structurallyBreachedCells.Contains((buildingId, zoneIndex, segIndex, cu, cv));
    }
}
