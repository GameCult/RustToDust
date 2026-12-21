using System;
using System.Collections.Generic;
using System.Numerics;
using Godot;
using RustToDust.Core;
using Basis = Godot.Basis;
using Color = Godot.Color;
using Transform3D = Godot.Transform3D;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustToDust.Client;

public enum RubbleBucket
{
    ConcreteSlab = 0,
    FortressStone = 1,
    MasonryBrick = 2,
    RoofSlate = 3,
    SteelBeam = 4,
    WindowTimber = 5
}

/// <summary>
/// Pooled secondary-fracture slabs, persistent rubble mounds, and optional GLB prop-part debris
/// (Cut 68c). Uses 6 slab/chunk <see cref="MultiMeshInstance3D"/> buckets + 1 mound
/// <see cref="MultiMeshInstance3D"/> bucket (7 draw calls total) and pure C# analytic kinematics
/// (zero <c>RigidBody3D</c>, zero Box3D).
/// </summary>
public partial class PersistentRubblePool : Node3D
{
    public const int BucketCount = 6;
    public const int MaxDynamicSlabs = 192;
    public const int MaxSettledChunks = 2048;
    public const int MaxRubbleMounds = 128;
    public const int MaxPropPartDebris = 32;

    public const float SlabGravityMps2 = -13.0f;
    public const float PropPartGravityMps2 = -16.0f;
    public const float SettledEvictPriorityDistM = 180f;
    public const float MoundEvictPriorityDistM = 220f;
    public const float PropPartSettleHoldSec = 6.0f;
    public const float DynamicSlabMaxFlightSec = 6.5f;

    private static readonly Aabb ArenaWideAabb = new(
        new Vector3(-1800f, -250f, -1800f),
        new Vector3(3600f, 800f, 3600f));

    private struct DynamicSlab
    {
        public bool Active;
        public ulong SpawnSeq;
        public RubbleBucket Bucket;
        public Vector3 Position;
        public Basis Rotation;
        public Vector3 Scale;
        public Vector3 Velocity;
        public Vector3 AngularVelocity;
        public Color CustomData;
        public float Age;
        public int BounceCount;
    }

    private struct SettledChunk
    {
        public RubbleBucket Bucket;
        public int BucketSlot;
        public ulong SpawnSeq;
        public Vector3 Position;
        public Transform3D Transform;
        public Color CustomData;
    }

    private struct MoundEntry
    {
        public ushort BuildingId;
        public bool HasBuildingId;
        public ulong SpawnSeq;
        public Vector3 Position;
        public float RadiusX;
        public float RadiusZ;
        public float HeightY;
        public float YawRad;
        public Transform3D Transform;
        public Color CustomData;
    }

    private struct PropPartSlot
    {
        public bool Active;
        public bool Settled;
        public ulong SpawnSeq;
        public Vector3 Position;
        public Basis Rotation;
        public Vector3 Scale;
        public Vector3 LocalCom;
        public Vector3 Velocity;
        public Vector3 AngularVelocity;
        public float HalfHeight;
        public float Age;
        public float SettledAge;
        public int BounceCount;
        public MeshInstance3D Instance;
    }

    private readonly DynamicSlab[] _dynamicSlabs = new DynamicSlab[MaxDynamicSlabs];
    private readonly List<SettledChunk> _settled = new(256);
    private readonly List<int>[] _settledByBucket = new List<int>[BucketCount];
    private readonly List<int>[] _dynamicByBucket = new List<int>[BucketCount];
    private readonly bool[] _bucketDirty = new bool[BucketCount];
    private readonly List<MoundEntry> _mounds = new(64);
    private readonly Dictionary<ushort, int> _moundByBuildingId = new(64);
    private readonly PropPartSlot[] _propParts = new PropPartSlot[MaxPropPartDebris];

    private readonly MultiMeshInstance3D[] _bucketMmis = new MultiMeshInstance3D[BucketCount];
    private readonly MultiMesh[] _bucketMms = new MultiMesh[BucketCount];
    private readonly ArrayMesh[] _bucketMeshes = new ArrayMesh[BucketCount];
    private readonly ShaderMaterial?[] _bucketMaterials = new ShaderMaterial?[BucketCount];

    private MultiMeshInstance3D? _moundMmi;
    private MultiMesh? _moundMm;
    private ArrayMesh? _moundMesh;
    private ShaderMaterial? _moundMaterial;
    private Shader? _rubbleShader;

    private bool _poolInitialized;
    private bool _moundsDirty;
    private int _dynamicCount;
    private ulong _nextSeq = 1;

    public int DynamicSlabCount => _dynamicCount;
    public int SettledChunkCount => _settled.Count;
    public int RubbleMoundCount => _mounds.Count;
    public int TotalRubbleVisualCount => _dynamicCount + _settled.Count;
    public int ActivePropPartCount
    {
        get
        {
            int c = 0;
            for (int i = 0; i < _propParts.Length; i++)
            {
                if (_propParts[i].Active) c++;
            }
            return c;
        }
    }

    public int TotalSlabsSpawnedCount { get; private set; }
    public int TotalMoundsSpawnedCount { get; private set; }
    public int TotalPropPartsSpawnedCount { get; private set; }
    public int TotalSettledEvictedCount { get; private set; }

    public PersistentRubblePool()
    {
        for (int b = 0; b < BucketCount; b++)
        {
            _settledByBucket[b] = new List<int>(64);
            _dynamicByBucket[b] = new List<int>(32);
        }
    }

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public override void _ExitTree()
    {
        ClearAll();
        for (int b = 0; b < BucketCount; b++)
        {
            if (_bucketMms[b] is not null)
            {
                _bucketMms[b].InstanceCount = 0;
                _bucketMms[b].Mesh = null;
            }
            if (_bucketMeshes[b] is not null && IsInstanceValid(_bucketMeshes[b]))
            {
                _bucketMeshes[b].Dispose();
            }
            if (_bucketMaterials[b] is not null && IsInstanceValid(_bucketMaterials[b]!))
            {
                _bucketMaterials[b]!.Dispose();
            }
        }
        if (_moundMm is not null)
        {
            _moundMm.InstanceCount = 0;
            _moundMm.Mesh = null;
        }
        if (_moundMesh is not null && IsInstanceValid(_moundMesh))
        {
            _moundMesh.Dispose();
        }
        if (_moundMaterial is not null && IsInstanceValid(_moundMaterial))
        {
            _moundMaterial.Dispose();
        }
        base._ExitTree();
    }

    public void ClearAll()
    {
        Array.Clear(_dynamicSlabs, 0, _dynamicSlabs.Length);
        _dynamicCount = 0;
        _settled.Clear();
        _mounds.Clear();
        _moundByBuildingId.Clear();
        _moundsDirty = false;
        for (int b = 0; b < BucketCount; b++)
        {
            _settledByBucket[b].Clear();
            _dynamicByBucket[b].Clear();
            _bucketDirty[b] = false;
            if (_bucketMms[b] is not null)
            {
                _bucketMms[b].VisibleInstanceCount = 0;
            }
            if (_bucketMmis[b] is not null && IsInstanceValid(_bucketMmis[b]))
            {
                _bucketMmis[b].Visible = false;
            }
        }
        if (_moundMm is not null)
        {
            _moundMm.VisibleInstanceCount = 0;
        }
        if (_moundMmi is not null && IsInstanceValid(_moundMmi))
        {
            _moundMmi.Visible = false;
        }
        for (int i = 0; i < _propParts.Length; i++)
        {
            ref var p = ref _propParts[i];
            p.Active = false;
            p.Settled = false;
            if (p.Instance is not null && IsInstanceValid(p.Instance))
            {
                p.Instance.Visible = false;
                p.Instance.Mesh = null;
            }
        }
    }

