using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;

namespace RustToDust.Core
{
    [MessagePackObject]
    public sealed class TerrainScarEntry
    {
        [Key(0)] public byte Kind { get; set; }
        [Key(1)] public float X { get; set; }
        [Key(2)] public float Z { get; set; }
        [Key(3)] public float Radius { get; set; }
        [Key(4)] public float Depth { get; set; }
        [Key(5)] public float Yaw { get; set; }
        [Key(6)] public uint Rgb8 { get; set; }
        [Key(7), CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class WallCellScarEntry
    {
        [Key(0)] public ushort BldgId { get; set; }
        [Key(1)] public byte ZoneIndex { get; set; }
        [Key(2)] public byte SegIndex { get; set; }
        [Key(3)] public short CellU { get; set; }
        [Key(4)] public short CellV { get; set; }
        [Key(5)] public byte[] MissingMask11 { get; set; } = Array.Empty<byte>();
        [Key(6), CultElementId] public string ElementId { get; set; } = string.Empty;
        [Key(7)] public byte MemberKind { get; set; }
    }

    [MessagePackObject]
    public sealed class BuildingScarEntry
    {
        [Key(0)] public ushort BldgId { get; set; }
        [Key(1)] public ulong CollapsedMask { get; set; }
        [Key(2)] public ulong DamagedMask { get; set; }
        [Key(3), CultElementId(nameof(BldgId))] public string ElementId { get; set; } = string.Empty;
        [Key(4)] public List<WallCellScarEntry>? DecomposedCells { get; set; }
    }

    [MessagePackObject]
    public sealed class TreeScarEntry
    {
        [Key(0)] public ushort TreeId { get; set; }
        [Key(1)] public byte State { get; set; }
        [Key(2), CultElementId(nameof(TreeId))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class FloodlightScarEntry
    {
        [Key(0)] public ushort TowerId { get; set; }
        [Key(1)] public byte State { get; set; }
        [Key(2)] public float CollapseYaw { get; set; }
        [Key(3), CultElementId(nameof(TowerId))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class CuratedPropScarEntry
    {
        [Key(0)] public ushort PropId { get; set; }
        [Key(1)] public byte State { get; set; }
        [Key(2), CultElementId(nameof(PropId))] public string ElementId { get; set; } = string.Empty;
    }

    [CultDocument("rtd.arena_scar_ledger", "1"), MessagePackObject]
    public sealed class ArenaScarLedgerSnapshot
    {
        [CultName, Key(0)] public string AssetFingerprint { get; set; } = string.Empty;
        [Key(1)] public List<TerrainScarEntry> Terrain { get; set; } = new();
        [Key(2)] public List<BuildingScarEntry> Buildings { get; set; } = new();
        [Key(3)] public List<TreeScarEntry> Trees { get; set; } = new();
        [Key(4)] public uint LedgerRevision { get; set; }
        [Key(5)] public List<FloodlightScarEntry>? Floodlights { get; set; }
        [Key(6)] public List<CuratedPropScarEntry>? CuratedProps { get; set; }
    }

    public sealed class ArenaScarLedger
    {
        public const int MaxPersistentTerrainScars = 4096;
        public const float CraterCoalesceRadiusMeters = TerrainField.CraterCoalesceRadiusMeters;

        private readonly List<TerrainScarEntry> _terrain = new();
        private readonly Dictionary<ushort, BuildingScarEntry> _buildings = new();
        private readonly Dictionary<ushort, TreeScarEntry> _trees = new();
        private readonly Dictionary<ushort, FloodlightScarEntry> _floodlights = new();
        private readonly Dictionary<ushort, CuratedPropScarEntry> _curatedProps = new();

        public ArenaScarLedger(string assetFingerprint = "")
        {
            AssetFingerprint = assetFingerprint;
        }

        public string AssetFingerprint { get; set; }
        public uint LedgerRevision { get; private set; }
        public bool IsDirty { get; set; }
        public IReadOnlyList<TerrainScarEntry> Terrain => _terrain;
        public IReadOnlyDictionary<ushort, BuildingScarEntry> Buildings => _buildings;
        public IReadOnlyDictionary<ushort, TreeScarEntry> Trees => _trees;
        public IReadOnlyDictionary<ushort, FloodlightScarEntry> Floodlights => _floodlights;
        public IReadOnlyDictionary<ushort, CuratedPropScarEntry> CuratedProps => _curatedProps;

        public void RecordTerrainStamp(TerrainStampEvent stamp) =>
            RecordTerrainStamp(stamp.Kind, stamp.X, stamp.Z, stamp.Radius, stamp.Depth, stamp.Yaw);

        public void RecordTerrainStamp(byte kind, float x, float z, float radius, float depth, float yaw, uint rgb8 = 0)
        {
            var stampKind = (TerrainStampKind)kind;
            if (stampKind == TerrainStampKind.Track)
            {
                return;
            }

            if (stampKind == TerrainStampKind.Crater)
            {
                radius = Math.Clamp(radius, 1.2f, 16f);
                depth = Math.Clamp(MathF.Abs(depth), 0.15f, 4.5f);
            }

            float coalesceSq = CraterCoalesceRadiusMeters * CraterCoalesceRadiusMeters;
            if (stampKind == TerrainStampKind.Crater || stampKind == TerrainStampKind.Scorch)
            {
                for (int i = _terrain.Count - 1; i >= 0; i--)
                {
                    var existing = _terrain[i];
                    if (existing.Kind != kind)
                    {
                        continue;
                    }
                    float dx = existing.X - x;
                    float dz = existing.Z - z;
                    if (dx * dx + dz * dz < coalesceSq)
                    {
                        existing.Radius = MathF.Max(existing.Radius, radius);
                        existing.Depth = MathF.Max(existing.Depth, depth);
                        LedgerRevision++;
                        IsDirty = true;
                        return;
                    }
                }
            }

            if (_terrain.Count >= MaxPersistentTerrainScars)
            {
                int evictIdx = -1;
                for (int i = 0; i < _terrain.Count; i++)
                {
                    if (_terrain[i].Kind == (byte)TerrainStampKind.Scorch)
                    {
                        evictIdx = i;
                        break;
                    }
                }
                _terrain.RemoveAt(evictIdx >= 0 ? evictIdx : 0);
            }

            _terrain.Add(new TerrainScarEntry
            {
                Kind = kind,
                X = x,
                Z = z,
                Radius = radius,
                Depth = depth,
                Yaw = yaw,
                Rgb8 = rgb8
            });
            LedgerRevision++;
            IsDirty = true;
        }

        public void RecordBuildingState(ushort bldgId, ulong collapsedMask, ulong damagedMask)
        {
            _buildings.TryGetValue(bldgId, out var existing);
            bool hasCells = existing?.DecomposedCells is { Count: > 0 };
            if (collapsedMask == 0UL && damagedMask == 0UL && !hasCells)
            {
                if (_buildings.Remove(bldgId))
                {
                    LedgerRevision++;
                    IsDirty = true;
                }
                return;
            }
            if (existing is not null &&
                existing.CollapsedMask == collapsedMask &&
                existing.DamagedMask == damagedMask)
            {
                return;
            }
            _buildings[bldgId] = new BuildingScarEntry
            {
                BldgId = bldgId,
                CollapsedMask = collapsedMask,
                DamagedMask = damagedMask,
                DecomposedCells = existing?.DecomposedCells
            };
            LedgerRevision++;
            IsDirty = true;
        }

        public void RecordWallCellState(in WallCellKey key, ulong missingLo, ulong missingHi)
        {
            if (!_buildings.TryGetValue(key.BuildingId, out var entry))
            {
                entry = new BuildingScarEntry
                {
                    BldgId = key.BuildingId,
                    DecomposedCells = new List<WallCellScarEntry>(4)
                };
                _buildings[key.BuildingId] = entry;
            }
            entry.DecomposedCells ??= new List<WallCellScarEntry>(4);

            var cellState = new WallCellState(key, missingLo, missingHi);
            byte[] packed = cellState.PackMissing11Bytes();

            for (int i = 0; i < entry.DecomposedCells.Count; i++)
            {
                var c = entry.DecomposedCells[i];
                if (c.ZoneIndex == key.ZoneIndex &&
                    c.SegIndex == key.SegIndex &&
                    c.CellU == key.CellU &&
                    c.CellV == key.CellV &&
                    c.MemberKind == key.MemberKind)
                {
                    if (c.MissingMask11.AsSpan().SequenceEqual(packed))
                    {
                        return;
                    }
                    c.MissingMask11 = packed;
                    LedgerRevision++;
                    IsDirty = true;
                    return;
                }
            }

            entry.DecomposedCells.Add(new WallCellScarEntry
            {
                BldgId = key.BuildingId,
                ZoneIndex = key.ZoneIndex,
                SegIndex = key.SegIndex,
                CellU = key.CellU,
                CellV = key.CellV,
                MissingMask11 = packed,
                MemberKind = key.MemberKind
            });
            LedgerRevision++;
            IsDirty = true;
        }

        public void RecordTreeState(ushort treeId, byte state)
        {
            if (_trees.TryGetValue(treeId, out var existing) && existing.State == state)
            {
                return;
            }
            _trees[treeId] = new TreeScarEntry
            {
                TreeId = treeId,
                State = state
            };
            LedgerRevision++;
            IsDirty = true;
        }

        public void RecordFloodlightState(ushort towerId, byte state, float collapseYaw)
        {
            if (_floodlights.TryGetValue(towerId, out var existing) &&
                existing.State == state &&
                MathF.Abs(existing.CollapseYaw - collapseYaw) < 1e-4f)
            {
                return;
            }
            _floodlights[towerId] = new FloodlightScarEntry
            {
                TowerId = towerId,
                State = state,
                CollapseYaw = collapseYaw
            };
            LedgerRevision++;
            IsDirty = true;
        }

        public void RecordCuratedPropState(ushort propId, byte state)
        {
            if (_curatedProps.TryGetValue(propId, out var existing) && existing.State == state)
            {
                return;
            }
            _curatedProps[propId] = new CuratedPropScarEntry
            {
                PropId = propId,
                State = state
            };
            LedgerRevision++;
            IsDirty = true;
        }

        public void Clear()
        {
            _terrain.Clear();
            _buildings.Clear();
            _trees.Clear();
            _floodlights.Clear();
            _curatedProps.Clear();
            LedgerRevision++;
            IsDirty = true;
        }

        public ArenaScarLedgerSnapshot ToSnapshot()
        {
            var snap = new ArenaScarLedgerSnapshot
            {
                AssetFingerprint = AssetFingerprint,
                LedgerRevision = LedgerRevision,
                Terrain = new List<TerrainScarEntry>(_terrain.Count),
                Buildings = new List<BuildingScarEntry>(_buildings.Count),
                Trees = new List<TreeScarEntry>(_trees.Count),
                Floodlights = _floodlights.Count > 0 ? new List<FloodlightScarEntry>(_floodlights.Count) : null,
                CuratedProps = _curatedProps.Count > 0 ? new List<CuratedPropScarEntry>(_curatedProps.Count) : null
            };
            for (int i = 0; i < _terrain.Count; i++)
            {
                var t = _terrain[i];
                snap.Terrain.Add(new TerrainScarEntry
                {
                    Kind = t.Kind,
                    X = t.X,
                    Z = t.Z,
                    Radius = t.Radius,
                    Depth = t.Depth,
                    Yaw = t.Yaw,
                    Rgb8 = t.Rgb8
                });
            }
            foreach (var b in _buildings.Values)
            {
                snap.Buildings.Add(new BuildingScarEntry
                {
                    BldgId = b.BldgId,
                    CollapsedMask = b.CollapsedMask,
                    DamagedMask = b.DamagedMask,
                    DecomposedCells = CloneCells(b.DecomposedCells)
                });
            }
            foreach (var tr in _trees.Values)
            {
                snap.Trees.Add(new TreeScarEntry
                {
                    TreeId = tr.TreeId,
                    State = tr.State
                });
            }
            if (snap.Floodlights is not null)
            {
                foreach (var fl in _floodlights.Values)
                {
                    snap.Floodlights.Add(new FloodlightScarEntry
                    {
                        TowerId = fl.TowerId,
                        State = fl.State,
                        CollapseYaw = fl.CollapseYaw
                    });
                }
            }
            if (snap.CuratedProps is not null)
            {
                foreach (var cp in _curatedProps.Values)
                {
                    snap.CuratedProps.Add(new CuratedPropScarEntry
                    {
                        PropId = cp.PropId,
                        State = cp.State
                    });
                }
            }
            return snap;
        }

        public void LoadFromSnapshot(ArenaScarLedgerSnapshot snapshot)
        {
            _terrain.Clear();
            _buildings.Clear();
            _trees.Clear();
            _floodlights.Clear();
            _curatedProps.Clear();

            if (!string.IsNullOrEmpty(AssetFingerprint) &&
                !string.Equals(snapshot.AssetFingerprint, AssetFingerprint, StringComparison.Ordinal))
            {
                return;
            }

            for (int i = 0; i < snapshot.Terrain.Count && i < MaxPersistentTerrainScars; i++)
            {
                var t = snapshot.Terrain[i];
                _terrain.Add(new TerrainScarEntry
                {
                    Kind = t.Kind,
                    X = t.X,
                    Z = t.Z,
                    Radius = t.Radius,
                    Depth = t.Depth,
                    Yaw = t.Yaw,
                    Rgb8 = t.Rgb8
                });
            }
            for (int i = 0; i < snapshot.Buildings.Count; i++)
            {
                var b = snapshot.Buildings[i];
                _buildings[b.BldgId] = new BuildingScarEntry
                {
                    BldgId = b.BldgId,
                    CollapsedMask = b.CollapsedMask,
                    DamagedMask = b.DamagedMask,
                    DecomposedCells = CloneCells(b.DecomposedCells)
                };
            }
            for (int i = 0; i < snapshot.Trees.Count; i++)
            {
                var tr = snapshot.Trees[i];
                _trees[tr.TreeId] = new TreeScarEntry
                {
                    TreeId = tr.TreeId,
                    State = tr.State
                };
            }
            if (snapshot.Floodlights is not null)
            {
                for (int i = 0; i < snapshot.Floodlights.Count; i++)
                {
                    var fl = snapshot.Floodlights[i];
                    _floodlights[fl.TowerId] = new FloodlightScarEntry
                    {
                        TowerId = fl.TowerId,
                        State = fl.State,
                        CollapseYaw = fl.CollapseYaw
                    };
                }
            }
            if (snapshot.CuratedProps is not null)
            {
                for (int i = 0; i < snapshot.CuratedProps.Count; i++)
                {
                    var cp = snapshot.CuratedProps[i];
                    _curatedProps[cp.PropId] = new CuratedPropScarEntry
                    {
                        PropId = cp.PropId,
                        State = cp.State
                    };
                }
            }
            LedgerRevision = snapshot.LedgerRevision;
            IsDirty = false;
        }

        public void ApplyToTerrain(TerrainField terrain)
        {
            for (int i = 0; i < _terrain.Count; i++)
            {
                var t = _terrain[i];
                switch ((TerrainStampKind)t.Kind)
                {
                    case TerrainStampKind.Crater:
                        terrain.StampCrater(t.X, t.Z, t.Radius, t.Depth);
                        break;
                    case TerrainStampKind.Scorch:
                        terrain.StampScorch(t.X, t.Z, t.Radius);
                        break;
                    case TerrainStampKind.Rubble:
                        terrain.StampRubble(t.X, t.Z, t.Radius, t.Depth, t.Yaw);
                        break;
                    case TerrainStampKind.RubbleTalus:
                        terrain.StampRubbleTalus(t.X, t.Z, t.Radius, t.Depth, t.Yaw);
                        break;
                }
            }
        }

        private static List<WallCellScarEntry>? CloneCells(List<WallCellScarEntry>? src)
        {
            if (src is null || src.Count == 0)
            {
                return null;
            }
            var dst = new List<WallCellScarEntry>(src.Count);
            for (int i = 0; i < src.Count; i++)
            {
                var c = src[i];
                dst.Add(new WallCellScarEntry
                {
                    BldgId = c.BldgId,
                    ZoneIndex = c.ZoneIndex,
                    SegIndex = c.SegIndex,
                    CellU = c.CellU,
                    CellV = c.CellV,
                    MissingMask11 = c.MissingMask11.Length > 0 ? (byte[])c.MissingMask11.Clone() : Array.Empty<byte>(),
                    ElementId = c.ElementId,
                    MemberKind = c.MemberKind
                });
            }
            return dst;
        }

        public static byte[] CompressSnapshot(ArenaScarLedgerSnapshot snapshot)
        {
            byte[] raw = MessagePackSerializer.Serialize(snapshot);
            using var ms = new MemoryStream();
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            return ms.ToArray();
        }

        public static ArenaScarLedgerSnapshot DecompressSnapshot(byte[] compressed)
        {
            using var src = new MemoryStream(compressed);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            zlib.CopyTo(dst);
            return MessagePackSerializer.Deserialize<ArenaScarLedgerSnapshot>(dst.ToArray());
        }
    }

    public static class ArenaScarLedgerStore
    {
        public static CultDocumentRegistry Registry { get; } =
            CultDocumentRegistry.ForTypes(new[] { typeof(ArenaScarLedgerSnapshot) });

        public static CultRecordKey LedgerKey(string profile = "default") => new("scars:" + profile);

        public static string GetDefaultPath(ArenaMapKind mapKind, string profile = "default")
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = AppContext.BaseDirectory;
            }
            string mapTag = mapKind == ArenaMapKind.Sion ? "sion" : "desert";
            string safeProfile = string.IsNullOrWhiteSpace(profile) ? "default" : profile.Trim();
            return Path.Combine(baseDir, "RustToDust", "scars", $"{mapTag}_scars_{safeProfile}.cultcache");
        }

        public static CultCache Open(string path, bool writable = false)
        {
            var options = new CultCacheOpenOptions
            {
                Registry = Registry,
                ReadOnly = !writable,
                FlushOnDispose = false,
                StoreFlushOnDispose = false,
                UseDirectoryStore = false
            };
            return CultCacheMessagePack.Create(path, options);
        }

        public static ArenaScarLedgerSnapshot Load(string path, string expectedAssetFingerprint)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new ArenaScarLedgerSnapshot { AssetFingerprint = expectedAssetFingerprint };
            }

            try
            {
                using var cache = Open(path, writable: false);
                var records = cache.GetAll<ArenaScarLedgerSnapshot>().ToArray();
                if (records.Length == 0)
                {
                    return new ArenaScarLedgerSnapshot { AssetFingerprint = expectedAssetFingerprint };
                }

                var snap = records[0];
                if (!string.IsNullOrEmpty(expectedAssetFingerprint) &&
                    !string.Equals(snap.AssetFingerprint, expectedAssetFingerprint, StringComparison.Ordinal))
                {
                    return new ArenaScarLedgerSnapshot { AssetFingerprint = expectedAssetFingerprint };
                }
                return snap;
            }
            catch
            {
                return new ArenaScarLedgerSnapshot { AssetFingerprint = expectedAssetFingerprint };
            }
        }

        public static void Save(string path, ArenaScarLedgerSnapshot snapshot, string profile = "default")
        {
            if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path cannot be empty.", nameof(path));

            string fullPath = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(dir);

            string workspace = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string tempFile = Path.Combine(workspace, "scars.cultcache");
            try
            {
                Directory.CreateDirectory(workspace);
                using (var cache = Open(tempFile, writable: true))
                {
                    cache.UpsertAsync(typeof(ArenaScarLedgerSnapshot), snapshot, LedgerKey(profile)).GetAwaiter().GetResult();
                    cache.FlushAsync().GetAwaiter().GetResult();
                }

                if (File.Exists(fullPath))
                {
                    File.Replace(tempFile, fullPath, null);
                }
                else
                {
                    File.Move(tempFile, fullPath);
                }
            }
            finally
            {
                if (Directory.Exists(workspace))
                {
                    Directory.Delete(workspace, recursive: true);
                }
            }
        }
    }
}
