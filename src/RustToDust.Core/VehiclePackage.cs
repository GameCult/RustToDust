using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;

namespace RustToDust.Core
{
    [CultDocument("rtd.vehicle_package", "1"), MessagePackObject]
    public sealed class VehiclePackage
    {
        [CultName, Key(0)] public string Id { get; set; } = string.Empty;
        [Key(1)] public string Name { get; set; } = string.Empty;
        [Key(2)] public string VehicleClass { get; set; } = string.Empty;
        [Key(3)] public MobilityKind Mobility { get; set; }
        [Key(4)] public GridPlane Plane { get; set; }
        [Key(5)] public int GridWidth { get; set; }
        [Key(6)] public int GridHeight { get; set; }
        [Key(7)] public string[] Mask { get; set; } = Array.Empty<string>();
        [Key(8)] public float MassKg { get; set; }
        [Key(9)] public float MaxSpeed { get; set; }
        [Key(10)] public float TurnRate { get; set; }
        [Key(11)] public float ThrustNewtons { get; set; }
        [Key(12)] public float HoverMaxAltitudeM { get; set; }
        [Key(13)] public float ArmorPerCell { get; set; }
        [Key(14)] public float Conductivity { get; set; }
        [Key(15)] public int CargoCapacity { get; set; }
        [Key(16)] public float HalfWidth { get; set; }
        [Key(17)] public float HalfHeight { get; set; }
        [Key(18)] public float HalfLength { get; set; }
        [Key(19)] public string ModelAsset { get; set; } = string.Empty;
        [Key(20)] public Dictionary<string, string> DefaultLoadout { get; set; } = new();
        [Key(21)] public List<VehicleHardpointRecord> Hardpoints { get; set; } = new();
        [Key(22)] public List<VehicleJointRecord> Joints { get; set; } = new();
        [Key(23)] public VehicleMechanismsRecord? Mechanisms { get; set; }
        [Key(24)] public List<VehiclePartCellRecord> PartCells { get; set; } = new();
        [Key(25)] public float BaseCellThermalMass { get; set; } = 12f;

        public ChassisSpec ToChassisSpec()
        {
            bool[] boolMask = ParseMaskRows(Mask, GridWidth, GridHeight);
            var hps = new HardpointSpec[Hardpoints.Count];
            for (int i = 0; i < Hardpoints.Count; i++)
            {
                var hp = Hardpoints[i];
                hps[i] = new HardpointSpec(
                    Id: hp.Id,
                    Kind: hp.Kind,
                    X: hp.X,
                    Y: hp.Y,
                    Width: hp.W,
                    Height: hp.H,
                    ArmorBonus: hp.ArmorBonus,
                    MinPitchDeg: hp.MinPitchDeg,
                    MaxPitchDeg: hp.MaxPitchDeg,
                    IsWideArc: hp.IsWideArc);
            }

            return new ChassisSpec(
                Id: Id,
                Name: Name,
                Plane: Plane,
                Width: GridWidth,
                Height: GridHeight,
                Mask: boolMask,
                Hardpoints: hps,
                HullConductivity: Conductivity,
                BaseCellThermalMass: BaseCellThermalMass,
                BaseCellArmor: ArmorPerCell,
                MassKg: MassKg,
                BaseThrust: ThrustNewtons,
                BaseTurnRate: TurnRate,
                MaxSpeed: MaxSpeed,
                HalfWidth: HalfWidth,
                HalfHeight: HalfHeight,
                HalfLength: HalfLength,
                CargoCapacity: CargoCapacity,
                Mobility: Mobility,
                HoverMaxAltitudeM: HoverMaxAltitudeM,
                VehicleClass: VehicleClass);
        }

        public static bool[] ParseMaskRows(string[] rows, int width, int height)
        {
            if (rows.Length != height)
            {
                throw new InvalidOperationException($"Mask row count {rows.Length} != GridHeight {height}.");
            }

            var mask = new bool[width * height];
            for (int y = 0; y < height; y++)
            {
                if (rows[y].Length != width)
                {
                    throw new InvalidOperationException($"Mask row {y} length {rows[y].Length} != GridWidth {width}.");
                }
                for (int x = 0; x < width; x++)
                {
                    mask[y * width + x] = rows[y][x] == '#';
                }
            }
            return mask;
        }
    }

