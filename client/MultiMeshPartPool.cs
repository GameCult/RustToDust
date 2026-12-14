using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Builds and caches the shared linear <c>4 x 256</c> <see cref="Image.Format.Rgbaf"/>
/// <c>paint_palette_lut</c> texture bound once to <see cref="MultiMeshPartPool"/>'s shared material.
/// Rows <c>0..5</c> and <c>10..16</c> hold exact legacy linear float constants; rows <c>&gt;= 20</c>
/// hold <see cref="CosmeticCatalog"/> paint liveries and drop-pod accents.
/// </summary>
public static class CosmeticPaletteLut
{
    public const int LutWidth = 4;
    public const int LutHeight = 256;

    private static Image? _sharedImage;
    private static ImageTexture? _sharedTexture;

    public static Image GetSharedImage()
    {
        if (_sharedImage is not null)
        {
            return _sharedImage;
        }

        Image img = Image.CreateEmpty(LutWidth, LutHeight, useMipmaps: false, Image.Format.Rgbaf);

        // Pre-fill all 256 rows with Row 0 (Player) fallback so invalid INSTANCE_CUSTOM.z never reads black.
        for (int row = 0; row < LutHeight; row++)
        {
            WriteRow(
                img, row,
                armor: new Color(0.076f, 0.095f, 0.051f, 1.0f),
                armorMet: 0.28f, armorRgh: 0.58f,
                accent: new Color(0.694f, 0.150f, 0.020f, 0.0f),
                accentMet: 0.18f, accentRgh: 0.44f,
                glow: new Color(0f, 0f, 0f, 0f));
        }

        // Exact bit-for-bit legacy role rows (1..5)
        WriteRow(img, 1,
            new Color(0.109f, 0.074f, 0.054f, 1f), 0.26f, 0.58f,
            new Color(0.468f, 0.068f, 0.032f, 0f), 0.20f, 0.46f,
            new Color(0f, 0f, 0f, 0f)); // Rival
        WriteRow(img, 2,
            new Color(0.791f, 0.479f, 0.039f, 1f), 0.72f, 0.30f,
            new Color(0.896f, 0.823f, 0.687f, 0f), 0.16f, 0.38f,
            new Color(0f, 0f, 0f, 0f)); // SpectatorTourist
        WriteRow(img, 3,
            new Color(0.026f, 0.195f, 0.188f, 1f), 0.32f, 0.50f,
            new Color(0.392f, 0.147f, 0.037f, 0f), 0.65f, 0.36f,
            new Color(0f, 0f, 0f, 0f)); // SpectatorPatron
        WriteRow(img, 4,
            new Color(0.011f, 0.011f, 0.016f, 1f), 0.45f, 0.42f,
            new Color(0.584f, 0.023f, 0.023f, 0.65f), 0.25f, 0.36f,
            new Color(0f, 0f, 0f, 0f)); // SpectatorExemplar
        WriteRow(img, 5,
            new Color(0.089f, 0.105f, 0.107f, 1f), 0.55f, 0.48f,
            new Color(0.058f, 0.694f, 0.807f, 0.45f), 0.22f, 0.34f,
            new Color(0f, 0f, 0f, 0f)); // SalvageDrop

        // Exact bit-for-bit legacy manufacturer & field-repair rows (10..16)
        WriteRow(img, 10,
            new Color(0.076f, 0.095f, 0.051f, 1f), 0.30f, 0.58f,
            new Color(0.258f, 0.068f, 0.024f, 0f), 0.34f, 0.52f,
            new Color(1.000f, 0.402f, 0.033f, 1f)); // ScrapFrontier
        WriteRow(img, 11,
            new Color(0.017f, 0.019f, 0.022f, 1f), 0.72f, 0.40f,
            new Color(0.753f, 0.048f, 0.010f, 0f), 0.22f, 0.42f,
            new Color(0.888f, 0.552f, 0.016f, 1f)); // KorrathiIronworks
        WriteRow(img, 12,
            new Color(0.888f, 0.823f, 0.687f, 1f), 0.18f, 0.34f,
            new Color(0.791f, 0.479f, 0.039f, 0f), 0.88f, 0.26f,
            new Color(0.039f, 0.807f, 1.000f, 1f)); // AuralianOptics
        WriteRow(img, 13,
            new Color(0.023f, 0.028f, 0.039f, 1f), 0.50f, 0.38f,
            new Color(0.258f, 0.061f, 0.658f, 0.15f), 0.32f, 0.36f,
            new Color(0.201f, 0.888f, 0.030f, 1f)); // VexNineCollective
        WriteRow(img, 14,
            new Color(0.013f, 0.127f, 0.138f, 1f), 0.56f, 0.36f,
            new Color(0.578f, 0.168f, 0.039f, 0f), 0.86f, 0.30f,
            new Color(0.025f, 0.479f, 1.000f, 1f)); // ThalassanForge
        WriteRow(img, 15,
            new Color(0.022f, 0.068f, 0.045f, 1f), 0.30f, 0.44f,
            new Color(0.039f, 0.680f, 0.305f, 0.55f), 0.24f, 0.34f,
            new Color(0.080f, 0.820f, 0.380f, 1f)); // SlowPatch
        WriteRow(img, 16,
            new Color(0.888f, 0.823f, 0.687f, 1f), 0.24f, 0.30f,
            new Color(0.098f, 1.000f, 0.745f, 0.85f), 0.35f, 0.24f,
            new Color(0.160f, 1.000f, 0.800f, 1f)); // InstantCoreKit

        // CosmeticCatalog rows (>= 20: Paint Liveries 20..27 and Drop-Pod Accents 30..33)
        for (int i = 0; i < CosmeticCatalog.All.Count; i++)
        {
            CosmeticDef def = CosmeticCatalog.All[i];
            if (def.LutRow < CosmeticCatalog.MinCustomLutRow || def.Palette is not { } p)
            {
                continue;
            }
            CosmeticColorRgb armorLin = p.ArmorLinear;
            CosmeticColorRgb accentLin = p.AccentLinear;
            CosmeticColorRgb glowLin = p.GlowLinear;
            WriteRow(
                img,
                def.LutRow,
                new Color(armorLin.R, armorLin.G, armorLin.B, 1.0f),
                p.ArmorMetallic,
                p.ArmorRoughness,
                new Color(accentLin.R, accentLin.G, accentLin.B, p.AccentEmit),
                p.AccentMetallic,
                p.AccentRoughness,
                new Color(glowLin.R, glowLin.G, glowLin.B, p.OverrideGlow ? 1.0f : 0.0f));
        }

        _sharedImage = img;
        return _sharedImage;
    }

