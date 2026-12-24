using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;

namespace RustToDust.Core
{
    /// <summary>
    /// Canonical Sion tree species presets (0..9). Wild beech (Fagus sylvatica) is intentionally excluded.
    /// </summary>
    public enum SionTreeSpecies : byte
    {
        PinusSylvestris = 0,
        QuercusPubescens = 1,
        PopulusNigra = 2,
        PlatanusAcerifolia = 3,
        BetulaPendula = 4,
        PiceaAbies = 5,
        MalusOrchard = 6,
        Sequoiadendron = 7,
        Cedrus = 8,
        PlatanusMonumental = 9
    }

    /// <summary>
    /// Packed 2-bit runtime state per tree instance.
    /// </summary>
    public enum SionTreeState : byte
    {
        Intact = 0,
        Charred = 1,
        Snapped = 2
    }

    public readonly record struct SionTreePlacement(
        ushort TreeId,
        byte Tx,
        byte Tz,
        float X,
        float Y,
        float Z,
        float Yaw,
        float HeightM,
        float TrunkRadiusM,
        SionTreeSpecies Species,
        byte Variant)
    {
        public bool IsMonumental =>
            Species is SionTreeSpecies.Sequoiadendron or SionTreeSpecies.Cedrus or SionTreeSpecies.PlatanusMonumental;

        public int TileIndex => Tz * SionTreeCatalog.TileGrid + Tx;
    }

    public sealed class SionTreeCatalog
    {
        public const int MaxTrees = 24000;
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;
        public const int HeaderBytes = 16;
        public const int RecordBytes = 30;

        private readonly SionTreePlacement[] _trees;
        private readonly int[][] _tileTreeIndices;

        public static readonly SionTreeCatalog Empty = new(Array.Empty<SionTreePlacement>(), string.Empty);

        public SionTreeCatalog(SionTreePlacement[] trees, string assetHash = "")
        {
            _trees = trees ?? throw new ArgumentNullException(nameof(trees));
            AssetHash = assetHash ?? string.Empty;
            var buckets = new List<int>[TileCount];
            for (int i = 0; i < TileCount; i++)
            {
                buckets[i] = new List<int>(16);
            }

            for (int i = 0; i < _trees.Length; i++)
            {
                ref readonly var t = ref _trees[i];
                if (t.TreeId != i)
                {
                    throw new InvalidDataException($"TreeId mismatch at index {i}: got {t.TreeId}.");
                }
                if (t.Tx >= TileGrid || t.Tz >= TileGrid)
                {
                    throw new InvalidDataException($"Tree {t.TreeId} tile ({t.Tx},{t.Tz}) out of [0..15] bounds.");
                }
                if ((byte)t.Species > (byte)SionTreeSpecies.PlatanusMonumental)
                {
                    throw new InvalidDataException($"Tree {t.TreeId} has unsupported species {(byte)t.Species}.");
                }
                buckets[t.TileIndex].Add(i);
            }

            _tileTreeIndices = new int[TileCount][];
            for (int i = 0; i < TileCount; i++)
            {
                _tileTreeIndices[i] = buckets[i].ToArray();
            }
        }

        public int Count => _trees.Length;
        public string AssetHash { get; }
        public IReadOnlyList<SionTreePlacement> Trees => _trees;
        public ReadOnlySpan<SionTreePlacement> AsSpan() => _trees;

        public ReadOnlySpan<int> GetTileTreeIndices(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return ReadOnlySpan<int>.Empty;
            }
            return _tileTreeIndices[tz * TileGrid + tx];
        }

