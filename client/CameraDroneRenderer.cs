using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders all server-authoritative Imperial Broadcast camera drones (up to <see cref="CameraDroneSwarm.MaxCapacity"/> = 320)
/// in strictly &lt;= 2 GPU MultiMesh draw calls with zero per-drone <see cref="Node3D"/>s and zero <see cref="SpotLight3D"/>s:
/// <list type="bullet">
///   <item>Draw call #1: Faceted Imperial camera drone hulls, pulsing red/amber tally-LEDs, and velocity-elongated incandescent orbital reentry streaks (<c>camera_drone.gdshader</c>).</item>
///   <item>Draw call #2 (night/storm only; hidden in daylight): Frustum-culled volumetric downward spotlight cones (&lt;= 160 instances, <c>drone_beam_cone.gdshader</c> sharing <c>beam_cone_common.gdshaderinc</c>).</item>
/// </list>
/// </summary>
public partial class CameraDroneRenderer : Node3D
{
    public const int MaxHullInstances = CameraDroneSwarm.MaxCapacity;
    public const int MaxConeInstances = 160;
    public const float ConeLengthM = 34.0f;
    public const float ConeTipRadiusM = 0.24f;
    public const float ConeEndRadiusM = 5.4f;

    private struct ConeCandidate
    {
        public Vector3 Origin;
        public Vector3 AimDir;
        public float SortScore;
        public float Intensity;
        public float AlertMix;
        public float Phase;
    }

    private readonly CameraDroneRenderSample[] _samples = new CameraDroneRenderSample[MaxHullInstances];
    private readonly ConeCandidate[] _coneCandidates = new ConeCandidate[MaxHullInstances];
    private readonly float[] _reentryEmberCooldown = new float[MaxHullInstances];
    private readonly (System.Numerics.Vector3 N, float D)[] _frustumPlanes = new (System.Numerics.Vector3, float)[6];

    private ArrayMesh _hullMesh = null!;
    private ArrayMesh _coneMesh = null!;
    private ShaderMaterial _hullMat = null!;
    private ShaderMaterial _coneMat = null!;
    private MultiMesh _hullMultiMesh = null!;
    private MultiMesh _coneMultiMesh = null!;
    private MultiMeshInstance3D _hullMultiMeshInstance = null!;
    private MultiMeshInstance3D _coneMultiMeshInstance = null!;
    private float[]? _hullStaging;
    private float[]? _coneStaging;

    private TerrainQuality _quality = TerrainQuality.High;
    private float _nightFactor;
    private float _stormDarkness;
    private bool _initialized;

    public ArrayMesh HullMesh
    {
        get
        {
            EnsureInitialized();
            return _hullMesh;
        }
    }

    public MultiMesh HullMultiMesh
    {
        get
        {
            EnsureInitialized();
            return _hullMultiMesh;
        }
    }

    public MultiMesh ConeMultiMesh
    {
        get
        {
            EnsureInitialized();
            return _coneMultiMesh;
        }
    }

    public MultiMeshInstance3D HullMultiMeshInstance
    {
        get
        {
            EnsureInitialized();
            return _hullMultiMeshInstance;
        }
    }

    public MultiMeshInstance3D ConeMultiMeshInstance
    {
        get
        {
            EnsureInitialized();
            return _coneMultiMeshInstance;
        }
    }

    public int HullVisibleCount { get; private set; }
    public int ConeVisibleCount { get; private set; }
    public int HullStagingLength => _hullStaging?.Length ?? 0;
    public int ConeStagingLength => _coneStaging?.Length ?? 0;
    public float CurrentActivation { get; private set; }

    public static float GetMaxBeamDistance(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Medium => 220f,
        TerrainQuality.Ultra => 380f,
        _ => 320f
    };

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        _hullMesh = BuildImperialDroneHullMesh();
        _coneMesh = FloodlightRenderer.BuildTruncatedConeMesh(ConeLengthM, ConeTipRadiusM, ConeEndRadiusM, radialSegs: 14);