    public static ImageTexture GetSharedTexture()
    {
        if (_sharedTexture is not null)
        {
            return _sharedTexture;
        }
        _sharedTexture = ImageTexture.CreateFromImage(GetSharedImage());
        return _sharedTexture;
    }

    private static void WriteRow(
        Image img,
        int row,
        Color armor,
        float armorMet,
        float armorRgh,
        Color accent,
        float accentMet,
        float accentRgh,
        Color glow)
    {
        img.SetPixel(0, row, armor);
        img.SetPixel(1, row, accent);
        img.SetPixel(2, row, glow);
        img.SetPixel(3, row, new Color(armorMet, armorRgh, accentMet, accentRgh));
    }
}

/// <summary>
/// Unified MultiMeshInstance3D part pool sharing <c>mech_paint.gdshader</c> in vertex-material mode.
/// Collapses all live vehicle limbs, armor chunks, mounted gear, salvage drops, and tumbling debris
/// sharing the same single-surface <see cref="ArrayMesh"/> into one <see cref="MultiMeshInstance3D"/>
/// draw call with per-instance <c>INSTANCE_CUSTOM = (scorch, heat_glow, role_tint_index, alpha)</c>.
/// </summary>
public partial class MultiMeshPartPool : Node3D
{
    private readonly record struct PendingInstance(
        Transform3D Xform,
        Color Custom,
        bool WantsShadow,
        Vector3 WorldCenter,
        float ScaledRadius);

    private sealed class PoolBucket
    {
        public required ArrayMesh Mesh;
        public required Vector3 LocalCenter;
        public required float LocalRadius;
        public required MultiMesh MultiMesh;
        public required MultiMeshInstance3D Node;
        public readonly List<PendingInstance> Pending = new(16);
        public float[]? StagingBuffer;
    }