    [MessagePackObject]
    public sealed class VehicleHardpointRecord
    {
        [Key(0)] public string Id { get; set; } = string.Empty;
        [Key(1)] public string AnchorId { get; set; } = string.Empty;
        [Key(2)] public HardpointKind Kind { get; set; }
        [Key(3)] public int X { get; set; }
        [Key(4)] public int Y { get; set; }
        [Key(5)] public int W { get; set; }
        [Key(6)] public int H { get; set; }
        [Key(7)] public float MinPitchDeg { get; set; }
        [Key(8)] public float MaxPitchDeg { get; set; }
        [Key(9)] public bool IsWideArc { get; set; }
        [Key(10)] public float ArmorBonus { get; set; }
        [Key(11), CultElementId(nameof(Id))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class VehicleJointRecord
    {
        [Key(0)] public string Id { get; set; } = string.Empty;
        [Key(1)] public string NodeName { get; set; } = string.Empty;
        [Key(2)] public float[] Axis { get; set; } = Array.Empty<float>();
        [Key(3)] public float MinVal { get; set; }
        [Key(4)] public float MaxVal { get; set; }
        [Key(5), CultElementId(nameof(Id))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class VehiclePartCellRecord
    {
        [Key(0)] public string NodeName { get; set; } = string.Empty;
        [Key(1)] public int CellX { get; set; }
        [Key(2)] public int CellY { get; set; }
        [Key(3)] public string Kind { get; set; } = string.Empty;
        [Key(4), CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class VehicleMechanismsRecord
    {
        [Key(0)] public string Frame { get; set; } = string.Empty;
        [Key(1)] public float[] RootOrigin { get; set; } = Array.Empty<float>();
        [Key(2)] public List<MechanismDofRecord> Dofs { get; set; } = new();
        [Key(3)] public List<MechanismRamRecord> Rams { get; set; } = new();
        [Key(4)] public List<MechanismScissorRecord> Scissors { get; set; } = new();
        [Key(5)] public List<MechanismStrutRecord> Struts { get; set; } = new();
    }

    [MessagePackObject]
    public sealed class MechanismDofRecord
    {
        [Key(0)] public string Name { get; set; } = string.Empty;
        [Key(1)] public int Parent { get; set; }
        [Key(2)] public string Kind { get; set; } = string.Empty;
        [Key(3)] public string? Mechanism { get; set; }
        [Key(4)] public string? Side { get; set; }
        [Key(5)] public float[] Origin { get; set; } = Array.Empty<float>();
        [Key(6)] public float[] Axis { get; set; } = Array.Empty<float>();
        [Key(7)] public float Lo { get; set; }
        [Key(8)] public float Hi { get; set; }
        [Key(9)] public int Depth { get; set; }
        [Key(10)] public string? StoppedBy { get; set; }
        [Key(11)] public float? ComplianceDampingRatio { get; set; }
        [Key(12)] public float? ComplianceHertz { get; set; }
        [Key(13), CultElementId(nameof(Name))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class MechanismRamRecord
    {
        [Key(0)] public string Name { get; set; } = string.Empty;
        [Key(1)] public string BarrelBone { get; set; } = string.Empty;
        [Key(2)] public string RodBone { get; set; } = string.Empty;
        [Key(3)] public string[] Spans { get; set; } = Array.Empty<string>();
        [Key(4)] public float Bore { get; set; }
        [Key(5)] public float Body { get; set; }
        [Key(6)] public float Inner { get; set; }
        [Key(7)] public float Extension { get; set; }
        [Key(8)] public float Rest { get; set; }
        [Key(9)] public float[] Stroke { get; set; } = Array.Empty<float>();
        [Key(10)] public int? AParentDof { get; set; }
        [Key(11)] public float[]? APos { get; set; }
        [Key(12)] public int? BParentDof { get; set; }
        [Key(13)] public float[]? BPos { get; set; }
        [Key(14)] public float[]? PinDir { get; set; }
        [Key(15), CultElementId(nameof(Name))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class MechanismScissorRecord
    {
        [Key(0)] public string Name { get; set; } = string.Empty;
        [Key(1)] public string UpperBone { get; set; } = string.Empty;
        [Key(2)] public string LowerBone { get; set; } = string.Empty;
        [Key(3)] public float Arm { get; set; }
        [Key(4)] public int? AParentDof { get; set; }
        [Key(5)] public float[]? APos { get; set; }
        [Key(6)] public int? BParentDof { get; set; }
        [Key(7)] public float[]? BPos { get; set; }
        [Key(8)] public float[]? OutDir { get; set; }
        [Key(9), CultElementId(nameof(Name))] public string ElementId { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class MechanismStrutRecord
    {
        [Key(0)] public string Name { get; set; } = string.Empty;
        [Key(1)] public string? Side { get; set; }
        [Key(2)] public string Dof { get; set; } = string.Empty;
        [Key(3)] public float Travel { get; set; }
        [Key(4)] public float Hertz { get; set; }
        [Key(5)] public float DampingRatio { get; set; }
        [Key(6), CultElementId(nameof(Name))] public string ElementId { get; set; } = string.Empty;
    }

    public static class VehiclePackageStore
    {
        public static CultDocumentRegistry Registry { get; } =
            CultDocumentRegistry.ForTypes(new[] { typeof(VehiclePackage) });

        public static CultRecordKey PackageKey(string id) => new("vehicle:" + id);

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

        public static VehiclePackage Read(string path)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Vehicle package archive not found: {path}", path);
            }

            using var cache = Open(path, writable: false);
            var records = cache.GetAll<VehiclePackage>().ToArray();
            if (records.Length != 1)
            {
                throw new InvalidOperationException($"{path} must contain exactly 1 VehiclePackage record, found {records.Length}.");
            }

            var pkg = records[0];
            Validate(pkg, path);
            return pkg;
        }

        public static void Write(string path, VehiclePackage pkg)
        {
            if (pkg is null) throw new ArgumentNullException(nameof(pkg));
            Validate(pkg, path);

            string fullPath = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(dir);

            string workspace = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string tempFile = Path.Combine(workspace, "vehicle.cc");
            try
            {
                Directory.CreateDirectory(workspace);
                using (var cache = Open(tempFile, writable: true))
                {
                    cache.UpsertAsync(typeof(VehiclePackage), pkg, PackageKey(pkg.Id)).GetAwaiter().GetResult();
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

        public static void Validate(VehiclePackage pkg, string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(pkg.Id))
                throw new InvalidOperationException($"{sourcePath}: VehiclePackage.Id is empty.");
            if (string.IsNullOrWhiteSpace(pkg.ModelAsset))
                throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: ModelAsset is empty.");
            if (pkg.GridWidth <= 0 || pkg.GridHeight <= 0)
                throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: invalid grid dimensions {pkg.GridWidth}x{pkg.GridHeight}.");

            bool[] mask = VehiclePackage.ParseMaskRows(pkg.Mask, pkg.GridWidth, pkg.GridHeight);
            foreach (var hp in pkg.Hardpoints)
            {
                if (string.IsNullOrWhiteSpace(hp.Id) || string.IsNullOrWhiteSpace(hp.AnchorId))
                    throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: hardpoint has empty Id or AnchorId.");
                if (hp.X < 0 || hp.Y < 0 || hp.W <= 0 || hp.H <= 0 || hp.X + hp.W > pkg.GridWidth || hp.Y + hp.H > pkg.GridHeight)
                    throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: hardpoint {hp.Id} out of grid bounds.");
                for (int cy = hp.Y; cy < hp.Y + hp.H; cy++)
                {
                    for (int cx = hp.X; cx < hp.X + hp.W; cx++)
                    {
                        if (!mask[cy * pkg.GridWidth + cx])
                            throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: hardpoint {hp.Id} covers inactive cell ({cx},{cy}).");
                    }
                }
            }

            if (pkg.PartCells.Count == 0)
                throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: PartCells is empty.");

            foreach (var pc in pkg.PartCells)
            {
                if (pc.CellX < 0 || pc.CellX >= pkg.GridWidth || pc.CellY < 0 || pc.CellY >= pkg.GridHeight || !mask[pc.CellY * pkg.GridWidth + pc.CellX])
                {
                    throw new InvalidOperationException($"{sourcePath}: {pkg.Id}: PartCell '{pc.NodeName}' mapped to inactive/out-of-bounds cell ({pc.CellX},{pc.CellY}).");
                }
            }
        }
    }
}