        Shader hullShader = GD.Load<Shader>("res://camera_drone.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://camera_drone.gdshader");
        _hullMat = new ShaderMaterial { Shader = hullShader };

        Shader coneShader = GD.Load<Shader>("res://drone_beam_cone.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://drone_beam_cone.gdshader");
        _coneMat = new ShaderMaterial { Shader = coneShader };
        _coneMat.SetShaderParameter("activation", 0f);
        _coneMat.SetShaderParameter("cone_length", ConeLengthM);
        _coneMat.SetShaderParameter("cone_r0", ConeTipRadiusM);
        _coneMat.SetShaderParameter("cone_r1", ConeEndRadiusM);
        _coneMat.SetShaderParameter("max_beam_dist", GetMaxBeamDistance(_quality));

        var arenaAabb = new Aabb(new Vector3(-1700f, -120f, -1700f), new Vector3(3400f, 1200f, 3400f));

        _hullMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = _hullMesh,
            InstanceCount = MaxHullInstances,
            VisibleInstanceCount = 0
        };
        _hullStaging = MultiMeshBufferHelper.EnsureStagingBuffer16(_hullMultiMesh, ref _hullStaging);

        _hullMultiMeshInstance = new MultiMeshInstance3D
        {
            Name = "CameraDroneHulls",
            Multimesh = _hullMultiMesh,
            MaterialOverride = _hullMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = arenaAabb,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_hullMultiMeshInstance);

        _coneMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = _coneMesh,
            InstanceCount = MaxConeInstances,
            VisibleInstanceCount = 0
        };
        _coneStaging = MultiMeshBufferHelper.EnsureStagingBuffer16(_coneMultiMesh, ref _coneStaging);

        _coneMultiMeshInstance = new MultiMeshInstance3D
        {
            Name = "CameraDroneBeamCones",
            Multimesh = _coneMultiMesh,
            MaterialOverride = _coneMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = arenaAabb,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_coneMultiMeshInstance);
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        if (settings is null)
        {
            return;
        }
        _quality = settings.TerrainQuality;
        if (_coneMat is not null)
        {
            _coneMat.SetShaderParameter("max_beam_dist", GetMaxBeamDistance(_quality));
        }
    }

    public void SetAtmosphereLighting(float nightFactor, WeatherState? weather)
    {
        _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        _stormDarkness = weather is not null
            ? FloodlightLightingMath.ComputeStormDarkness(weather)
            : 0f;
    }

    public void Clear()
    {
        if (!_initialized)
        {
            return;
        }
        Array.Clear(_reentryEmberCooldown);
        MultiMeshBufferHelper.Commit16(_hullMultiMesh, ref _hullStaging, 0);
        MultiMeshBufferHelper.Commit16(_coneMultiMesh, ref _coneStaging, 0);
        _hullMultiMeshInstance.Visible = false;
        _coneMultiMeshInstance.Visible = false;
        HullVisibleCount = 0;
        ConeVisibleCount = 0;
        CurrentActivation = 0f;
    }

    public void Sync(
        IClientArenaSession session,
        float dt,
        float alpha,
        Camera3D? cam,
        bool hasCam,
        Vector3 camPos,
        GpuSparksSystem? gpuSparks,
        int excludedDroneId = -1)
    {
        EnsureInitialized();

        float activation = FloodlightLightingMath.ComputeActivation(_nightFactor, _stormDarkness);
        CurrentActivation = activation;
        _coneMat.SetShaderParameter("activation", activation);

        int capacity = session.CameraDroneCapacity;
        if (capacity <= 0)
        {
            HideAll();
            return;
        }

        int sampleCount = session.SampleInterpolatedCameraDrones(alpha, _samples.AsSpan(0, Math.Min(capacity, MaxHullInstances)));
        if (sampleCount <= 0)
        {
            HideAll();
            return;
        }

        float safeDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.1f) : 0f;
        bool hasFrustum = false;
        if (hasCam && cam is not null && cam.IsInsideTree() && cam.Projection == Camera3D.ProjectionType.Perspective)
        {
            var xf = cam.GlobalTransform;
            var basis = xf.Basis;
            var origin = xf.Origin;
            var vp = cam.GetViewport();
            var vpSize = vp is not null ? vp.GetVisibleRect().Size : Vector2.Zero;
            float aspect = (vpSize.X > 1f && vpSize.Y > 1f) ? (vpSize.X / vpSize.Y) : (16f / 9f);
            float farDist = MathF.Max(cam.Far, 4000f);
            hasFrustum = TerrainQuadtree.BuildAnalyticFrustumPlanes(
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
        }

        float[] hullBuf = MultiMeshBufferHelper.EnsureStagingBuffer16(_hullMultiMesh, ref _hullStaging);
        int hullWritten = 0;

        bool conesEnabled = activation > 0.01f;
        float maxBeamDist = GetMaxBeamDistance(_quality);
        float maxBeamDistSq = maxBeamDist * maxBeamDist;
        float coneHalfLen = ConeLengthM * 0.5f;
        float coneBoundRadius = MathF.Sqrt(coneHalfLen * coneHalfLen + ConeEndRadiusM * ConeEndRadiusM);
        int coneCandidateCount = 0;

        for (int i = 0; i < sampleCount; i++)
        {
            ref readonly CameraDroneRenderSample s = ref _samples[i];
            if (s.Lifecycle == CameraDroneLifecycle.DestroyedPause ||
                (excludedDroneId >= 0 && s.DroneId == excludedDroneId))
            {
                continue;
            }

            Vector3 pos = new(s.Pos.X, s.Pos.Y, s.Pos.Z);
            if (!pos.IsFinite())
            {
                continue;
            }

            Vector3 vel = new(s.Vel.X, s.Vel.Y, s.Vel.Z);
            float cosP = MathF.Cos(s.Pitch);
            Vector3 aimDir = new(MathF.Sin(s.Yaw) * cosP, MathF.Sin(s.Pitch), MathF.Cos(s.Yaw) * cosP);
            if (!aimDir.IsFinite() || aimDir.LengthSquared() < 1e-4f)
            {
                aimDir = new Vector3(0f, -0.45f, 0.893f);
            }
            else
            {
                aimDir = aimDir.Normalized();
            }

            float phase = ((s.DroneId * 2654435761u) & 0xFFFFu) / 65535f;
            float scorch = s.HealthQuarter switch
            {
                >= 3 => 0f,
                2 => 0.38f,
                1 => 0.78f,
                _ => 0.95f
            };

            float tallyState = s.Intensity switch
            {
                CameraDroneIntensity.SwatAlert => 1.0f,
                CameraDroneIntensity.Promising => 0.72f,
                CameraDroneIntensity.Skirmish => 0.58f,
                _ => 0.28f
            };

            float plasmaHeat = 0f;
            Transform3D hullXform;

            if (s.Lifecycle == CameraDroneLifecycle.Reentry)
            {
                float speed = vel.IsFinite() ? vel.Length() : 0f;
                Vector3 streakDir = speed > 1.5f ? vel / speed : aimDir;
                Basis streakBasis = BuildRightHandedForwardBasis(streakDir);
                float speedT = Math.Clamp((speed - 25f) / 100f, 0f, 1f);
                float scaleXY = 0.44f + speedT * 0.14f;
                float scaleZ = 3.8f + speedT * 5.2f;
                hullXform = new Transform3D(streakBasis.ScaledLocal(new Vector3(scaleXY, scaleXY, scaleZ)), pos);
                plasmaHeat = Math.Clamp(0.45f + speedT * 0.55f, 0f, 1f);
                tallyState = 1.0f;

                int slotIdx = s.DroneId < MaxHullInstances ? s.DroneId : i;
                _reentryEmberCooldown[slotIdx] -= safeDt;
                if (gpuSparks is not null &&
                    _reentryEmberCooldown[slotIdx] <= 0f &&
                    (!hasCam || pos.DistanceSquaredTo(camPos) <= 380f * 380f))
                {
                    _reentryEmberCooldown[slotIdx] = 0.085f;
                    gpuSparks.EmitEmberBurst(
                        pos - streakDir * 1.1f,
                        count: 2,
                        hdrColor: new Color(4.6f, 1.9f, 0.45f, 0.95f),
                        spreadSpeed: 2.4f,
                        widthM: 0.042f);
                }
            }
            else
            {
                // Keep drone body level with slight forward tilt toward subject while gimbal/cone aims down
                float tiltPitch = Math.Clamp(s.Pitch * 0.30f, -0.26f, 0.10f);
                float cosT = MathF.Cos(tiltPitch);
                Vector3 hullFwd = new(MathF.Sin(s.Yaw) * cosT, MathF.Sin(tiltPitch), MathF.Cos(s.Yaw) * cosT);
                Basis hullBasis = BuildRightHandedForwardBasis(hullFwd);
                hullXform = new Transform3D(hullBasis, pos);

                if (conesEnabled && s.SpotlightOn)
                {
                    Vector3 coneOrigin = pos + aimDir * 0.42f + new Vector3(0f, -0.18f, 0f);
                    float distSq = hasCam ? coneOrigin.DistanceSquaredTo(camPos) : 0f;
                    if (!hasCam || distSq <= maxBeamDistSq)
                    {
                        Vector3 sphereCenter = coneOrigin + aimDir * coneHalfLen;
                        if (!hasFrustum || IsSphereInFrustum(sphereCenter, coneBoundRadius))
                        {
                            float coneIntensity = s.Intensity switch
                            {
                                CameraDroneIntensity.SwatAlert => 1.35f,
                                CameraDroneIntensity.Promising => 1.18f,
                                CameraDroneIntensity.Skirmish => 0.96f,
                                _ => 0.62f
                            };
                            float alertMix = s.Intensity switch
                            {
                                CameraDroneIntensity.SwatAlert => 1.0f,
                                CameraDroneIntensity.Promising => 0.45f,
                                CameraDroneIntensity.Skirmish => 0.35f,
                                _ => 0.0f
                            };
                            float prioMult = s.Intensity switch
                            {
                                CameraDroneIntensity.SwatAlert => 0.45f,
                                CameraDroneIntensity.Promising => 0.65f,
                                CameraDroneIntensity.Skirmish => 0.78f,
                                _ => 1.0f
                            };

                            _coneCandidates[coneCandidateCount++] = new ConeCandidate
                            {
                                Origin = coneOrigin,
                                AimDir = aimDir,
                                SortScore = distSq * prioMult,
                                Intensity = coneIntensity,
                                AlertMix = alertMix,
                                Phase = phase
                            };
                        }
                    }
                }
            }

            if (hullWritten < MaxHullInstances)
            {
                Color custom = new(scorch, tallyState, plasmaHeat, phase);
                MultiMeshBufferHelper.WriteInstance16(hullBuf, hullWritten++, in hullXform, in custom);
            }
        }

        MultiMeshBufferHelper.Commit16(_hullMultiMesh, ref _hullStaging, hullWritten);
        _hullMultiMeshInstance.Visible = hullWritten > 0;
        HullVisibleCount = hullWritten;

        if (!conesEnabled || coneCandidateCount <= 0)
        {
            MultiMeshBufferHelper.Commit16(_coneMultiMesh, ref _coneStaging, 0);
            _coneMultiMeshInstance.Visible = false;
            ConeVisibleCount = 0;
            return;
        }

        if (coneCandidateCount > MaxConeInstances)
        {
            Array.Sort(_coneCandidates, 0, coneCandidateCount, ConeCandidateComparer.Instance);
            coneCandidateCount = MaxConeInstances;
        }

        float[] coneBuf = MultiMeshBufferHelper.EnsureStagingBuffer16(_coneMultiMesh, ref _coneStaging);
        for (int c = 0; c < coneCandidateCount; c++)
        {
            ref readonly ConeCandidate cand = ref _coneCandidates[c];
            Basis coneBasis = BuildRightHandedForwardBasis(cand.AimDir);
            Transform3D coneXform = new(coneBasis, cand.Origin);
            Color coneCustom = new(cand.Intensity, cand.AlertMix, 1.0f, cand.Phase);
            MultiMeshBufferHelper.WriteInstance16(coneBuf, c, in coneXform, in coneCustom);
        }

        MultiMeshBufferHelper.Commit16(_coneMultiMesh, ref _coneStaging, coneCandidateCount);
        _coneMultiMeshInstance.Visible = true;
        ConeVisibleCount = coneCandidateCount;
    }

    private void HideAll()
    {
        MultiMeshBufferHelper.Commit16(_hullMultiMesh, ref _hullStaging, 0);
        MultiMeshBufferHelper.Commit16(_coneMultiMesh, ref _coneStaging, 0);
        _hullMultiMeshInstance.Visible = false;
        _coneMultiMeshInstance.Visible = false;
        HullVisibleCount = 0;
        ConeVisibleCount = 0;
    }

    private bool IsSphereInFrustum(Vector3 center, float radius) =>
        TerrainQuadtree.IsSphereInFrustum(_frustumPlanes, center.X, center.Y, center.Z, radius);

    /// <summary>
    /// Constructs a right-handed orthonormal basis with +Z pointing along <paramref name="forward"/>
    /// (matching both <see cref="FloodlightRenderer.BuildTruncatedConeMesh"/> cone axis and our drone hull +Z nose).
    /// </summary>
    internal static Basis BuildRightHandedForwardBasis(Vector3 forward)
    {
        Vector3 eZ = forward.LengthSquared() > 1e-6f ? forward.Normalized() : Vector3.Back;
        Vector3 refUp = MathF.Abs(eZ.Y) > 0.96f ? Vector3.Right : Vector3.Up;
        Vector3 eX = refUp.Cross(eZ).Normalized();
        Vector3 eY = eZ.Cross(eX).Normalized();
        return new Basis(eX, eY, eZ);
    }

    /// <summary>
    /// Builds a single-surface faceted Imperial twin-rotor broadcast camera drone mesh (~180-220 tris)
    /// encoding <c>mech_paint.gdshader</c> vertex-material channels (<c>UV/UV2/COLOR</c>) so the exact
    /// same <see cref="ArrayMesh"/> renders in <c>camera_drone.gdshader</c> AND spawns directly as
    /// physical wreckage in <see cref="DebrisSystem"/> -&gt; <see cref="MultiMeshPartPool"/>.
    /// </summary>
    private static ArrayMesh BuildImperialDroneHullMesh()
    {
        var verts = new List<Vector3>(192);
        var norms = new List<Vector3>(192);
        var uvs = new List<Vector2>(192);
        var uv2s = new List<Vector2>(192);
        var cols = new List<Color>(192);
        var indices = new List<int>(360);

        // Palette in linear space (mech_paint vertex-material convention: UV=(R,G), UV2=(B, band*2 + rough))
        // band 0 = composite matte, band 1 = gunmetal alloy, band 2 = machined metal, band 5 = emissive LED/lens
        Color hullGunmetal = new(0.052f, 0.058f, 0.068f);
        Color darkCarbon = new(0.024f, 0.026f, 0.032f);
        Color machinedMetal = new(0.16f, 0.18f, 0.21f);
        Color lensCyan = new(0.68f, 0.90f, 1.00f);
        Color tallyCrimson = new(0.98f, 0.14f, 0.06f);

        // 1. Central armored broadcast chassis (tapered wedge nose pointing +Z)
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, 0.04f, -0.02f),
            size: new Vector3(0.56f, 0.30f, 0.96f),
            albedo: hullGunmetal, band: 1, rough: 0.38f, ao: 0.88f, edge: 0.72f, partTag: 0.12f);

        // 2. Forward nose cowl (streamlined wedge around optics)
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, 0.06f, 0.52f),
            size: new Vector3(0.38f, 0.22f, 0.28f),
            albedo: hullGunmetal, band: 1, rough: 0.34f, ao: 0.92f, edge: 0.85f, partTag: 0.15f);

        // 3. Twin outboard rotor cross-boom
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, 0.08f, -0.04f),
            size: new Vector3(1.42f, 0.10f, 0.22f),
            albedo: darkCarbon, band: 0, rough: 0.62f, ao: 0.78f, edge: 0.55f, partTag: 0.18f);

        // 4. Left & right ducted-fan thruster shrouds
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(-0.72f, 0.06f, -0.02f),
            size: new Vector3(0.34f, 0.22f, 0.58f),
            albedo: darkCarbon, band: 0, rough: 0.54f, ao: 0.82f, edge: 0.68f, partTag: 0.22f);
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0.72f, 0.06f, -0.02f),
            size: new Vector3(0.34f, 0.22f, 0.58f),
            albedo: darkCarbon, band: 0, rough: 0.54f, ao: 0.82f, edge: 0.68f, partTag: 0.22f);

        // 5. Rear dorsal Imperial telemetry fin / antenna spine
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, 0.26f, -0.34f),
            size: new Vector3(0.08f, 0.26f, 0.42f),
            albedo: machinedMetal, band: 2, rough: 0.30f, ao: 0.90f, edge: 0.82f, partTag: 0.28f);

        // 6. Underslung armored camera gimbal housing & optical barrel
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, -0.20f, 0.22f),
            size: new Vector3(0.34f, 0.26f, 0.42f),
            albedo: machinedMetal, band: 2, rough: 0.28f, ao: 0.80f, edge: 0.78f, partTag: 0.30f);

        // 7. Glowing forward camera spotlight lens aperture (band 5, partTag 0.56)
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, -0.21f, 0.45f),
            size: new Vector3(0.24f, 0.18f, 0.08f),
            albedo: lensCyan, band: 5, rough: 0.12f, ao: 1.0f, edge: 0.40f, partTag: 0.56f);

        // 8. Prominent Imperial broadcast tally-LED beacons (dorsal dome, ventral bar, wingtip strobes)
        // Band 5 + partTag 0.92 -> drives pulsing crimson/amber LEDs in camera_drone.gdshader
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, 0.25f, 0.22f),
            size: new Vector3(0.20f, 0.14f, 0.22f),
            albedo: tallyCrimson, band: 5, rough: 0.16f, ao: 1.0f, edge: 0.35f, partTag: 0.92f);
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0f, -0.35f, 0.26f),
            size: new Vector3(0.26f, 0.09f, 0.14f),
            albedo: tallyCrimson, band: 5, rough: 0.16f, ao: 1.0f, edge: 0.35f, partTag: 0.92f);
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(-0.91f, 0.08f, 0.04f),
            size: new Vector3(0.11f, 0.11f, 0.16f),
            albedo: tallyCrimson, band: 5, rough: 0.16f, ao: 1.0f, edge: 0.35f, partTag: 0.92f);
        AddBox(verts, norms, uvs, uv2s, cols, indices,
            center: new Vector3(0.91f, 0.08f, 0.04f),
            size: new Vector3(0.11f, 0.11f, 0.16f),
            albedo: tallyCrimson, band: 5, rough: 0.16f, ao: 1.0f, edge: 0.35f, partTag: 0.92f);

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV2] = uv2s.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = cols.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static void AddBox(
        List<Vector3> verts,
        List<Vector3> norms,
        List<Vector2> uvs,
        List<Vector2> uv2s,
        List<Color> cols,
        List<int> indices,
        Vector3 center,
        Vector3 size,
        Color albedo,
        int band,
        float rough,
        float ao,
        float edge,
        float partTag)
    {
        Vector3 h = size * 0.5f;
        Vector2 uv0 = new(albedo.R, albedo.G);
        Vector2 uv1 = new(albedo.B, band * 2.0f + Math.Clamp(rough, 0.08f, 0.95f));
        float heightNorm = Math.Clamp((center.Y + 0.5f) / 1.0f, 0f, 1f);
        Color c = new(ao, edge, partTag, heightNorm);

        // 6 faces with outward CW winding matching Godot front-face convention
        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(-h.X, -h.Y, h.Z),
            center + new Vector3(-h.X, h.Y, h.Z),
            center + new Vector3(h.X, h.Y, h.Z),
            center + new Vector3(h.X, -h.Y, h.Z),
            Vector3.Back, uv0, uv1, c);

        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(h.X, -h.Y, -h.Z),
            center + new Vector3(h.X, h.Y, -h.Z),
            center + new Vector3(-h.X, h.Y, -h.Z),
            center + new Vector3(-h.X, -h.Y, -h.Z),
            Vector3.Forward, uv0, uv1, c);

        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(h.X, -h.Y, h.Z),
            center + new Vector3(h.X, h.Y, h.Z),
            center + new Vector3(h.X, h.Y, -h.Z),
            center + new Vector3(h.X, -h.Y, -h.Z),
            Vector3.Right, uv0, uv1, c);

        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(-h.X, -h.Y, -h.Z),
            center + new Vector3(-h.X, h.Y, -h.Z),
            center + new Vector3(-h.X, h.Y, h.Z),
            center + new Vector3(-h.X, -h.Y, h.Z),
            Vector3.Left, uv0, uv1, c);

        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(-h.X, h.Y, h.Z),
            center + new Vector3(-h.X, h.Y, -h.Z),
            center + new Vector3(h.X, h.Y, -h.Z),
            center + new Vector3(h.X, h.Y, h.Z),
            Vector3.Up, uv0, uv1, c);

        AddQuad(verts, norms, uvs, uv2s, cols, indices,
            center + new Vector3(-h.X, -h.Y, -h.Z),
            center + new Vector3(-h.X, -h.Y, h.Z),
            center + new Vector3(h.X, -h.Y, h.Z),
            center + new Vector3(h.X, -h.Y, -h.Z),
            Vector3.Down, uv0, uv1, c);
    }

    private static void AddQuad(
        List<Vector3> verts,
        List<Vector3> norms,
        List<Vector2> uvs,
        List<Vector2> uv2s,
        List<Color> cols,
        List<int> indices,
        Vector3 v0,
        Vector3 v1,
        Vector3 v2,
        Vector3 v3,
        Vector3 normal,
        Vector2 uv0,
        Vector2 uv1,
        Color col)
    {
        int b = verts.Count;
        verts.Add(v0);
        verts.Add(v1);
        verts.Add(v2);
        verts.Add(v3);
        norms.Add(normal);
        norms.Add(normal);
        norms.Add(normal);
        norms.Add(normal);
        uvs.Add(uv0);
        uvs.Add(uv0);
        uvs.Add(uv0);
        uvs.Add(uv0);
        uv2s.Add(uv1);
        uv2s.Add(uv1);
        uv2s.Add(uv1);
        uv2s.Add(uv1);
        cols.Add(col);
        cols.Add(col);
        cols.Add(col);
        cols.Add(col);

        indices.Add(b);
        indices.Add(b + 1);
        indices.Add(b + 2);
        indices.Add(b);
        indices.Add(b + 2);
        indices.Add(b + 3);
    }

    private sealed class ConeCandidateComparer : IComparer<ConeCandidate>
    {
        public static readonly ConeCandidateComparer Instance = new();
        public int Compare(ConeCandidate a, ConeCandidate b) => a.SortScore.CompareTo(b.SortScore);
    }
}