    private readonly Dictionary<ulong, PoolBucket> _buckets = new();
    private readonly List<PoolBucket> _bucketList = new();
    private readonly (System.Numerics.Vector3 N, float D)[] _frustumPlanes = new (System.Numerics.Vector3, float)[6];
    private ShaderMaterial _sharedMat = null!;
    private bool _hasFrustum;
    private Vector3 _camPos;

    public int BucketCount => _bucketList.Count;
    public int ActiveBucketCount { get; private set; }
    public int TotalSubmittedInstances { get; private set; }

    internal int GetVisibleInstanceCount(ArrayMesh? mesh) =>
        mesh is not null && _buckets.TryGetValue(mesh.GetInstanceId(), out PoolBucket? b) && b.Node.Visible
            ? b.MultiMesh.VisibleInstanceCount
            : 0;

    public override void _Ready()
    {
        Shader shader = GD.Load<Shader>("res://mech_paint.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://mech_paint.gdshader for MultiMeshPartPool.");
        _sharedMat = new ShaderMaterial { Shader = shader };
        _sharedMat.SetShaderParameter("use_vertex_material", true);
        _sharedMat.SetShaderParameter("heat_emission_energy", 2.6f);
        _sharedMat.SetShaderParameter("paint_palette_lut", CosmeticPaletteLut.GetSharedTexture());
        _sharedMat.SetShaderParameter("use_palette_lut", true);
    }

    public void EnsureInitialized()
    {
        if (_sharedMat is null)
        {
            _Ready();
        }
    }

    public void BeginFrame(Camera3D? cam)
    {
        EnsureInitialized();
        TotalSubmittedInstances = 0;

        for (int i = 0; i < _bucketList.Count; i++)
        {
            _bucketList[i].Pending.Clear();
        }

        if (cam is not null && cam.IsInsideTree() && cam.Projection == Camera3D.ProjectionType.Perspective)
        {
            _camPos = cam.GlobalPosition;
            var xf = cam.GlobalTransform;
            var basis = xf.Basis;
            var origin = xf.Origin;
            var vp = cam.GetViewport();
            var vpSize = vp is not null ? vp.GetVisibleRect().Size : Vector2.Zero;
            float aspect = (vpSize.X > 1f && vpSize.Y > 1f) ? (vpSize.X / vpSize.Y) : (16f / 9f);
            float farDist = MathF.Max(cam.Far, 4000f);
            _hasFrustum = TerrainQuadtree.BuildAnalyticFrustumPlanes(
                new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
                new System.Numerics.Vector3(basis.X.X, basis.X.Y, basis.X.Z),
                new System.Numerics.Vector3(basis.Y.X, basis.Y.Y, basis.Y.Z),
                new System.Numerics.Vector3(-basis.Z.X, -basis.Z.Y, -basis.Z.Z),
                cam.Fov,
                cam.KeepAspect == Camera3D.KeepAspectEnum.Width,
                aspect,
                cam.Near,
                farDist,
                _frustumPlanes,
                marginScale: 1.03f);
            return;
        }
        _hasFrustum = false;
    }

    public void Submit(
        ArrayMesh mesh,
        in Transform3D worldXform,
        in Color customData,
        bool wantsShadow)
    {
        if (mesh is null || mesh.GetSurfaceCount() == 0)
        {
            return;
        }

        PoolBucket bucket = GetOrCreateBucket(mesh);

        Basis b = worldXform.Basis;
        float maxScaleSq = MathF.Max(
            b.Column0.LengthSquared(),
            MathF.Max(b.Column1.LengthSquared(), b.Column2.LengthSquared()));
        float scale = MathF.Sqrt(MathF.Max(0.0001f, maxScaleSq));
        float scaledRadius = bucket.LocalRadius * scale;
        Vector3 worldCenter = worldXform * bucket.LocalCenter;

        if (_hasFrustum && !IsSphereInFrustum(worldCenter, scaledRadius))
        {
            return;
        }

        bool castShadow = wantsShadow && bucket.LocalRadius >= 0.45f;
        if (castShadow && _hasFrustum)
        {
            float maxShadowDist = 120f + scaledRadius;
            if (worldCenter.DistanceSquaredTo(_camPos) > maxShadowDist * maxShadowDist)
            {
                castShadow = false;
            }
        }

        bucket.Pending.Add(new PendingInstance(worldXform, customData, castShadow, worldCenter, scaledRadius));
        TotalSubmittedInstances++;
    }