    public void SpawnSecondaryFracture(
        in AssemblySlamInfo slam,
        TerrainField? terrain,
        Vector3 camPos = default,
        bool hasCam = false)
    {
        EnsureInitialized();

        Vector3 bMin = slam.BoundsMin;
        Vector3 bMax = slam.BoundsMax;
        float spanX = Math.Clamp(bMax.X - bMin.X, 4.0f, 34.0f);
        float spanZ = Math.Clamp(bMax.Z - bMin.Z, 4.0f, 34.0f);
        float spanY = Math.Clamp(bMax.Y - bMin.Y, 3.0f, 28.0f);
        float footCenterX = 0.5f * (bMin.X + bMax.X);
        float footCenterZ = 0.5f * (bMin.Z + bMax.Z);
        if (!float.IsFinite(footCenterX) || !float.IsFinite(footCenterZ))
        {
            footCenterX = slam.SlamPosition.X;
            footCenterZ = slam.SlamPosition.Z;
        }

        int zoneCount = Math.Max(1, System.Numerics.BitOperations.PopCount(slam.ZoneMask));
        float sizeScale = Math.Clamp((spanX * spanZ * MathF.Min(spanY, 16f)) / 900f, 0.35f, 1.35f);
        float impactSpeed = Math.Clamp(slam.ImpactSpeed, 2.2f, 26f);
        uint seed = slam.CollapseSeed ^ ((uint)slam.BuildingId * 0x9E3779B9u) ^ 0x68C01001u;

        // 1. Spawn or grow the persistent jagged scree/concrete rubble mound under the footprint.
        SpawnOrGrowRubbleMound(
            slam.BuildingId,
            hasBuildingId: true,
            footCenterX,
            footCenterZ,
            spanX,
            spanZ,
            zoneCount,
            slam.MaterialClass,
            slam.DominantPaletteId,
            terrain,
            seed,
            camPos,
            hasCam);

        // 2. Spawn 4-10 large fractured slabs (1.6-4.2 m wide, 0.35-0.75 m thick)
        //    + 8-16 medium chunks (0.6-1.4 m) with analytic bounce & 4-corner rest.
        int largeCount = Math.Clamp(4 + (int)MathF.Round(sizeScale * 4.5f) + (zoneCount >= 4 ? 1 : 0), 4, 10);
        int mediumCount = Math.Clamp(8 + (int)MathF.Round(sizeScale * 6.0f) + (zoneCount >= 4 ? 2 : 0), 8, 16);

        Color baseTint = ResolveBuildingTint(slam.MaterialClass, slam.DominantPaletteId);
        Vector3 slamVel = slam.ImpactVelocity;
        if (!slamVel.IsFinite())
        {
            slamVel = Vector3.Zero;
        }
        Vector3 inheritedHoriz = new(
            Math.Clamp(slamVel.X * 0.45f, -7.5f, 7.5f),
            0f,
            Math.Clamp(slamVel.Z * 0.45f, -7.5f, 7.5f));

        RubbleBucket primaryBucket = MapMaterialToPrimaryBucket(slam.MaterialClass);
        RubbleBucket secondaryBucket = MapMaterialToSecondaryBucket(slam.MaterialClass);

        Vector3 spawnOrigin = new(
            0.55f * slam.SlamPosition.X + 0.45f * footCenterX,
            slam.SlamPosition.Y,
            0.55f * slam.SlamPosition.Z + 0.45f * footCenterZ);

        float spreadRadius = Math.Clamp(0.45f * MathF.Max(spanX, spanZ), 2.5f, 11.5f);
        float splashBase = Math.Clamp(2.8f + impactSpeed * 0.42f, 3.2f, 11.5f);

        for (int i = 0; i < largeCount; i++)
        {
            uint h = HashU32(seed ^ (uint)(i * 0x85EBCA6Bu + 17));
            float r0 = NextHashFloat(ref h);
            float r1 = NextHashFloat(ref h);
            float r2 = NextHashFloat(ref h);
            float r3 = NextHashFloat(ref h);
            float r4 = NextHashFloat(ref h);

            float ang = (i / (float)largeCount) * MathF.Tau + (r0 - 0.5f) * 0.75f;
            Vector3 outDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
            float offDist = (0.20f + r1 * 0.75f) * spreadRadius;
            float px = spawnOrigin.X + outDir.X * offDist;
            float pz = spawnOrigin.Z + outDir.Z * offDist;
            float gy = terrain is not null ? terrain.SampleHeight(px, pz) : slam.SlamPosition.Y;
            float py = MathF.Max(gy + 0.45f, spawnOrigin.Y + 0.4f + r2 * 2.2f);

            float wX = 1.6f + r0 * 2.6f; // 1.6 - 4.2 m
            float wZ = 1.6f + r1 * 2.4f; // 1.6 - 4.0 m
            float thickY = 0.35f + r2 * 0.40f; // 0.35 - 0.75 m

            RubbleBucket bucket = (i % 5 == 4) ? secondaryBucket : primaryBucket;
            if (bucket == RubbleBucket.SteelBeam)
            {
                wX = 2.0f + r0 * 2.2f;
                thickY = 0.35f + r2 * 0.25f;
                wZ = 0.45f + r1 * 0.35f;
            }

            Vector3 vel = inheritedHoriz
                + outDir * (splashBase * (0.55f + 0.65f * r3))
                + new Vector3(0f, 2.2f + impactSpeed * 0.28f + r4 * 2.6f, 0f);
            Vector3 angVel = new(
                (r0 - 0.5f) * 3.8f,
                (r1 - 0.5f) * 3.2f,
                (r2 - 0.5f) * 3.8f);
            Basis rot = Basis.FromEuler(new Vector3((r3 - 0.5f) * 0.9f, r4 * MathF.Tau, (r0 - 0.5f) * 0.9f));

            float shade = 0.84f + r3 * 0.28f;
            Color custom = new(
                Math.Clamp(baseTint.R * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.G * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.B * shade, 0.04f, 1.0f),
                0.28f + r4 * 0.46f);

            SpawnDynamicSlab(bucket, new Vector3(px, py, pz), rot, new Vector3(wX, thickY, wZ), vel, angVel, custom, terrain, camPos, hasCam);
        }

        for (int i = 0; i < mediumCount; i++)
        {
            uint h = HashU32(seed ^ (uint)((i + 64) * 0xC2B2AE35u + 91));
            float r0 = NextHashFloat(ref h);
            float r1 = NextHashFloat(ref h);
            float r2 = NextHashFloat(ref h);
            float r3 = NextHashFloat(ref h);
            float r4 = NextHashFloat(ref h);

            float ang = (i / (float)mediumCount) * MathF.Tau + (r0 - 0.5f) * 0.85f;
            Vector3 outDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
            float offDist = (0.15f + r1 * 0.90f) * spreadRadius;
            float px = spawnOrigin.X + outDir.X * offDist;
            float pz = spawnOrigin.Z + outDir.Z * offDist;
            float gy = terrain is not null ? terrain.SampleHeight(px, pz) : slam.SlamPosition.Y;
            float py = MathF.Max(gy + 0.35f, spawnOrigin.Y + 0.3f + r2 * 2.5f);

            float sX = 0.6f + r0 * 0.8f; // 0.6 - 1.4 m
            float sZ = 0.6f + r1 * 0.8f;
            float sY = 0.38f + r2 * 0.48f;

            RubbleBucket bucket = (i % 4) switch
            {
                0 => primaryBucket,
                1 => primaryBucket,
                2 => secondaryBucket,
                _ => RubbleBucket.WindowTimber
            };

            Vector3 vel = inheritedHoriz
                + outDir * (splashBase * (0.75f + 0.85f * r3))
                + new Vector3(0f, 3.0f + impactSpeed * 0.34f + r4 * 3.6f, 0f);
            Vector3 angVel = new(
                (r0 - 0.5f) * 6.5f,
                (r1 - 0.5f) * 5.8f,
                (r2 - 0.5f) * 6.5f);
            Basis rot = Basis.FromEuler(new Vector3(r3 * MathF.Tau, r4 * MathF.Tau, r0 * MathF.Tau));

            float shade = 0.78f + r3 * 0.34f;
            Color custom = new(
                Math.Clamp(baseTint.R * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.G * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.B * shade, 0.04f, 1.0f),
                0.32f + r4 * 0.52f);

            SpawnDynamicSlab(bucket, new Vector3(px, py, pz), rot, new Vector3(sX, sY, sZ), vel, angVel, custom, terrain, camPos, hasCam);
        }

        FlushDirtyBuckets();
    }