        public static SionTreeCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < HeaderBytes)
            {
                throw new InvalidDataException($"Sion tree binary '{path}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> s = raw;
            if (s[0] != (byte)'R' || s[1] != (byte)'D' || s[2] != (byte)'T' || s[3] != (byte)'R')
            {
                throw new InvalidDataException($"Invalid RDTR magic in '{path}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RDTR version {version} in '{path}'.");
            }

            int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4)));
            if (count < 0 || count > MaxTrees)
            {
                throw new InvalidDataException($"RDTR treeCount {count} exceeds [0..{MaxTrees}] in '{path}'.");
            }

            int expectedBytes = HeaderBytes + count * RecordBytes;
            if (raw.Length != expectedBytes)
            {
                throw new InvalidDataException($"RDTR length mismatch in '{path}': expected {expectedBytes}, got {raw.Length}.");
            }

            var trees = new SionTreePlacement[count];
            int offset = HeaderBytes;
            for (int i = 0; i < count; i++)
            {
                ushort treeId = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(offset, 2));
                byte tx = s[offset + 2];
                byte tz = s[offset + 3];
                float x = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 4, 4));
                float y = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 8, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 12, 4));
                float yaw = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 16, 4));
                float heightM = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 20, 4));
                float trunkRadiusM = BinaryPrimitives.ReadSingleLittleEndian(s.Slice(offset + 24, 4));
                var species = (SionTreeSpecies)s[offset + 28];
                byte variant = s[offset + 29];
                trees[i] = new SionTreePlacement(treeId, tx, tz, x, y, z, yaw, heightM, trunkRadiusM, species, variant);
                offset += RecordBytes;
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionTreeCatalog(trees, assetHash);
        }
    }

    public readonly record struct WalkerTrampleResult(
        int SnappedCount,
        int CrackedCount,
        float SpeedRetention);

    public readonly record struct TreeStemWorld(
        float X,
        float Z,
        float TrunkRadiusM,
        float HeightM);

    /// <summary>
    /// Immutable point-in-time snapshot of standing tree placements for a tile or XZ rect.
    /// Safe to read on background physics/nav worker threads with zero live state access.
    /// </summary>
    public readonly struct SionTileTreeSnapshot
    {
        public static readonly SionTileTreeSnapshot Empty = new(Array.Empty<SionTreePlacement>());

        public SionTileTreeSnapshot(SionTreePlacement[] activeTrees)
        {
            ActiveTrees = activeTrees ?? Array.Empty<SionTreePlacement>();
        }

        public SionTreePlacement[] ActiveTrees { get; }
        public bool IsEmpty => ActiveTrees is null || ActiveTrees.Length == 0;
    }

    /// <summary>
    /// Authoritative match-lifetime destruction state for Sion trees (2 bits/tree, ~1.6 KiB).
    /// </summary>
    public sealed class SionTreeDestructionState
    {
        public const float MinColliderTrunkRadiusM = 0.20f;
        public const float MonumentalRamResistanceRadiusM = 0.70f;
        public const float HeavyWalkerTorqueMassKg = 3_200f;
        public const float HeavyWalkerTorqueSpeedCredit = 0.25f;
        public const float HeavyWalkerTorqueMinSpeedMps = 4.00f;
        public const float SaplingMinRamSpeedMps = 2.50f;
        public const float MatureMinRamSpeedMps = 4.00f;
        public const float MatureTreeThresholdRadiusM = 0.28f;
        public const float SnapMomentumBase = 8_000f;
        public const float SnapMomentumRadiusCubeCoeff = 185_000f;
        public const float CrackMomentumFraction = 0.45f;
        public const double RamCooldownSeconds = 0.45;
        public const int MaxStemsPerTree = 4;
        public const float MaxCopseStemExtentM = 6.5f;

        private readonly record struct CopseStemLocal(float Lx, float Lz, float Scale);

        private static readonly CopseStemLocal[] PinusCopseStems =
        {
            new(0.0f, 0.0f, 1.02f),
            new(1.85f, 1.05f, 0.94f),
            new(-1.75f, 1.15f, 0.90f),
            new(0.10f, -1.95f, 0.96f),
        };

        private static readonly CopseStemLocal[] QuercusCopseStems =
        {
            new(0.0f, 0.0f, 1.02f),
            new(1.70f, 0.95f, 0.92f),
            new(-1.60f, 0.95f, 0.90f),
            new(-0.10f, -1.75f, 0.95f),
        };

        private static readonly CopseStemLocal[] PopulusCopseStems =
        {
            new(0.0f, 0.0f, 1.04f),
            new(2.55f, 1.45f, 0.95f),
            new(-2.45f, -1.55f, 0.91f),
        };

        private static readonly CopseStemLocal[] PiceaCopseStems =
        {
            new(0.0f, 0.0f, 1.02f),
            new(1.80f, 1.00f, 0.92f),
            new(-1.70f, 1.05f, 0.88f),
            new(0.08f, -1.85f, 0.95f),
        };

        public static int GetTreeStems(in SionTreePlacement t, Span<TreeStemWorld> outStems)
        {
            if (t.Variant == 2 && TryGetCopseSpec(t.Species, out float canonH, out var offsets))
            {
                if (outStems.Length < offsets.Length)
                {
                    throw new ArgumentException($"outStems length {outStems.Length} < required {offsets.Length}.", nameof(outStems));
                }

                float scaleY = Math.Clamp(t.HeightM / canonH, 0.35f, 2.2f);
                float scaleXZ = MathF.Max(scaleY, 0.72f);
                float cos = MathF.Cos(t.Yaw);
                float sin = MathF.Sin(t.Yaw);
                for (int i = 0; i < offsets.Length; i++)
                {
                    CopseStemLocal st = offsets[i];
                    float wx = t.X + (st.Lx * cos + st.Lz * sin) * scaleXZ;
                    float wz = t.Z + (-st.Lx * sin + st.Lz * cos) * scaleXZ;
                    outStems[i] = new TreeStemWorld(wx, wz, t.TrunkRadiusM * st.Scale, t.HeightM * st.Scale);
                }
                return offsets.Length;
            }

            if (outStems.Length < 1)
            {
                throw new ArgumentException("outStems length must be >= 1.", nameof(outStems));
            }
            outStems[0] = new TreeStemWorld(t.X, t.Z, t.TrunkRadiusM, t.HeightM);
            return 1;
        }

        private static bool TryGetCopseSpec(SionTreeSpecies species, out float canonicalHeightM, out CopseStemLocal[] stems)
        {
            switch (species)
            {
                case SionTreeSpecies.PinusSylvestris:
                    canonicalHeightM = 14.23f;
                    stems = PinusCopseStems;
                    return true;
                case SionTreeSpecies.QuercusPubescens:
                    canonicalHeightM = 13.86f;
                    stems = QuercusCopseStems;
                    return true;
                case SionTreeSpecies.PopulusNigra:
                    canonicalHeightM = 14.71f;
                    stems = PopulusCopseStems;
                    return true;
                case SionTreeSpecies.PiceaAbies:
                    canonicalHeightM = 13.79f;
                    stems = PiceaCopseStems;
                    return true;
                default:
                    canonicalHeightM = 0f;
                    stems = Array.Empty<CopseStemLocal>();
                    return false;
            }
        }

        private const int RecentChangeRingSize = 16;

        private readonly SionTreeCatalog _catalog;
        private readonly byte[] _packedStates;
        private readonly int[] _tileColVersions = new int[SionTreeCatalog.TileCount];
        private readonly int[] _nonTrampleableTileColVersions = new int[SionTreeCatalog.TileCount];
        private readonly List<OccupancyDirtyRect> _occupancyDirtyRects = new(16);
        private readonly (int RenderVer, float X, float Z)[] _recentChangeRing = new (int, float, float)[RecentChangeRingSize];
        private int _recentChangeWriteIdx;
        private int _lastRepairRenderVersion;
        private readonly Dictionary<ushort, float> _treeDamage = new();
        private readonly Dictionary<ushort, double> _treeRamCooldownUntil = new();

        public SionTreeDestructionState(SionTreeCatalog catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _packedStates = new byte[(catalog.Count + 3) / 4];
        }

        public SionTreeCatalog Catalog => _catalog;
        public ReadOnlySpan<byte> PackedStates => _packedStates;
        public int RenderVersion { get; private set; }
        public int[] TileColVersions => _tileColVersions;
        public int[] NonTrampleableTileColVersions => _nonTrampleableTileColVersions;
        public IReadOnlyList<OccupancyDirtyRect> OccupancyDirtyRects => _occupancyDirtyRects;
        public int OccupancyDirtySeq => _occupancyDirtyRects.Count;
        public int OccupancyResetSeq { get; private set; }

        public bool HasRecentChangeWithin(int sinceRenderVersion, float x, float z, float maxDistM)
        {
            if (RenderVersion <= sinceRenderVersion)
            {
                return false;
            }
            if (sinceRenderVersion < _lastRepairRenderVersion ||
                (RenderVersion - sinceRenderVersion) > RecentChangeRingSize)
            {
                return true;
            }

            float maxDistSq = maxDistM * maxDistM;
            for (int i = 0; i < RecentChangeRingSize; i++)
            {
                var entry = _recentChangeRing[i];
                if (entry.RenderVer > sinceRenderVersion)
                {
                    float dx = entry.X - x;
                    float dz = entry.Z - z;
                    if (dx * dx + dz * dz <= maxDistSq)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public float GetTreeDamage(ushort treeId) =>
            _treeDamage.TryGetValue(treeId, out float dmg) ? dmg : 0f;

        public static float ComputeWalkerSnapMomentum(float trunkRadiusM)
        {
            float r = MathF.Max(0.05f, trunkRadiusM);
            return SnapMomentumBase + SnapMomentumRadiusCubeCoeff * (r * r * r);
        }

        private static float ComputeBlastSnapThreshold(float trunkRadiusM) =>
            trunkRadiusM >= 0.50f
                ? 85f + trunkRadiusM * 240f
                : 35f + trunkRadiusM * 180f;

        public SionTreeState GetState(ushort treeId)
        {
            if (treeId >= _catalog.Count)
            {
                return SionTreeState.Intact;
            }
            int byteIdx = treeId >> 2;
            int shift = (treeId & 3) << 1;
            return (SionTreeState)((_packedStates[byteIdx] >> shift) & 0x3);
        }

        public bool SetState(ushort treeId, SionTreeState newState)
        {
            if (treeId >= _catalog.Count || newState > SionTreeState.Snapped)
            {
                return false;
            }

            SionTreeState prev = GetState(treeId);
            if (prev == newState)
            {
                return false;
            }
            // During a match, trees degrade monotonically (Intact -> Charred -> Snapped).
            if (prev == SionTreeState.Snapped || (prev == SionTreeState.Charred && newState == SionTreeState.Intact))
            {
                return false;
            }

            int byteIdx = treeId >> 2;
            int shift = (treeId & 3) << 1;
            byte mask = (byte)~(0x3 << shift);
            _packedStates[byteIdx] = (byte)((_packedStates[byteIdx] & mask) | (((byte)newState & 0x3) << shift));

            RenderVersion++;
            ref readonly var t = ref _catalog.AsSpan()[treeId];
            _recentChangeRing[_recentChangeWriteIdx] = (RenderVersion, t.X, t.Z);
            _recentChangeWriteIdx = (_recentChangeWriteIdx + 1) % RecentChangeRingSize;
            if (newState == SionTreeState.Snapped)
            {
                if (t.TrunkRadiusM >= MinColliderTrunkRadiusM)
                {
                    _tileColVersions[t.TileIndex]++;
                }
                if (IsNonTrampleableCollider(in t))
                {
                    _nonTrampleableTileColVersions[t.TileIndex]++;
                    float r = t.TrunkRadiusM * 1.10f + 4f;
                    _occupancyDirtyRects.Add(new OccupancyDirtyRect(t.X - r, t.Z - r, t.X + r, t.Z + r));
                }
            }
            return true;
        }

        public void RepairAll()
        {
            if (_catalog.Count == 0)
            {
                return;
            }

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            bool anyChanged = false;
            bool anyNonTrampleableRepaired = false;
            for (int i = 0; i < trees.Length; i++)
            {
                SionTreeState st = GetState((ushort)i);
                if (st != SionTreeState.Intact)
                {
                    anyChanged = true;
                    if (st == SionTreeState.Snapped && trees[i].TrunkRadiusM >= MinColliderTrunkRadiusM)
                    {
                        _tileColVersions[trees[i].TileIndex]++;
                        if (IsNonTrampleableCollider(in trees[i]))
                        {
                            _nonTrampleableTileColVersions[trees[i].TileIndex]++;
                            anyNonTrampleableRepaired = true;
                        }
                    }
                }
            }

            _treeDamage.Clear();
            _treeRamCooldownUntil.Clear();
            if (anyChanged)
            {
                Array.Clear(_packedStates);
                Array.Clear(_recentChangeRing);
                _recentChangeWriteIdx = 0;
                RenderVersion++;
                _lastRepairRenderVersion = RenderVersion;
            }
            if (anyNonTrampleableRepaired || _occupancyDirtyRects.Count > 0)
            {
                OccupancyResetSeq++;
                _occupancyDirtyRects.Clear();
            }
        }

        public void ApplyScarEntries(IEnumerable<TreeScarEntry> entries)
        {
            if (entries is null)
            {
                return;
            }
            foreach (var e in entries)
            {
                if (e.State <= (byte)SionTreeState.Snapped)
                {
                    SetState(e.TreeId, (SionTreeState)e.State);
                }
            }
        }

        public int ApplyBlast(
            Vector3 center,
            float splashRadius,
            float blastDamage,
            List<TreeStateEvent>? outEvents = null)
        {
            if (_catalog.Count == 0 || blastDamage <= 0f)
            {
                return 0;
            }

            float effectiveRadius = MathF.Max(2.5f, splashRadius);
            float charRadius = effectiveRadius * 1.35f;
            float snapCoreRadius = MathF.Max(2.2f, effectiveRadius * 0.45f);
            float charRadiusSq = charRadius * charRadius;

            GetTileRange(center.X, center.Z, charRadius + MaxCopseStemExtentM + 1.0f, out int minTx, out int maxTx, out int minTz, out int maxTz);
            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            Span<TreeStemWorld> stems = stackalloc TreeStemWorld[MaxStemsPerTree];
            int changed = 0;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int id = indices[i];
                        ref readonly var t = ref trees[id];
                        SionTreeState cur = GetState(t.TreeId);
                        if (cur == SionTreeState.Snapped)
                        {
                            continue;
                        }

                        if (center.Y < t.Y - 3.0f || center.Y > t.Y + t.HeightM + effectiveRadius + 2.0f)
                        {
                            continue;
                        }

                        if (blastDamage < 25f || (t.TrunkRadiusM >= 0.50f && blastDamage < 45f))
                        {
                            continue;
                        }

                        int stemCount = GetTreeStems(in t, stems);
                        float distSq = float.MaxValue;
                        float closestStemRadius = t.TrunkRadiusM;
                        for (int s = 0; s < stemCount; s++)
                        {
                            float dx = stems[s].X - center.X;
                            float dz = stems[s].Z - center.Z;
                            float dSq = dx * dx + dz * dz;
                            if (dSq < distSq)
                            {
                                distSq = dSq;
                                closestStemRadius = stems[s].TrunkRadiusM;
                            }
                        }
                        if (distSq > charRadiusSq)
                        {
                            continue;
                        }

                        float dist = MathF.Sqrt(distSq);
                        float shellDist = MathF.Max(0f, dist - closestStemRadius);
                        float atten = MathF.Max(0f, 1f - shellDist / effectiveRadius);
                        float impulse = blastDamage * atten;
                        if (impulse <= 0f)
                        {
                            continue;
                        }
                        float snapThreshold = ComputeBlastSnapThreshold(t.TrunkRadiusM);
                        float totalDmg = _treeDamage.TryGetValue(t.TreeId, out float prevDmg)
                            ? prevDmg + impulse
                            : impulse;

                        SionTreeState targetState = cur;
                        if ((dist <= snapCoreRadius && blastDamage >= 65f) || totalDmg >= snapThreshold)
                        {
                            targetState = SionTreeState.Snapped;
                            _treeDamage.Remove(t.TreeId);
                        }
                        else
                        {
                            _treeDamage[t.TreeId] = totalDmg;
                            if (cur == SionTreeState.Intact)
                            {
                                targetState = SionTreeState.Charred;
                            }
                        }

                        if (targetState != cur && SetState(t.TreeId, targetState))
                        {
                            changed++;
                            outEvents?.Add(new TreeStateEvent
                            {
                                TreeId = t.TreeId,
                                State = (byte)targetState,
                                ImpactX = center.X,
                                ImpactY = center.Y,
                                ImpactZ = center.Z
                            });
                        }
                    }
                }
            }

            return changed;
        }

        public static bool IsNonTrampleableCollider(in SionTreePlacement t) =>
            t.TrunkRadiusM >= MinColliderTrunkRadiusM &&
            (t.IsMonumental || t.TrunkRadiusM >= MonumentalRamResistanceRadiusM);

        public WalkerTrampleResult ApplyWalkerTrample(
            float worldX,
            float worldZ,
            float walkerRadius,
            float massKg,
            float velX,
            float velZ,
            float dt = 0f,
            List<TreeStateEvent>? outEvents = null,
            double simTimeSeconds = -1.0)
        {
            float horizSpeed = MathF.Sqrt(velX * velX + velZ * velZ);
            if (_catalog.Count == 0 ||
                !float.IsFinite(massKg) || massKg <= 0f ||
                !float.IsFinite(horizSpeed) || horizSpeed < SaplingMinRamSpeedMps)
            {
                return new WalkerTrampleResult(0, 0, 1f);
            }

            float stepDx = dt > 0f && float.IsFinite(dt) ? velX * dt : 0f;
            float stepDz = dt > 0f && float.IsFinite(dt) ? velZ * dt : 0f;
            float sweepLenSq = stepDx * stepDx + stepDz * stepDz;
            float sweepHalfLen = sweepLenSq > 1e-8f ? 0.5f * MathF.Sqrt(sweepLenSq) : 0f;
            float midX = worldX + 0.5f * stepDx;
            float midZ = worldZ + 0.5f * stepDz;

            float searchRadius = walkerRadius + MonumentalRamResistanceRadiusM + MaxCopseStemExtentM + sweepHalfLen + 0.35f;
            GetTileRange(midX, midZ, searchRadius, out int minTx, out int maxTx, out int minTz, out int maxTz);

            float rawMomentum = massKg * horizSpeed;
            float staticTorqueCredit = (massKg >= HeavyWalkerTorqueMassKg && horizSpeed >= HeavyWalkerTorqueMinSpeedMps)
                ? massKg * HeavyWalkerTorqueSpeedCredit
                : 0f;
            float effectiveMomentum = rawMomentum + staticTorqueCredit;

            float velDirX = velX / horizSpeed;
            float velDirZ = velZ / horizSpeed;

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            Span<TreeStemWorld> stems = stackalloc TreeStemWorld[MaxStemsPerTree];
            int snapped = 0;
            int cracked = 0;
            float speedRetention = 1f;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int id = indices[i];
                        ref readonly var t = ref trees[id];
                        if (t.IsMonumental || t.TrunkRadiusM >= MonumentalRamResistanceRadiusM)
                        {
                            continue;
                        }

                        float minRamSpeed = t.TrunkRadiusM >= MatureTreeThresholdRadiusM
                            ? MatureMinRamSpeedMps
                            : SaplingMinRamSpeedMps;
                        if (horizSpeed < minRamSpeed)
                        {
                            continue;
                        }

                        SionTreeState curState = GetState(t.TreeId);
                        if (curState == SionTreeState.Snapped)
                        {
                            continue;
                        }

                        int stemCount = GetTreeStems(in t, stems);
                        int hitStemIdx = -1;
                        float bestDistSq = float.MaxValue;
                        for (int s = 0; s < stemCount; s++)
                        {
                            float sx = stems[s].X;
                            float sz = stems[s].Z;
                            float hitR = walkerRadius + stems[s].TrunkRadiusM + 0.25f;
                            float distSq;
                            if (sweepLenSq > 1e-8f)
                            {
                                float proj = Math.Clamp(
                                    ((sx - worldX) * stepDx + (sz - worldZ) * stepDz) / sweepLenSq,
                                    0f,
                                    1f);
                                float cx = worldX + proj * stepDx;
                                float cz = worldZ + proj * stepDz;
                                float cdx = sx - cx;
                                float cdz = sz - cz;
                                distSq = cdx * cdx + cdz * cdz;
                            }
                            else
                            {
                                float cdx = sx - worldX;
                                float cdz = sz - worldZ;
                                distSq = cdx * cdx + cdz * cdz;
                            }

                            if (distSq <= hitR * hitR && distSq < bestDistSq)
                            {
                                bestDistSq = distSq;
                                hitStemIdx = s;
                            }
                        }

                        if (hitStemIdx < 0)
                        {
                            continue;
                        }

                        TreeStemWorld hitStem = stems[hitStemIdx];
                        float snapMomentum = ComputeWalkerSnapMomentum(t.TrunkRadiusM);
                        float blastSnap = ComputeBlastSnapThreshold(t.TrunkRadiusM);
                        float priorFraction = _treeDamage.TryGetValue(t.TreeId, out float prevDmg)
                            ? Math.Clamp(prevDmg / blastSnap, 0f, 0.99f)
                            : 0f;
                        float incomingFraction = effectiveMomentum / snapMomentum;

                        float radX = hitStem.X - worldX;
                        float radZ = hitStem.Z - worldZ;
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

                        float impactX = hitStem.X - fallX * 2.0f;
                        float impactY = t.Y + 1.0f;
                        float impactZ = hitStem.Z - fallZ * 2.0f;

                        if (incomingFraction < 1.0f &&
                            simTimeSeconds >= 0.0 &&
                            _treeRamCooldownUntil.TryGetValue(t.TreeId, out double cooldownUntil) &&
                            simTimeSeconds < cooldownUntil)
                        {
                            continue;
                        }

                        if (incomingFraction + priorFraction >= 1.0f)
                        {
                            _treeDamage.Remove(t.TreeId);
                            _treeRamCooldownUntil.Remove(t.TreeId);
                            if (SetState(t.TreeId, SionTreeState.Snapped))
                            {
                                snapped++;
                                float r3 = t.TrunkRadiusM * t.TrunkRadiusM * t.TrunkRadiusM;
                                float bite = Math.Clamp(
                                    0.08f + (r3 / MathF.Max(1f, effectiveMomentum)) * 42_000f,
                                    0.10f,
                                    0.25f);
                                speedRetention *= (1f - bite);

                                outEvents?.Add(new TreeStateEvent
                                {
                                    TreeId = t.TreeId,
                                    State = (byte)SionTreeState.Snapped,
                                    ImpactX = impactX,
                                    ImpactY = impactY,
                                    ImpactZ = impactZ,
                                    IsCrackOnly = false
                                });
                            }
                        }
                        else if (incomingFraction >= CrackMomentumFraction)
                        {
                            float newDmg = MathF.Min(blastSnap * 0.99f, (priorFraction + incomingFraction) * blastSnap);
                            _treeDamage[t.TreeId] = newDmg;
                            if (simTimeSeconds >= 0.0)
                            {
                                _treeRamCooldownUntil[t.TreeId] = simTimeSeconds + RamCooldownSeconds;
                            }
                            cracked++;
                            outEvents?.Add(new TreeStateEvent
                            {
                                TreeId = t.TreeId,
                                State = (byte)curState,
                                ImpactX = impactX,
                                ImpactY = impactY,
                                ImpactZ = impactZ,
                                IsCrackOnly = true
                            });
                        }
                    }
                }
            }

            if (snapped > 0)
            {
                speedRetention = Math.Clamp(speedRetention, 0.55f, 0.90f);
            }
            return new WalkerTrampleResult(snapped, cracked, speedRetention);
        }

        public bool BuildTileTrunkCollisionMesh(int tx, int tz, List<Vector3> outVerts, List<int> outIndices) =>
            BuildTileTrunkCollisionMeshCore(tx, tz, nonTrampleableOnly: false, outVerts, outIndices);

        public SionTileTreeSnapshot CaptureTileTrunkSnapshot(int tx, int tz, bool nonTrampleableOnly = false)
        {
            ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
            if (indices.IsEmpty)
            {
                return SionTileTreeSnapshot.Empty;
            }

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            List<SionTreePlacement>? list = null;
            for (int i = 0; i < indices.Length; i++)
            {
                ref readonly var t = ref trees[indices[i]];
                if (t.TrunkRadiusM < MinColliderTrunkRadiusM || GetState(t.TreeId) == SionTreeState.Snapped)
                {
                    continue;
                }
                if (nonTrampleableOnly && !IsNonTrampleableCollider(in t))
                {
                    continue;
                }
                list ??= new List<SionTreePlacement>(indices.Length);
                list.Add(t);
            }

            return list is null || list.Count == 0
                ? SionTileTreeSnapshot.Empty
                : new SionTileTreeSnapshot(list.ToArray());
        }

        public SionTileTreeSnapshot CaptureRectNonTrampleableTrunkSnapshot(
            float minX,
            float minZ,
            float maxX,
            float maxZ)
        {
            if (_catalog.Count == 0)
            {
                return SionTileTreeSnapshot.Empty;
            }

            const float tileSize = SionTreeCatalog.TileSizeMeters;
            const float half = SionTreeCatalog.ArenaHalfExtent;
            const int grid = SionTreeCatalog.TileGrid;
            const float margin = 4f;
            int minTx = Math.Clamp((int)MathF.Floor((minX - margin + half) / tileSize), 0, grid - 1);
            int maxTx = Math.Clamp((int)MathF.Floor((maxX + margin + half) / tileSize), 0, grid - 1);
            int minTz = Math.Clamp((int)MathF.Floor((minZ - margin + half) / tileSize), 0, grid - 1);
            int maxTz = Math.Clamp((int)MathF.Floor((maxZ + margin + half) / tileSize), 0, grid - 1);

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            List<SionTreePlacement>? list = null;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        ref readonly var t = ref trees[indices[i]];
                        if (!IsNonTrampleableCollider(in t) || GetState(t.TreeId) == SionTreeState.Snapped)
                        {
                            continue;
                        }
                        float r = t.TrunkRadiusM * 1.10f + 1.0f;
                        if (t.X + r < minX || t.X - r > maxX || t.Z + r < minZ || t.Z - r > maxZ)
                        {
                            continue;
                        }
                        list ??= new List<SionTreePlacement>(16);
                        list.Add(t);
                    }
                }
            }

            return list is null || list.Count == 0
                ? SionTileTreeSnapshot.Empty
                : new SionTileTreeSnapshot(list.ToArray());
        }

        public static bool BuildTileTrunkCollisionMesh(
            in SionTileTreeSnapshot snapshot,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            var trees = snapshot.ActiveTrees;
            if (trees is null || trees.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < trees.Length; i++)
            {
                AppendTrunkPrism(in trees[i], outVerts, outIndices);
            }
            return outIndices.Count > 0;
        }

        public bool BuildTileNonTrampleableTrunkCollisionMesh(int tx, int tz, List<Vector3> outVerts, List<int> outIndices) =>
            BuildTileTrunkCollisionMeshCore(tx, tz, nonTrampleableOnly: true, outVerts, outIndices);

        public bool BuildNonTrampleableTrunkCollisionMeshInRect(
            float minX,
            float minZ,
            float maxX,
            float maxZ,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            if (_catalog.Count == 0)
            {
                return false;
            }

            const float tileSize = SionTreeCatalog.TileSizeMeters;
            const float half = SionTreeCatalog.ArenaHalfExtent;
            const int grid = SionTreeCatalog.TileGrid;
            const float margin = 4f;
            int minTx = Math.Clamp((int)MathF.Floor((minX - margin + half) / tileSize), 0, grid - 1);
            int maxTx = Math.Clamp((int)MathF.Floor((maxX + margin + half) / tileSize), 0, grid - 1);
            int minTz = Math.Clamp((int)MathF.Floor((minZ - margin + half) / tileSize), 0, grid - 1);
            int maxTz = Math.Clamp((int)MathF.Floor((maxZ + margin + half) / tileSize), 0, grid - 1);

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        ref readonly var t = ref trees[indices[i]];
                        if (!IsNonTrampleableCollider(in t) || GetState(t.TreeId) == SionTreeState.Snapped)
                        {
                            continue;
                        }
                        float r = t.TrunkRadiusM * 1.10f + 1.0f;
                        if (t.X + r < minX || t.X - r > maxX || t.Z + r < minZ || t.Z - r > maxZ)
                        {
                            continue;
                        }
                        AppendTrunkPrism(in t, outVerts, outIndices);
                    }
                }
            }

            return outIndices.Count > 0;
        }

        public bool TryRaycastNonResidentTrees(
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

            const float half = SionTreeCatalog.ArenaHalfExtent;
            const float tileSize = SionTreeCatalog.TileSizeMeters;
            const int grid = SionTreeCatalog.TileGrid;

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SionCityDestructionState.SlabClip1D(ox, dx, -half, half, ref tMin, ref tMax)) return false;
            if (!SionCityDestructionState.SlabClip1D(oz, dz, -half, half, ref tMin, ref tMax)) return false;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            int tx = Math.Clamp((int)MathF.Floor((sx + half) / tileSize), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((sz + half) / tileSize), 0, grid - 1);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            int endTx = Math.Clamp((int)MathF.Floor((ex + half) / tileSize), 0, grid - 1);
            int endTz = Math.Clamp((int)MathF.Floor((ez + half) / tileSize), 0, grid - 1);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? tileSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? tileSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBx = -half + (tx + (stepX > 0 ? 1 : 0)) * tileSize;
            float nextBz = -half + (tz + (stepZ > 0 ? 1 : 0)) * tileSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBx - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBz - sz) / dz) : float.PositiveInfinity;

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            Span<ulong> seenTiles = stackalloc ulong[4];
            float bestDist = maxDistance;
            bool anyHit = false;
            float curT = tMin;

            const int maxSteps = grid * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                if (curT > bestDist + 4f)
                {
                    break;
                }

                for (int ozOff = -1; ozOff <= 1; ozOff++)
                {
                    int ntz = tz + ozOff;
                    if ((uint)ntz >= grid) continue;
                    for (int oxOff = -1; oxOff <= 1; oxOff++)
                    {
                        int ntx = tx + oxOff;
                        if ((uint)ntx >= grid) continue;
                        int tileIdx = ntz * grid + ntx;
                        int word = tileIdx >> 6;
                        ulong bit = 1UL << (tileIdx & 63);
                        if ((seenTiles[word] & bit) != 0UL) continue;
                        seenTiles[word] |= bit;

                        if (isTileResident(tileIdx)) continue;

                        ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(ntx, ntz);
                        for (int i = 0; i < indices.Length; i++)
                        {
                            ref readonly var t = ref trees[indices[i]];
                            if (t.TrunkRadiusM < MinColliderTrunkRadiusM || GetState(t.TreeId) == SionTreeState.Snapped)
                            {
                                continue;
                            }
                            if (TryRaycastTrunkFrustum(ox, oy, oz, dx, dy, dz, bestDist, in t, out float dist, out Vector3 normal))
                            {
                                bestDist = dist;
                                hitTileIdx = tileIdx;
                                hitNormal = normal;
                                hitDist = dist;
                                hitPoint = new Vector3(ox + dx * dist, oy + dy * dist, oz + dz * dist);
                                anyHit = true;
                            }
                        }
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

        private static bool TryRaycastTrunkFrustum(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDist,
            in SionTreePlacement t,
            out float hitDist,
            out Vector3 hitNormal)
        {
            hitDist = 0f;
            hitNormal = default;

            float rBase = t.TrunkRadiusM * 1.10f;
            float rTop = t.TrunkRadiusM * 0.65f;
            float yBase = t.Y - 1.0f;
            float yTop = t.Y + MathF.Min(t.HeightM * 0.55f, 7.5f);
            float h = yTop - yBase;
            if (h <= 0.05f)
            {
                return false;
            }

            float aMinX = t.X - rBase, aMaxX = t.X + rBase;
            float aMinZ = t.Z - rBase, aMaxZ = t.Z + rBase;
            float tA = 0f, tB = maxDist;
            if (!SionCityDestructionState.SlabClip1D(ox, dx, aMinX, aMaxX, ref tA, ref tB)) return false;
            if (!SionCityDestructionState.SlabClip1D(oy, dy, yBase, yTop, ref tA, ref tB)) return false;
            if (!SionCityDestructionState.SlabClip1D(oz, dz, aMinZ, aMaxZ, ref tA, ref tB)) return false;

            float px = ox - t.X;
            float pz = oz - t.Z;
            float py = oy - yBase;
            float slope = (rTop - rBase) / h;
            float r0 = rBase + slope * py;
            float sdy = slope * dy;

            float a = dx * dx + dz * dz - sdy * sdy;
            float hb = px * dx + pz * dz - r0 * sdy;
            float c = px * px + pz * pz - r0 * r0;

            float best = maxDist + 1f;
            Vector3 bestN = default;
            bool hit = false;

            float disc = hb * hb - a * c;
            if (disc >= 0f && MathF.Abs(a) > 1e-8f)
            {
                float sqrtD = MathF.Sqrt(disc);
                float invA = 1f / a;
                float s0 = (-hb - sqrtD) * invA;
                float s1 = (-hb + sqrtD) * invA;
                if (s0 > s1) (s0, s1) = (s1, s0);

                for (int k = 0; k < 2; k++)
                {
                    float s = k == 0 ? s0 : s1;
                    if (s > 1e-4f && s <= maxDist && s < best)
                    {
                        float y = oy + dy * s;
                        if (y >= yBase && y <= yTop)
                        {
                            float hx = (ox + dx * s) - t.X;
                            float hz = (oz + dz * s) - t.Z;
                            float rAtY = rBase + slope * (y - yBase);
                            Vector3 n = new(hx, -slope * rAtY, hz);
                            float lenSq = n.LengthSquared();
                            best = s;
                            bestN = lenSq > 1e-8f ? n / MathF.Sqrt(lenSq) : new Vector3(0f, 1f, 0f);
                            hit = true;
                            break;
                        }
                    }
                }
            }

            if (MathF.Abs(dy) > 1e-6f)
            {
                float sTop = (yTop - oy) / dy;
                if (sTop > 1e-4f && sTop <= maxDist && sTop < best)
                {
                    float hx = px + dx * sTop;
                    float hz = pz + dz * sTop;
                    if (hx * hx + hz * hz <= rTop * rTop)
                    {
                        best = sTop;
                        bestN = new Vector3(0f, 1f, 0f);
                        hit = true;
                    }
                }
                float sBot = (yBase - oy) / dy;
                if (sBot > 1e-4f && sBot <= maxDist && sBot < best)
                {
                    float hx = px + dx * sBot;
                    float hz = pz + dz * sBot;
                    if (hx * hx + hz * hz <= rBase * rBase)
                    {
                        best = sBot;
                        bestN = new Vector3(0f, -1f, 0f);
                        hit = true;
                    }
                }
            }

            if (hit)
            {
                hitDist = best;
                hitNormal = bestN;
            }
            return hit;
        }

        private bool BuildTileTrunkCollisionMeshCore(
            int tx,
            int tz,
            bool nonTrampleableOnly,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();

            ReadOnlySpan<int> indices = _catalog.GetTileTreeIndices(tx, tz);
            if (indices.IsEmpty)
            {
                return false;
            }

            ReadOnlySpan<SionTreePlacement> trees = _catalog.AsSpan();
            for (int i = 0; i < indices.Length; i++)
            {
                ref readonly var t = ref trees[indices[i]];
                if (t.TrunkRadiusM < MinColliderTrunkRadiusM || GetState(t.TreeId) == SionTreeState.Snapped)
                {
                    continue;
                }
                if (nonTrampleableOnly && !IsNonTrampleableCollider(in t))
                {
                    continue;
                }

                AppendTrunkPrism(in t, outVerts, outIndices);
            }

            return outIndices.Count > 0;
        }

        private static void AppendTrunkPrism(in SionTreePlacement t, List<Vector3> outVerts, List<int> outIndices)
        {
            Span<TreeStemWorld> stems = stackalloc TreeStemWorld[MaxStemsPerTree];
            int stemCount = GetTreeStems(in t, stems);
            for (int st = 0; st < stemCount; st++)
            {
                ref readonly var stem = ref stems[st];
                float rBase = stem.TrunkRadiusM * 1.10f;
                float rTop = stem.TrunkRadiusM * 0.65f;
                float yBase = t.Y - 1.0f;
                float yTop = t.Y + MathF.Min(stem.HeightM * 0.55f, 7.5f);
                EmitTaperedHexPrism(stem.X, yBase, yTop, stem.Z, rBase, rTop, t.Yaw, outVerts, outIndices);
            }
        }

        private static void EmitTaperedHexPrism(
            float x,
            float yBase,
            float yTop,
            float z,
            float rBase,
            float rTop,
            float yaw,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            const int sides = 6;
            int baseVert = outVerts.Count;

            for (int s = 0; s < sides; s++)
            {
                float ang = MathF.Tau * s / sides + yaw;
                float ca = MathF.Cos(ang);
                float sa = MathF.Sin(ang);
                outVerts.Add(new Vector3(x + ca * rBase, yBase, z + sa * rBase));
            }
            for (int s = 0; s < sides; s++)
            {
                float ang = MathF.Tau * s / sides + yaw;
                float ca = MathF.Cos(ang);
                float sa = MathF.Sin(ang);
                outVerts.Add(new Vector3(x + ca * rTop, yTop, z + sa * rTop));
            }

            // 6-sided tapered prism (outward CCW)
            for (int s = 0; s < sides; s++)
            {
                int sn = (s + 1) % sides;
                int b0 = baseVert + s;
                int b1 = baseVert + sn;
                int t0 = baseVert + sides + s;
                int t1 = baseVert + sides + sn;
                outIndices.Add(b0); outIndices.Add(t0); outIndices.Add(t1);
                outIndices.Add(b0); outIndices.Add(t1); outIndices.Add(b1);
            }
            // Top cap
            for (int s = 1; s < sides - 1; s++)
            {
                outIndices.Add(baseVert + sides);
                outIndices.Add(baseVert + sides + s + 1);
                outIndices.Add(baseVert + sides + s);
            }
            // Bottom cap
            for (int s = 1; s < sides - 1; s++)
            {
                outIndices.Add(baseVert);
                outIndices.Add(baseVert + s);
                outIndices.Add(baseVert + s + 1);
            }
        }

        public static void GetTileRange(
            float worldX,
            float worldZ,
            float radiusMeters,
            out int minTx,
            out int maxTx,
            out int minTz,
            out int maxTz)
        {
            float r = MathF.Max(0f, radiusMeters);
            minTx = Math.Clamp((int)MathF.Floor((worldX - r + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1);
            maxTx = Math.Clamp((int)MathF.Floor((worldX + r + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1);
            minTz = Math.Clamp((int)MathF.Floor((worldZ - r + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1);
            maxTz = Math.Clamp((int)MathF.Floor((worldZ + r + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, SionTreeCatalog.TileGrid - 1);
        }
    }
}