    public void EndFrame()
    {
        int active = 0;
        for (int i = 0; i < _bucketList.Count; i++)
        {
            PoolBucket bucket = _bucketList[i];
            int count = bucket.Pending.Count;
            if (count == 0)
            {
                MultiMeshBufferHelper.Commit16(bucket.MultiMesh, ref bucket.StagingBuffer, 0);
                bucket.Node.Visible = false;
                continue;
            }

            active++;
            if (bucket.MultiMesh.InstanceCount < count)
            {
                bucket.MultiMesh.InstanceCount = Math.Max(16, count * 2);
            }

            float[] staging = MultiMeshBufferHelper.EnsureStagingBuffer16(bucket.MultiMesh, ref bucket.StagingBuffer);

            Vector3 aabbMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 aabbMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool anyShadow = false;

            for (int k = 0; k < count; k++)
            {
                PendingInstance inst = bucket.Pending[k];
                Transform3D xf = inst.Xform;
                Color custom = inst.Custom;
                MultiMeshBufferHelper.WriteInstance16(staging, k, in xf, in custom);
                if (inst.WantsShadow)
                {
                    anyShadow = true;
                }

                Vector3 r = new(inst.ScaledRadius, inst.ScaledRadius, inst.ScaledRadius);
                Vector3 lo = inst.WorldCenter - r;
                Vector3 hi = inst.WorldCenter + r;
                aabbMin = new Vector3(MathF.Min(aabbMin.X, lo.X), MathF.Min(aabbMin.Y, lo.Y), MathF.Min(aabbMin.Z, lo.Z));
                aabbMax = new Vector3(MathF.Max(aabbMax.X, hi.X), MathF.Max(aabbMax.Y, hi.Y), MathF.Max(aabbMax.Z, hi.Z));
            }

            MultiMeshBufferHelper.Commit16(bucket.MultiMesh, ref bucket.StagingBuffer, count);
            bucket.Node.CustomAabb = new Aabb(aabbMin, aabbMax - aabbMin);
            bucket.Node.CastShadow = anyShadow
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off;
            bucket.Node.Visible = true;
        }
        ActiveBucketCount = active;
    }

    public void ClearAll()
    {
        for (int i = 0; i < _bucketList.Count; i++)
        {
            PoolBucket bucket = _bucketList[i];
            bucket.Pending.Clear();
            bucket.MultiMesh.VisibleInstanceCount = 0;
            bucket.Node.Visible = false;
        }
        ActiveBucketCount = 0;
        TotalSubmittedInstances = 0;
    }

    private PoolBucket GetOrCreateBucket(ArrayMesh mesh)
    {
        ulong id = mesh.GetInstanceId();
        if (_buckets.TryGetValue(id, out PoolBucket? existing))
        {
            return existing;
        }

        Aabb aabb = mesh.GetAabb();
        Vector3 localCenter = aabb.GetCenter();
        float localRadius = MathF.Max(0.2f, aabb.Size.Length() * 0.5f);

        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = mesh,
            InstanceCount = 16,
            VisibleInstanceCount = 0
        };
        var mmi = new MultiMeshInstance3D
        {
            Name = $"MMPool_{_bucketList.Count}",
            Multimesh = mm,
            MaterialOverride = _sharedMat,
            Visible = false,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(mmi);

        var created = new PoolBucket
        {
            Mesh = mesh,
            LocalCenter = localCenter,
            LocalRadius = localRadius,
            MultiMesh = mm,
            Node = mmi
        };
        _buckets[id] = created;
        _bucketList.Add(created);
        return created;
    }

    private bool IsSphereInFrustum(Vector3 center, float radius) =>
        TerrainQuadtree.IsSphereInFrustum(_frustumPlanes, center.X, center.Y, center.Z, radius + 1.5f);
}