    public void SeedLateJoinCollapsedBuilding(
        SionCityCatalog catalog,
        int buildingId,
        ulong collapsedMask,
        TerrainField? terrain)
    {
        if (collapsedMask == 0UL || (uint)buildingId >= (uint)catalog.Buildings.Count)
        {
            return;
        }
        EnsureInitialized();

        ushort bId = (ushort)buildingId;
        if (_moundByBuildingId.ContainsKey(bId))
        {
            return;
        }

        var bm = catalog.Buildings[buildingId];
        float spanX = Math.Clamp(bm.BoundsMax.X - bm.BoundsMin.X, 4.0f, 34.0f);
        float spanZ = Math.Clamp(bm.BoundsMax.Z - bm.BoundsMin.Z, 4.0f, 34.0f);
        float cx = 0.5f * (bm.BoundsMin.X + bm.BoundsMax.X);
        float cz = 0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z);

        var zones = catalog.GetZonesForBuilding(bId);
        CgaMaterialClass matClass = CgaMaterialClass.Masonry;
        for (int z = 0; z < zones.Length && z < 64; z++)
        {
            if ((collapsedMask & (1UL << z)) != 0UL)
            {
                matClass = zones[z].MaterialClass;
                break;
            }
        }
        int palId = DefaultPaletteForMaterial(matClass, bm.MicroZone);
        int zoneCount = Math.Max(1, System.Numerics.BitOperations.PopCount(collapsedMask));
        uint seed = HashU32(((uint)buildingId * 0x9E3779B9u) ^ (uint)collapsedMask ^ (uint)(collapsedMask >> 32));

        SpawnOrGrowRubbleMound(
            bId,
            hasBuildingId: true,
            cx,
            cz,
            spanX,
            spanZ,
            zoneCount,
            matClass,
            palId,
            terrain,
            seed,
            Vector3.Zero,
            hasCam: false);

        Color baseTint = ResolveBuildingTint(matClass, palId);
        RubbleBucket primaryBucket = MapMaterialToPrimaryBucket(matClass);
        RubbleBucket secondaryBucket = MapMaterialToSecondaryBucket(matClass);

        int largeCount = Math.Clamp(4 + zoneCount / 2, 4, 8);
        int mediumCount = Math.Clamp(6 + zoneCount, 6, 12);
        float spreadR = Math.Clamp(0.48f * MathF.Max(spanX, spanZ), 2.8f, 12.5f);

        for (int i = 0; i < largeCount + mediumCount; i++)
        {
            bool isLarge = i < largeCount;
            uint h = HashU32(seed ^ (uint)(i * 0x85EBCA6Bu + 131));
            float r0 = NextHashFloat(ref h);
            float r1 = NextHashFloat(ref h);
            float r2 = NextHashFloat(ref h);
            float r3 = NextHashFloat(ref h);
            float r4 = NextHashFloat(ref h);

            float ang = (i / (float)(largeCount + mediumCount)) * MathF.Tau + (r0 - 0.5f) * 0.65f;
            float dist = (0.18f + r1 * 0.88f) * spreadR;
            float px = cx + MathF.Cos(ang) * dist;
            float pz = cz + MathF.Sin(ang) * dist;

            Vector3 scale = isLarge
                ? new Vector3(1.6f + r0 * 2.4f, 0.35f + r2 * 0.40f, 1.6f + r1 * 2.2f)
                : new Vector3(0.6f + r0 * 0.8f, 0.38f + r2 * 0.46f, 0.6f + r1 * 0.8f);

            RubbleBucket bucket = isLarge
                ? ((i % 5 == 4) ? secondaryBucket : primaryBucket)
                : ((i % 3 == 2) ? secondaryBucket : primaryBucket);

            Transform3D settledXf = ComputeFourCornerRestTransform(px, pz, scale, r4 * MathF.Tau, (r3 - 0.5f) * 0.24f, terrain);
            float shade = 0.82f + r3 * 0.28f;
            Color custom = new(
                Math.Clamp(baseTint.R * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.G * shade, 0.04f, 1.0f),
                Math.Clamp(baseTint.B * shade, 0.04f, 1.0f),
                0.35f + r4 * 0.45f);

            AddSettledChunk(bucket, settledXf, custom, Vector3.Zero, hasCam: false);
            TotalSlabsSpawnedCount++;
        }

        FlushDirtyBuckets();
    }

    public void SpawnPropComponentDebris(
        Mesh[] parts,
        Transform3D baseTransform,
        Vector3 impactOrigin,
        Vector3 inheritedVelocity,
        float impulseScale = 1.0f)
    {
        if (parts is null || parts.Length == 0)
        {
            return;
        }
        EnsureInitialized();

        int launchCount = Math.Min(4, parts.Length);
        Vector3 baseScale = baseTransform.Basis.Scale;
        if (!baseScale.IsFinite() || baseScale.LengthSquared() < 1e-6f)
        {
            baseScale = Vector3.One;
        }
        Basis baseRot = baseTransform.Basis.Orthonormalized();

        for (int i = 0; i < launchCount; i++)
        {
            Mesh partMesh = parts[i];
            if (partMesh is null || partMesh.GetSurfaceCount() == 0)
            {
                continue;
            }

            int slotIdx = AcquirePropPartSlot();
            ref var slot = ref _propParts[slotIdx];

            Aabb aabb = partMesh.GetAabb();
            Vector3 localCenter = aabb.Position + aabb.Size * 0.5f;
            float halfH = Math.Clamp(0.32f * MathF.Max(aabb.Size.Y * baseScale.Y, 0.25f), 0.12f, 1.6f);

            Vector3 worldCom = baseTransform.Origin + baseRot * (localCenter * baseScale);
            Vector3 outDir = worldCom - impactOrigin;
            outDir.Y = 0f;
            if (outDir.LengthSquared() < 1e-4f)
            {
                float ang = ((_nextSeq + (ulong)i) * 1.6180339f) * MathF.Tau;
                outDir = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
            }
            else
            {
                outDir = outDir.Normalized();
            }

            uint h = HashU32((uint)_nextSeq ^ (uint)(i * 0x9E3779B9u));
            float r0 = NextHashFloat(ref h);
            float r1 = NextHashFloat(ref h);
            float r2 = NextHashFloat(ref h);

            float hSpeed = (3.4f + r0 * 4.2f) * Math.Clamp(impulseScale, 0.65f, 1.55f);
            float upSpeed = (3.6f + r1 * 3.8f) * Math.Clamp(impulseScale, 0.65f, 1.55f);

            slot.Active = true;
            slot.Settled = false;
            slot.SpawnSeq = _nextSeq++;
            slot.Position = worldCom;
            slot.Rotation = baseRot;
            slot.Scale = baseScale;
            slot.LocalCom = localCenter;
            slot.Velocity = inheritedVelocity * 0.45f + outDir * hSpeed + Vector3.Up * upSpeed;
            slot.AngularVelocity = new Vector3((r0 - 0.5f) * 9.5f, (r1 - 0.5f) * 8.0f, (r2 - 0.5f) * 9.5f);
            slot.HalfHeight = halfH;
            slot.Age = 0f;
            slot.SettledAge = 0f;
            slot.BounceCount = 0;

            if (slot.Instance is not null && IsInstanceValid(slot.Instance))
            {
                slot.Instance.Mesh = partMesh;
                slot.Instance.Transform = ComposePropPartTransform(in slot);
                slot.Instance.Visible = true;
            }
            TotalPropPartsSpawnedCount++;
        }
    }

    public void Step(float dt, TerrainField? terrain, Vector3 camPos = default, bool hasCam = false)
    {
        if (!_poolInitialized)
        {
            return;
        }
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        if (stepDt <= 0f)
        {
            return;
        }

        if (_dynamicCount > 0)
        {
            for (int i = 0; i < _dynamicSlabs.Length; i++)
            {
                ref var s = ref _dynamicSlabs[i];
                if (!s.Active)
                {
                    continue;
                }

                s.Age += stepDt;
                s.Velocity.Y += SlabGravityMps2 * stepDt;
                s.Position += s.Velocity * stepDt;

                float angSpd = s.AngularVelocity.Length();
                if (angSpd > 1e-4f)
                {
                    Basis dRot = new(s.AngularVelocity / angSpd, angSpd * stepDt);
                    s.Rotation = (dRot * s.Rotation).Orthonormalized();
                }

            // 4-corner terrain/mound contact check
            float lowestPenetration = float.NegativeInfinity;
            float hx = 0.45f * s.Scale.X;
            float hy = 0.45f * s.Scale.Y;
            float hz = 0.45f * s.Scale.Z;
            for (int c = 0; c < 4; c++)
            {
                float cx = (c & 1) == 0 ? -hx : hx;
                float cz = (c & 2) == 0 ? -hz : hz;
                Vector3 worldCorner = s.Position + s.Rotation * new Vector3(cx, -hy, cz);
                float groundY = SampleRubbleSupportHeight(worldCorner.X, worldCorner.Z, terrain);
                float pen = groundY - worldCorner.Y;
                if (pen > lowestPenetration)
                {
                    lowestPenetration = pen;
                }
            }

                if (lowestPenetration > 0f)
                {
                    s.Position.Y += lowestPenetration;
                    s.BounceCount++;
                    if (s.BounceCount <= 2 && MathF.Abs(s.Velocity.Y) > 2.4f && s.Age < DynamicSlabMaxFlightSec - 0.5f)
                    {
                        s.Velocity.Y = MathF.Abs(s.Velocity.Y) * 0.26f;
                        s.Velocity.X *= 0.54f;
                        s.Velocity.Z *= 0.54f;
                        s.AngularVelocity *= 0.42f;
                        _bucketDirty[(int)s.Bucket] = true;
                    }
                    else
                    {
                        PromoteDynamicSlabToSettled(ref s, terrain, camPos, hasCam);
                        continue;
                    }
                }
                else if (s.Age >= DynamicSlabMaxFlightSec)
                {
                    PromoteDynamicSlabToSettled(ref s, terrain, camPos, hasCam);
                    continue;
                }
                else
                {
                    _bucketDirty[(int)s.Bucket] = true;
                }
            }
        }

        // Step optional GLB prop-part debris garnish
        for (int i = 0; i < _propParts.Length; i++)
        {
            ref var p = ref _propParts[i];
            if (!p.Active)
            {
                continue;
            }

            p.Age += stepDt;
            if (p.Settled)
            {
                p.SettledAge += stepDt;
                if (p.SettledAge >= PropPartSettleHoldSec)
                {
                    p.Active = false;
                    p.Settled = false;
                    if (p.Instance is not null && IsInstanceValid(p.Instance))
                    {
                        p.Instance.Visible = false;
                        p.Instance.Mesh = null;
                    }
                }
                continue;
            }

            p.Velocity.Y += PropPartGravityMps2 * stepDt;
            p.Position += p.Velocity * stepDt;
            float angSpd = p.AngularVelocity.Length();
            if (angSpd > 1e-4f)
            {
                Basis dRot = new(p.AngularVelocity / angSpd, angSpd * stepDt);
                p.Rotation = (dRot * p.Rotation).Orthonormalized();
            }

            float gy = terrain is not null ? terrain.SampleHeight(p.Position.X, p.Position.Z) : 0f;
            float floorY = gy + p.HalfHeight * 0.65f;
            if (p.Position.Y <= floorY)
            {
                p.Position.Y = floorY;
                p.BounceCount++;
                if (p.BounceCount <= 2 && MathF.Abs(p.Velocity.Y) > 1.8f)
                {
                    p.Velocity.Y = MathF.Abs(p.Velocity.Y) * 0.30f;
                    p.Velocity.X *= 0.55f;
                    p.Velocity.Z *= 0.55f;
                    p.AngularVelocity *= 0.45f;
                }
                else
                {
                    p.Settled = true;
                    p.SettledAge = 0f;
                    p.Velocity = Vector3.Zero;
                    p.AngularVelocity = Vector3.Zero;
                }
            }

            if (p.Instance is not null && IsInstanceValid(p.Instance))
            {
                p.Instance.Transform = ComposePropPartTransform(in p);
            }
        }

        FlushDirtyBuckets();
    }

    private void SpawnDynamicSlab(
        RubbleBucket bucket,
        Vector3 pos,
        Basis rot,
        Vector3 scale,
        Vector3 vel,
        Vector3 angVel,
        Color customData,
        TerrainField? terrain,
        Vector3 camPos,
        bool hasCam)
    {
        int freeIdx = -1;
        int oldestIdx = -1;
        ulong oldestSeq = ulong.MaxValue;
        for (int i = 0; i < _dynamicSlabs.Length; i++)
        {
            if (!_dynamicSlabs[i].Active)
            {
                freeIdx = i;
                break;
            }
            if (_dynamicSlabs[i].SpawnSeq < oldestSeq)
            {
                oldestSeq = _dynamicSlabs[i].SpawnSeq;
                oldestIdx = i;
            }
        }

        if (freeIdx < 0)
        {
            // Pool full: settle oldest immediately into a settled slot so zero slabs are dropped.
            PromoteDynamicSlabToSettled(ref _dynamicSlabs[oldestIdx], terrain, camPos, hasCam);
            freeIdx = oldestIdx;
        }

        _dynamicSlabs[freeIdx] = new DynamicSlab
        {
            Active = true,
            SpawnSeq = _nextSeq++,
            Bucket = bucket,
            Position = pos,
            Rotation = rot.Orthonormalized(),
            Scale = scale,
            Velocity = vel,
            AngularVelocity = angVel,
            CustomData = customData,
            Age = 0f,
            BounceCount = 0
        };
        _dynamicCount++;
        _dynamicByBucket[(int)bucket].Add(freeIdx);
        _bucketDirty[(int)bucket] = true;
        TotalSlabsSpawnedCount++;
    }

    private void PromoteDynamicSlabToSettled(ref DynamicSlab s, TerrainField? terrain, Vector3 camPos, bool hasCam)
    {
        RubbleBucket bucket = s.Bucket;
        float yaw = MathF.Atan2(s.Rotation.Z.X, s.Rotation.Z.Z);
        float cantJitter = (((int)(s.SpawnSeq % 17u) - 8) / 8f) * 0.14f;
        Transform3D restXf = ComputeFourCornerRestTransform(s.Position.X, s.Position.Z, s.Scale, yaw, cantJitter, terrain);
        Color custom = s.CustomData;

        // Remove from _dynamicByBucket & deactivate
        int dynIdx = -1;
        var dynList = _dynamicByBucket[(int)bucket];
        for (int i = 0; i < dynList.Count; i++)
        {
            if (_dynamicSlabs[dynList[i]].SpawnSeq == s.SpawnSeq)
            {
                dynIdx = i;
                break;
            }
        }
        if (dynIdx >= 0)
        {
            dynList.RemoveAt(dynIdx);
        }

        s.Active = false;
        if (_dynamicCount > 0)
        {
            _dynamicCount--;
        }
        _bucketDirty[(int)bucket] = true;

        AddSettledChunk(bucket, restXf, custom, camPos, hasCam);
    }

    private Transform3D ComputeFourCornerRestTransform(
        float x,
        float z,
        Vector3 scale,
        float yawRad,
        float cantRad,
        TerrainField? terrain)
    {
        float rx = Math.Clamp(0.42f * scale.X, 0.25f, 2.0f);
        float rz = Math.Clamp(0.42f * scale.Z, 0.25f, 2.0f);
        float h00 = SampleRubbleSupportHeight(x - rx, z - rz, terrain);
        float h10 = SampleRubbleSupportHeight(x + rx, z - rz, terrain);
        float h01 = SampleRubbleSupportHeight(x - rx, z + rz, terrain);
        float h11 = SampleRubbleSupportHeight(x + rx, z + rz, terrain);
        float avgH = 0.25f * (h00 + h10 + h01 + h11);

        Vector3 dxVec = new(2f * rx, 0.5f * ((h10 + h11) - (h00 + h01)), 0f);
        Vector3 dzVec = new(0f, 0.5f * ((h01 + h11) - (h00 + h10)), 2f * rz);
        Vector3 normal = dzVec.Cross(dxVec);
        if (normal.LengthSquared() < 1e-6f || !normal.IsFinite())
        {
            normal = Vector3.Up;
        }
        else
        {
            normal = normal.Normalized();
            if (normal.Y < 0f) normal = -normal;
        }

        Vector3 fwd = new(MathF.Sin(yawRad), 0f, MathF.Cos(yawRad));
        Vector3 right = normal.Cross(fwd);
        if (right.LengthSquared() < 1e-5f)
        {
            right = Vector3.Right;
        }
        else
        {
            right = right.Normalized();
        }
        fwd = right.Cross(normal).Normalized();

        var basis = new Basis(right, normal, fwd);
        if (MathF.Abs(cantRad) > 1e-4f)
        {
            basis = basis.Rotated(fwd, cantRad);
        }
        basis = basis.Scaled(scale);

        Vector3 pos = new(x, avgH + scale.Y * 0.36f, z);
        return new Transform3D(basis, pos);
    }

    private float SampleRubbleSupportHeight(float x, float z, TerrainField? terrain)
    {
        float h = terrain is not null ? terrain.SampleHeight(x, z) : 0f;
        for (int i = 0; i < _mounds.Count; i++)
        {
            var m = _mounds[i];
            float dx = (x - m.Position.X) / MathF.Max(1.0f, m.RadiusX);
            float dz = (z - m.Position.Z) / MathF.Max(1.0f, m.RadiusZ);
            float rSq = dx * dx + dz * dz;
            if (rSq < 0.92f)
            {
                float profile = MathF.Max(0f, 1f - rSq / 0.92f);
                float moundH = m.Position.Y + m.HeightY * MathF.Pow(profile, 0.72f) * 0.76f;
                if (moundH > h)
                {
                    h = moundH;
                }
            }
        }
        return h;
    }

    private void AddSettledChunk(RubbleBucket bucket, Transform3D xform, Color customData, Vector3 camPos, bool hasCam)
    {
        if (_settled.Count >= MaxSettledChunks)
        {
            EvictOneSettledChunk(camPos, hasCam);
        }

        var bucketList = _settledByBucket[(int)bucket];
        int bucketSlot = bucketList.Count;
        int globalIdx = _settled.Count;

        _settled.Add(new SettledChunk
        {
            Bucket = bucket,
            BucketSlot = bucketSlot,
            SpawnSeq = _nextSeq++,
            Position = xform.Origin,
            Transform = xform,
            CustomData = customData
        });
        bucketList.Add(globalIdx);
        _bucketDirty[(int)bucket] = true;
    }

    private void EvictOneSettledChunk(Vector3 camPos, bool hasCam)
    {
        if (_settled.Count == 0)
        {
            return;
        }

        const float distSqThreshold = SettledEvictPriorityDistM * SettledEvictPriorityDistM;
        int farIdx = -1;
        ulong farSeq = ulong.MaxValue;
        int oldestIdx = 0;
        ulong oldestSeq = ulong.MaxValue;

        for (int i = 0; i < _settled.Count; i++)
        {
            var c = _settled[i];
            if (c.SpawnSeq < oldestSeq)
            {
                oldestSeq = c.SpawnSeq;
                oldestIdx = i;
            }
            if (hasCam && c.Position.DistanceSquaredTo(camPos) > distSqThreshold && c.SpawnSeq < farSeq)
            {
                farSeq = c.SpawnSeq;
                farIdx = i;
            }
        }

        int victimIdx = farIdx >= 0 ? farIdx : oldestIdx;
        RemoveSettledAt(victimIdx);
        TotalSettledEvictedCount++;
    }

    private void RemoveSettledAt(int globalIdx)
    {
        var victim = _settled[globalIdx];
        var vBucketList = _settledByBucket[(int)victim.Bucket];
        int vSlot = victim.BucketSlot;
        int lastBucketPos = vBucketList.Count - 1;
        if (vSlot != lastBucketPos)
        {
            int movedGlobal = vBucketList[lastBucketPos];
            vBucketList[vSlot] = movedGlobal;
            var moved = _settled[movedGlobal];
            moved.BucketSlot = vSlot;
            _settled[movedGlobal] = moved;
        }
        vBucketList.RemoveAt(lastBucketPos);
        _bucketDirty[(int)victim.Bucket] = true;

        int lastGlobal = _settled.Count - 1;
        if (globalIdx != lastGlobal)
        {
            var tail = _settled[lastGlobal];
            _settled[globalIdx] = tail;
            _settledByBucket[(int)tail.Bucket][tail.BucketSlot] = globalIdx;
        }
        _settled.RemoveAt(lastGlobal);
    }

    private void SpawnOrGrowRubbleMound(
        ushort buildingId,
        bool hasBuildingId,
        float cx,
        float cz,
        float spanX,
        float spanZ,
        int zoneCount,
        CgaMaterialClass matClass,
        int palId,
        TerrainField? terrain,
        uint seed,
        Vector3 camPos,
        bool hasCam)
    {
        float rX = Math.Clamp(spanX * 0.52f, 3.2f, 13.5f);
        float rZ = Math.Clamp(spanZ * 0.52f, 3.2f, 13.5f);
        float heightY = Math.Clamp(1.35f + MathF.Min(zoneCount, 8) * 0.16f + (NextHashFloat(ref seed) * 0.25f), 1.2f, 2.8f);
        float yaw = (NextHashFloat(ref seed) - 0.5f) * 0.35f;
        float gy = terrain is not null ? terrain.SampleHeight(cx, cz) : 0f;

        Color tint = ResolveBuildingTint(matClass, palId);
        Color custom = new(
            Math.Clamp(tint.R * 0.98f, 0.14f, 0.85f),
            Math.Clamp(tint.G * 0.98f, 0.14f, 0.85f),
            Math.Clamp(tint.B * 0.98f, 0.14f, 0.85f),
            0.22f);

        if (hasBuildingId && _moundByBuildingId.TryGetValue(buildingId, out int existingIdx))
        {
            var existing = _mounds[existingIdx];
            existing.RadiusX = MathF.Max(existing.RadiusX, rX);
            existing.RadiusZ = MathF.Max(existing.RadiusZ, rZ);
            existing.HeightY = Math.Clamp(existing.HeightY + 0.28f, 1.2f, 2.8f);
            existing.SpawnSeq = _nextSeq++;
            var growBasis = new Basis(Vector3.Up, existing.YawRad).Scaled(new Vector3(existing.RadiusX, existing.HeightY, existing.RadiusZ));
            existing.Transform = new Transform3D(growBasis, existing.Position);
            _mounds[existingIdx] = existing;
            _moundsDirty = true;
            return;
        }

        if (_mounds.Count >= MaxRubbleMounds)
        {
            EvictOneMound(camPos, hasCam);
        }

        var pos = new Vector3(cx, gy, cz);
        var basis = new Basis(Vector3.Up, yaw).Scaled(new Vector3(rX, heightY, rZ));
        var entry = new MoundEntry
        {
            BuildingId = buildingId,
            HasBuildingId = hasBuildingId,
            SpawnSeq = _nextSeq++,
            Position = pos,
            RadiusX = rX,
            RadiusZ = rZ,
            HeightY = heightY,
            YawRad = yaw,
            Transform = new Transform3D(basis, pos),
            CustomData = custom
        };
        int idx = _mounds.Count;
        _mounds.Add(entry);
        if (hasBuildingId)
        {
            _moundByBuildingId[buildingId] = idx;
        }
        _moundsDirty = true;
        TotalMoundsSpawnedCount++;
    }

    private void EvictOneMound(Vector3 camPos, bool hasCam)
    {
        if (_mounds.Count == 0)
        {
            return;
        }
        const float distSqThreshold = MoundEvictPriorityDistM * MoundEvictPriorityDistM;
        int farIdx = -1;
        ulong farSeq = ulong.MaxValue;
        int oldestIdx = 0;
        ulong oldestSeq = ulong.MaxValue;

        for (int i = 0; i < _mounds.Count; i++)
        {
            var m = _mounds[i];
            if (m.SpawnSeq < oldestSeq)
            {
                oldestSeq = m.SpawnSeq;
                oldestIdx = i;
            }
            if (hasCam && m.Position.DistanceSquaredTo(camPos) > distSqThreshold && m.SpawnSeq < farSeq)
            {
                farSeq = m.SpawnSeq;
                farIdx = i;
            }
        }

        int victimIdx = farIdx >= 0 ? farIdx : oldestIdx;
        var victim = _mounds[victimIdx];
        if (victim.HasBuildingId)
        {
            _moundByBuildingId.Remove(victim.BuildingId);
        }

        int lastIdx = _mounds.Count - 1;
        if (victimIdx != lastIdx)
        {
            var tail = _mounds[lastIdx];
            _mounds[victimIdx] = tail;
            if (tail.HasBuildingId)
            {
                _moundByBuildingId[tail.BuildingId] = victimIdx;
            }
        }
        _mounds.RemoveAt(lastIdx);
        _moundsDirty = true;
    }

    private int AcquirePropPartSlot()
    {
        int oldestIdx = 0;
        ulong oldestSeq = ulong.MaxValue;
        for (int i = 0; i < _propParts.Length; i++)
        {
            if (!_propParts[i].Active)
            {
                return i;
            }
            if (_propParts[i].SpawnSeq < oldestSeq)
            {
                oldestSeq = _propParts[i].SpawnSeq;
                oldestIdx = i;
            }
        }
        return oldestIdx;
    }

    private static Transform3D ComposePropPartTransform(in PropPartSlot p)
    {
        Basis b = p.Rotation.Scaled(p.Scale);
        Vector3 origin = p.Position - b * p.LocalCom;
        return new Transform3D(b, origin);
    }

    private void FlushDirtyBuckets()
    {
        if (!_poolInitialized)
        {
            return;
        }

        for (int b = 0; b < BucketCount; b++)
        {
            if (!_bucketDirty[b])
            {
                continue;
            }
            _bucketDirty[b] = false;

            var settledList = _settledByBucket[b];
            var dynList = _dynamicByBucket[b];
            int total = settledList.Count + dynList.Count;
            var mm = _bucketMms[b];
            var mmi = _bucketMmis[b];
            if (mm is null || mmi is null)
            {
                continue;
            }

            if (total == 0)
            {
                mm.VisibleInstanceCount = 0;
                mmi.Visible = false;
                continue;
            }

            if (mm.InstanceCount < total)
            {
                int nextCap = Math.Max(256, mm.InstanceCount);
                while (nextCap < total)
                {
                    nextCap *= 2;
                }
                mm.InstanceCount = Math.Min(MaxSettledChunks + MaxDynamicSlabs, nextCap);
            }

            int outIdx = 0;
            for (int i = 0; i < settledList.Count; i++)
            {
                var c = _settled[settledList[i]];
                mm.SetInstanceTransform(outIdx, c.Transform);
                mm.SetInstanceCustomData(outIdx, c.CustomData);
                outIdx++;
            }
            for (int i = 0; i < dynList.Count; i++)
            {
                ref readonly var d = ref _dynamicSlabs[dynList[i]];
                var xf = new Transform3D(d.Rotation.Scaled(d.Scale), d.Position);
                mm.SetInstanceTransform(outIdx, xf);
                mm.SetInstanceCustomData(outIdx, d.CustomData);
                outIdx++;
            }

            mm.VisibleInstanceCount = total;
            mmi.Visible = true;
        }

        if (_moundsDirty && _moundMm is not null && _moundMmi is not null)
        {
            _moundsDirty = false;
            int cnt = _mounds.Count;
            if (cnt == 0)
            {
                _moundMm.VisibleInstanceCount = 0;
                _moundMmi.Visible = false;
            }
            else
            {
                if (_moundMm.InstanceCount < cnt)
                {
                    _moundMm.InstanceCount = MaxRubbleMounds;
                }
                for (int i = 0; i < cnt; i++)
                {
                    _moundMm.SetInstanceTransform(i, _mounds[i].Transform);
                    _moundMm.SetInstanceCustomData(i, _mounds[i].CustomData);
                }
                _moundMm.VisibleInstanceCount = cnt;
                _moundMmi.Visible = true;
            }
        }
    }

    private void EnsureInitialized()
    {
        if (_poolInitialized)
        {
            return;
        }

        _rubbleShader = GD.Load<Shader>("res://persistent_rubble.gdshader");
        BuildingPbrAssets bldgPbr = BuildingPbrLibrary.LoadOrFallback();
        TerrainPbrAssets terrPbr = TerrainPbrLibrary.LoadOrFallback();

        for (int b = 0; b < BucketCount; b++)
        {
            var bucket = (RubbleBucket)b;
            ArrayMesh mesh = BuildBucketJaggedMesh(bucket);
            _bucketMeshes[b] = mesh;

            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseCustomData = true,
                Mesh = mesh,
                InstanceCount = 256,
                VisibleInstanceCount = 0,
                CustomAabb = ArenaWideAabb
            };
            _bucketMms[b] = mm;

            ShaderMaterial? mat = null;
            if (_rubbleShader is not null)
            {
                mat = CreateBucketMaterial(_rubbleShader, bucket, bldgPbr);
                _bucketMaterials[b] = mat;
            }

            var mmi = new MultiMeshInstance3D
            {
                Name = $"RubbleBucket_{bucket}",
                Multimesh = mm,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                Visible = false,
                CustomAabb = ArenaWideAabb,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            AddChild(mmi);
            _bucketMmis[b] = mmi;
        }

        _moundMesh = BuildJaggedScreeMoundMesh();
        _moundMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
            Mesh = _moundMesh,
            InstanceCount = MaxRubbleMounds,
            VisibleInstanceCount = 0,
            CustomAabb = ArenaWideAabb
        };
        if (_rubbleShader is not null)
        {
            _moundMaterial = new ShaderMaterial { Shader = _rubbleShader };
            _moundMaterial.SetShaderParameter("is_mound", true);
            _moundMaterial.SetShaderParameter("pbr_layer", 2); // 02_scree_rubble
            _moundMaterial.SetShaderParameter("pbr_albedo_tex", terrPbr.AlbedoArray);
            _moundMaterial.SetShaderParameter("pbr_normal_tex", terrPbr.NormalArray);
            _moundMaterial.SetShaderParameter("pbr_ormh_tex", terrPbr.OrmhArray);
            _moundMaterial.SetShaderParameter("has_pbr_array", 1.0f);
            _moundMaterial.SetShaderParameter("tex_scale", 1.65f);
            _moundMaterial.SetShaderParameter("base_metallic", 0.0f);
            _moundMaterial.SetShaderParameter("base_roughness", 0.94f);
            _moundMaterial.SetShaderParameter("tint_strength", 0.48f);
        }
        _moundMmi = new MultiMeshInstance3D
        {
            Name = "RubbleMounds",
            Multimesh = _moundMm,
            MaterialOverride = _moundMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
            Visible = false,
            CustomAabb = ArenaWideAabb,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_moundMmi);

        for (int i = 0; i < MaxPropPartDebris; i++)
        {
            var mi = new MeshInstance3D
            {
                Name = $"PropPartDebris_{i}",
                Visible = false,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
            };
            AddChild(mi);
            _propParts[i] = new PropPartSlot { Instance = mi };
        }

        _poolInitialized = true;
    }

    private static ShaderMaterial CreateBucketMaterial(Shader shader, RubbleBucket bucket, BuildingPbrAssets bldgPbr)
    {
        (int layer, float scale, float metal, float rough, float tintStr) = bucket switch
        {
            RubbleBucket.ConcreteSlab => (4, 3.0f, 0.02f, 0.88f, 0.56f),
            RubbleBucket.FortressStone => (1, 2.6f, 0.01f, 0.90f, 0.52f),
            RubbleBucket.MasonryBrick => (3, 2.0f, 0.00f, 0.87f, 0.54f),
            RubbleBucket.RoofSlate => (7, 2.4f, 0.03f, 0.82f, 0.46f),
            RubbleBucket.SteelBeam => (5, 2.0f, 0.65f, 0.48f, 0.50f),
            RubbleBucket.WindowTimber => (9, 1.8f, 0.02f, 0.84f, 0.48f),
            _ => (4, 2.8f, 0.02f, 0.88f, 0.55f)
        };

        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("is_mound", false);
        mat.SetShaderParameter("pbr_layer", layer);
        mat.SetShaderParameter("pbr_albedo_tex", bldgPbr.AlbedoArray);
        mat.SetShaderParameter("pbr_normal_tex", bldgPbr.NormalArray);
        mat.SetShaderParameter("pbr_ormh_tex", bldgPbr.OrmhArray);
        mat.SetShaderParameter("has_pbr_array", 1.0f);
        mat.SetShaderParameter("tex_scale", scale);
        mat.SetShaderParameter("base_metallic", metal);
        mat.SetShaderParameter("base_roughness", rough);
        mat.SetShaderParameter("tint_strength", tintStr);
        return mat;
    }

    public static RubbleBucket MapMaterialToPrimaryBucket(CgaMaterialClass matClass) => matClass switch
    {
        CgaMaterialClass.FortressStone => RubbleBucket.FortressStone,
        CgaMaterialClass.Concrete => RubbleBucket.ConcreteSlab,
        CgaMaterialClass.Masonry => RubbleBucket.MasonryBrick,
        CgaMaterialClass.Steel => RubbleBucket.SteelBeam,
        CgaMaterialClass.TimberOrGlass => RubbleBucket.WindowTimber,
        _ => RubbleBucket.ConcreteSlab
    };

    public static RubbleBucket MapMaterialToSecondaryBucket(CgaMaterialClass matClass) => matClass switch
    {
        CgaMaterialClass.FortressStone => RubbleBucket.RoofSlate,
        CgaMaterialClass.Concrete => RubbleBucket.SteelBeam,
        CgaMaterialClass.Masonry => RubbleBucket.RoofSlate,
        CgaMaterialClass.Steel => RubbleBucket.ConcreteSlab,
        CgaMaterialClass.TimberOrGlass => RubbleBucket.RoofSlate,
        _ => RubbleBucket.RoofSlate
    };

    private static int DefaultPaletteForMaterial(CgaMaterialClass matClass, CgaMicroZone microZone) => matClass switch
    {
        CgaMaterialClass.FortressStone => 26,
        CgaMaterialClass.Concrete => microZone == CgaMicroZone.ModernCommercial ? 8 : 7,
        CgaMaterialClass.Masonry => microZone == CgaMicroZone.OldTown ? 2 : 3,
        CgaMaterialClass.Steel => 9,
        CgaMaterialClass.TimberOrGlass => 1,
        _ => 7
    };

    private static Color ResolveBuildingTint(CgaMaterialClass matClass, int palId) => palId switch
    {
        0 => new Color(0.24f, 0.21f, 0.18f),
        1 => new Color(0.35f, 0.29f, 0.22f),
        2 => new Color(0.68f, 0.50f, 0.28f),
        3 => new Color(0.76f, 0.68f, 0.57f),
        4 => new Color(0.54f, 0.24f, 0.16f),
        5 => new Color(0.42f, 0.48f, 0.38f),
        6 => new Color(0.70f, 0.58f, 0.38f),
        7 => new Color(0.46f, 0.44f, 0.40f),
        8 => new Color(0.30f, 0.30f, 0.31f),
        9 => new Color(0.28f, 0.30f, 0.34f),
        10 => new Color(0.39f, 0.34f, 0.27f),
        15 => new Color(0.36f, 0.15f, 0.09f),
        16 => new Color(0.14f, 0.16f, 0.19f),
        17 => new Color(0.20f, 0.21f, 0.23f),
        18 => new Color(0.62f, 0.58f, 0.51f),
        20 => new Color(0.36f, 0.39f, 0.44f),
        23 => new Color(0.56f, 0.59f, 0.62f),
        25 => new Color(0.29f, 0.25f, 0.20f),
        26 => new Color(0.48f, 0.37f, 0.24f),
        _ => matClass switch
        {
            CgaMaterialClass.FortressStone => new Color(0.44f, 0.36f, 0.26f),
            CgaMaterialClass.Concrete => new Color(0.44f, 0.42f, 0.39f),
            CgaMaterialClass.Masonry => new Color(0.58f, 0.44f, 0.32f),
            CgaMaterialClass.Steel => new Color(0.28f, 0.30f, 0.34f),
            _ => new Color(0.36f, 0.30f, 0.24f)
        }
    };

    /// <summary>
    /// Builds an irregular fractured rectangular/polygonal slab or beam polyhedron
    /// (unit-normalized to ~[-0.5, 0.5]) from a deformed 3x3 grid with chipped corners,
    /// stepped fracture edges, and flat per-triangle normals (no radial pie-wheel spokes).
    /// </summary>
    private static ArrayMesh BuildBucketJaggedMesh(RubbleBucket bucket)
    {
        uint seed = (uint)(0x68C05000u + (int)bucket * 0x9E3779B9u);

        // 4x4 grid on top & bottom (3x3 quads per face) with jagged edge/corner fracture offsets
        const int Grid = 4;
        var top = new Vector3[Grid, Grid];
        var bot = new Vector3[Grid, Grid];

        float xBias = bucket == RubbleBucket.SteelBeam ? 1.15f : 1.0f;
        float zBias = bucket == RubbleBucket.SteelBeam ? 0.72f : 1.0f;

        for (int iz = 0; iz < Grid; iz++)
        {
            float tz = iz / (float)(Grid - 1) - 0.5f;
            for (int ix = 0; ix < Grid; ix++)
            {
                float tx = ix / (float)(Grid - 1) - 0.5f;
                bool isEdge = ix == 0 || ix == Grid - 1 || iz == 0 || iz == Grid - 1;
                bool isCorner = (ix == 0 || ix == Grid - 1) && (iz == 0 || iz == Grid - 1);

                float jx = (NextHashFloat(ref seed) - 0.5f) * (isEdge ? 0.14f : 0.08f);
                float jz = (NextHashFloat(ref seed) - 0.5f) * (isEdge ? 0.14f : 0.08f);
                float px = tx * xBias + jx;
                float pz = tz * zBias + jz;

                // Chip 2 corners so slabs read as broken concrete/stone fragments, not crisp boxes
                if (isCorner && ((ix == 0 && iz == 0) || (ix == Grid - 1 && iz == Grid - 1)))
                {
                    float chip = bucket == RubbleBucket.SteelBeam ? 0.88f : (0.68f + NextHashFloat(ref seed) * 0.16f);
                    px *= chip;
                    pz *= chip;
                }

                // Subtle fracture slope across the slab without spiky center fans
                float slope = (tx * 0.07f - tz * 0.05f);
                float yTop = 0.44f + slope + (NextHashFloat(ref seed) - 0.5f) * 0.09f;
                float yBot = -0.46f + slope * 0.5f + (NextHashFloat(ref seed) - 0.5f) * 0.08f;

                float topShearX = (NextHashFloat(ref seed) - 0.5f) * 0.06f;
                float topShearZ = (NextHashFloat(ref seed) - 0.5f) * 0.06f;

                top[iz, ix] = new Vector3(px + topShearX, yTop, pz + topShearZ);
                bot[iz, ix] = new Vector3(px * 0.98f, yBot, pz * 0.98f);
            }
        }

        var verts = new List<Vector3>(180);
        var norms = new List<Vector3>(180);
        var uvs = new List<Vector2>(180);
        var idxs = new List<int>(180);

        void EmitTri(Vector3 a, Vector3 b, Vector3 c)
        {
            // CW front-facing in Godot 4: outward normal = (c - a) x (b - a)
            Vector3 n = (c - a).Cross(b - a);
            if (n.LengthSquared() < 1e-8f) n = Vector3.Up;
            else n = n.Normalized();

            int baseIdx = verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c);
            norms.Add(n); norms.Add(n); norms.Add(n);
            uvs.Add(new Vector2(a.X + 0.5f, a.Z + 0.5f));
            uvs.Add(new Vector2(b.X + 0.5f, b.Z + 0.5f));
            uvs.Add(new Vector2(c.X + 0.5f, c.Z + 0.5f));
            idxs.Add(baseIdx); idxs.Add(baseIdx + 1); idxs.Add(baseIdx + 2);
        }

        // Top (+Y CW) & Bottom (-Y CW)
        for (int iz = 0; iz < Grid - 1; iz++)
        {
            for (int ix = 0; ix < Grid - 1; ix++)
            {
                Vector3 t00 = top[iz, ix];
                Vector3 t10 = top[iz, ix + 1];
                Vector3 t01 = top[iz + 1, ix];
                Vector3 t11 = top[iz + 1, ix + 1];
                EmitTri(t00, t10, t11);
                EmitTri(t00, t11, t01);

                Vector3 b00 = bot[iz, ix];
                Vector3 b10 = bot[iz, ix + 1];
                Vector3 b01 = bot[iz + 1, ix];
                Vector3 b11 = bot[iz + 1, ix + 1];
                EmitTri(b00, b11, b10);
                EmitTri(b00, b01, b11);
            }
        }

        // Perimeter side faces (CW outward)
        void EmitSideQuad(Vector3 topA, Vector3 topB, Vector3 botA, Vector3 botB)
        {
            EmitTri(topA, botA, botB);
            EmitTri(topA, botB, topB);
        }

        for (int i = 0; i < Grid - 1; i++)
        {
            // -Z face (iz = 0, ix ascending: right = +X)
            EmitSideQuad(top[0, i], top[0, i + 1], bot[0, i], bot[0, i + 1]);
            // +X face (ix = Grid-1, iz ascending: +Z)
            EmitSideQuad(top[i, Grid - 1], top[i + 1, Grid - 1], bot[i, Grid - 1], bot[i + 1, Grid - 1]);
            // +Z face (iz = Grid-1, ix descending)
            EmitSideQuad(top[Grid - 1, i + 1], top[Grid - 1, i], bot[Grid - 1, i + 1], bot[Grid - 1, i]);
            // -X face (ix = 0, iz descending)
            EmitSideQuad(top[i + 1, 0], top[i, 0], bot[i + 1, 0], bot[i, 0]);
        }

        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idxs.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return mesh;
    }

    /// <summary>
    /// Builds a craggy, multi-lobed scree/concrete rubble heap mesh (XZ radius ~1.0, Y [-0.22, 1.0])
    /// with plateaued rocky talus ridges and a sunken skirt for sloped streets.
    /// </summary>
    private static ArrayMesh BuildJaggedScreeMoundMesh()
    {
        const int Sectors = 28;
        const int Rings = 7;
        uint seed = 0x68C09001u;

        var ringVerts = new Vector3[Rings, Sectors];
        for (int r = 0; r < Rings; r++)
        {
            float t = r / (float)(Rings - 1); // 0 = outer skirt .. 1 = inner crown
            float baseRad = 1.06f * (1f - t * 0.88f);
            float baseY = t == 0f
                ? -0.22f
                : MathF.Pow(t, 0.72f) * 0.86f;

            for (int s = 0; s < Sectors; s++)
            {
                float ang = (s / (float)Sectors) * MathF.Tau;
                float lobe = 0.82f
                    + 0.18f * MathF.Sin(ang * 3f + r * 0.65f)
                    + 0.12f * MathF.Cos(ang * 5f - r * 1.15f)
                    + 0.08f * MathF.Sin(ang * 7f + 0.8f);
                float radJitter = 0.90f + NextHashFloat(ref seed) * 0.20f;
                float yCrag = r == 0 ? 0f : (NextHashFloat(ref seed) - 0.35f) * (0.26f * (1f - 0.3f * t));
                float subPeak = r >= 2 ? 0.14f * MathF.Max(0f, MathF.Sin(ang * 2f + 1.1f)) : 0f;
                float rad = baseRad * lobe * radJitter;
                ringVerts[r, s] = new Vector3(
                    MathF.Cos(ang) * rad,
                    Math.Clamp(baseY + yCrag + subPeak, -0.24f, 1.04f),
                    MathF.Sin(ang) * rad);
            }
        }
        Vector3 peak = new(0.08f, 0.94f, -0.06f);

        var verts = new List<Vector3>(Sectors * Rings * 6);
        var norms = new List<Vector3>(Sectors * Rings * 6);
        var uvs = new List<Vector2>(Sectors * Rings * 6);
        var idxs = new List<int>(Sectors * Rings * 6);

        void EmitTri(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 n = (c - a).Cross(b - a);
            if (n.LengthSquared() < 1e-8f) n = Vector3.Up;
            else n = n.Normalized();
            if (n.Y < 0f) n = -n;

            int baseIdx = verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c);
            norms.Add(n); norms.Add(n); norms.Add(n);
            uvs.Add(new Vector2(a.X * 0.5f + 0.5f, a.Z * 0.5f + 0.5f));
            uvs.Add(new Vector2(b.X * 0.5f + 0.5f, b.Z * 0.5f + 0.5f));
            uvs.Add(new Vector2(c.X * 0.5f + 0.5f, c.Z * 0.5f + 0.5f));
            idxs.Add(baseIdx); idxs.Add(baseIdx + 1); idxs.Add(baseIdx + 2);
        }

        for (int r = 0; r < Rings - 1; r++)
        {
            for (int s = 0; s < Sectors; s++)
            {
                int sn = (s + 1) % Sectors;
                Vector3 v00 = ringVerts[r, s];
                Vector3 v01 = ringVerts[r, sn];
                Vector3 v10 = ringVerts[r + 1, s];
                Vector3 v11 = ringVerts[r + 1, sn];
                EmitTri(v10, v00, v01);
                EmitTri(v10, v01, v11);
            }
        }
        for (int s = 0; s < Sectors; s++)
        {
            int sn = (s + 1) % Sectors;
            EmitTri(peak, ringVerts[Rings - 1, s], ringVerts[Rings - 1, sn]);
        }

        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idxs.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return mesh;
    }

    private static uint HashU32(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    private static float NextHashFloat(ref uint state)
    {
        state = HashU32(state + 0x9E3779B9u);
        return (state & 0xFFFFFFu) / (float)0x1000000u;
    }
}
