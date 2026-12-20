using System;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Flow-coupled GPU particle system (<see cref="GpuParticles3D"/>, 65,536 capacity) driven by
/// the global <c>rtd_flow_field</c> <see cref="Texture3Drd"/> + <c>Tri3D</c> curl streams for
/// stochastic opaque HDR sparks, buoyant embers, flow-entrained dust motes, and muzzle starbursts.
/// </summary>
public partial class GpuSparksSystem : Node3D
{
    public const int Capacity = 65536;

    public const int TypeVelocitySpark = 0;
    public const int TypeBuoyantEmber = 1;
    public const int TypeDustMote = 2;
    public const int TypeMuzzleStarburst = 3;
    public const int TypeAshFlake = 4;

    private const uint EmitFlagsAll = (uint)(
        GpuParticles3D.EmitFlags.Position |
        GpuParticles3D.EmitFlags.Velocity |
        GpuParticles3D.EmitFlags.Color |
        GpuParticles3D.EmitFlags.Custom);

    private GpuParticles3D _particles = null!;
    private ShaderMaterial _processMat = null!;
    private ShaderMaterial _drawMat = null!;
    private bool _initialized;
    private uint _rng = 0x9E3779B9u;
    private float _burstScale = 1.0f;

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _burstScale = settings.TerrainQuality switch
        {
            TerrainQuality.Medium => 0.55f,
            _ => 1.00f
        };
    }

    private int ScaleBurstCount(int count) =>
        count <= 16 || _burstScale >= 0.99f ? count : Math.Max(16, (int)MathF.Round(count * _burstScale));

    public int TotalEmittedCount { get; private set; }
    public GpuParticles3D ParticlesNode => _particles;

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

        Shader processShader = GD.Load<Shader>("res://gpu_sparks_process.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://gpu_sparks_process.gdshader");
        Shader drawShader = GD.Load<Shader>("res://gpu_sparks_draw.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://gpu_sparks_draw.gdshader");

        _processMat = new ShaderMaterial { Shader = processShader };
        _drawMat = new ShaderMaterial { Shader = drawShader };

        var quad = new QuadMesh
        {
            Size = Vector2.One,
            Material = _drawMat
        };

        _particles = new GpuParticles3D
        {
            Name = "GpuSparks3D",
            Amount = Capacity,
            LocalCoords = false,
            Emitting = true,
            AmountRatio = 0.0f, // Keep GPU process active with zero automatic spawns
            Lifetime = 2.5f,
            FixedFps = 0,
            Explosiveness = 0.0f,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            VisibilityAabb = new Aabb(new Vector3(-1800f, -200f, -1800f), new Vector3(3600f, 2200f, 3600f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ProcessMaterial = _processMat,
            DrawPass1 = quad
        };
        AddChild(_particles);
    }

    public void ClearAll()
    {
        EnsureInitialized();
        TotalEmittedCount = 0;
        _particles.Restart();
        _particles.Emitting = true;
        _particles.AmountRatio = 0.0f;
    }

    public void Prewarm(Vector3 nearPos)
    {
        EnsureInitialized();
        EmitRaw(nearPos + new Vector3(0f, -20f, 0f), Vector3.Up * 0.1f, new Color(1f, 1f, 1f, 0.01f), 0.02f, 0.05f, TypeVelocitySpark, 1.0f);
        TotalEmittedCount = 0;
    }

    public void EmitMuzzleStarburst(Vector3 pos, Color hdrColor, float sizeM, float lifetimeSec)
    {
        EnsureInitialized();
        EmitRaw(pos, Vector3.Zero, hdrColor, Math.Clamp(sizeM, 0.25f, 0.90f), Math.Clamp(lifetimeSec, 0.05f, 0.14f), TypeMuzzleStarburst, 0f);
    }

    public void EmitSparkBurst(Vector3 pos, Vector3 normal, int count, Color hdrColor, float speed, float widthM = 0.026f)
    {
        EnsureInitialized();
        int scaled = ScaleBurstCount(count);
        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        BuildBasis(n, out Vector3 tangentA, out Vector3 tangentB);
        for (int i = 0; i < scaled; i++)
        {
            Vector3 dir = SampleConeDirection(n, tangentA, tangentB, maxHalfAngleRad: 0.78f, focusPow: 1.25f);
            float spd = speed * (0.55f + 0.85f * NextFloat());
            float life = 0.24f + 0.34f * NextFloat();
            Vector3 spawnPos = pos + n * 0.03f + tangentA * (NextSigned() * 0.03f) + tangentB * (NextSigned() * 0.03f);
            EmitRaw(spawnPos, dir * spd, hdrColor, widthM, life, TypeVelocitySpark, 0.85f);
        }
    }

    /// <summary>
    /// Emits impact sparks using an optional incoming projectile direction (<paramref name="inDir"/> = normalized
    /// vector from shooter toward hit point). When supplied, grazing hits spray a tight bright specular ricochet
    /// cone along <c>reflect(inDir, hitNormal)</c> surrounded by a wider molten spall fan; otherwise falls back
    /// to a symmetric normal-aligned cone.
    /// </summary>
    public void EmitImpact(
        Vector3 pos,
        Vector3 hitNormal,
        int count,
        Color hdrColor,
        float speed,
        float widthM = 0.026f,
        Vector3? inDir = null)
    {
        EnsureInitialized();
        Vector3 n = hitNormal.LengthSquared() > 1e-4f ? hitNormal.Normalized() : Vector3.Up;
        if (inDir is not { } rawIn || rawIn.LengthSquared() <= 1e-4f)
        {
            EmitSparkBurst(pos, n, count, hdrColor, speed, widthM);
            return;
        }

        Vector3 incoming = rawIn.Normalized();
        float dotIN = incoming.Dot(n);
        if (dotIN >= 0f)
        {
            // Incoming direction points away from or parallel to surface back-face; fall back to normal cone.
            EmitSparkBurst(pos, n, count, hdrColor, speed, widthM);
            return;
        }

        int scaled = ScaleBurstCount(count);
        Vector3 reflDir = incoming - n * (2f * dotIN);
        if (reflDir.LengthSquared() < 1e-4f)
        {
            reflDir = n;
        }
        else
        {
            reflDir = reflDir.Normalized();
        }

        // Grazing factor: 0 = head-on perpendicular impact, 1 = shallow grazing ricochet.
        float grazing = Math.Clamp(1f - MathF.Abs(dotIN), 0f, 1f);
        float coreFraction = Mathf.Lerp(0.45f, 0.68f, grazing);
        int coreCount = Math.Max(1, (int)MathF.Round(scaled * coreFraction));
        float coreHalfAngle = Mathf.Lerp(0.56f, 0.22f, grazing);
        float spallHalfAngle = Mathf.Lerp(0.95f, 0.66f, grazing);

        Vector3 spallAxis = (reflDir * Mathf.Lerp(0.35f, 0.62f, grazing) + n * Mathf.Lerp(0.65f, 0.38f, grazing)).Normalized();
        BuildBasis(reflDir, out Vector3 reflA, out Vector3 reflB);
        BuildBasis(spallAxis, out Vector3 spallA, out Vector3 spallB);
        BuildBasis(n, out Vector3 surfA, out Vector3 surfB);

        Color hotCoreColor = new(hdrColor.R * 1.18f, hdrColor.G * 1.12f, hdrColor.B * 1.05f, hdrColor.A);
        for (int i = 0; i < scaled; i++)
        {
            bool isCore = i < coreCount;
            Vector3 dir = isCore
                ? SampleConeDirection(reflDir, reflA, reflB, coreHalfAngle, focusPow: 1.55f)
                : SampleConeDirection(spallAxis, spallA, spallB, spallHalfAngle, focusPow: 1.10f);

            // Keep sparks from diving back through the armor plane.
            float nd = dir.Dot(n);
            if (nd < 0.05f)
            {
                dir = (dir + n * (0.06f - nd)).Normalized();
            }

            float spd = isCore
                ? speed * (0.95f + 0.55f * NextFloat())
                : speed * (0.48f + 0.62f * NextFloat());
            float life = isCore
                ? 0.22f + 0.28f * NextFloat()
                : 0.28f + 0.36f * NextFloat();
            Vector3 spawnPos = pos + n * 0.03f + surfA * (NextSigned() * 0.025f) + surfB * (NextSigned() * 0.025f);
            EmitRaw(spawnPos, dir * spd, isCore ? hotCoreColor : hdrColor, isCore ? widthM : widthM * 0.90f, life, TypeVelocitySpark, isCore ? 0.72f : 1.05f);
        }
    }

    public void EmitAshFlakes(Vector3 pos, int count, float spreadRadius = 1.4f, float speed = 2.6f, float widthM = 0.065f, float lifeMin = 1.6f, float lifeMax = 3.6f)
    {
        EnsureInitialized();
        int scaled = ScaleBurstCount(count);
        float minL = MathF.Max(0.25f, lifeMin);
        float maxL = MathF.Max(minL + 0.1f, lifeMax);
        for (int i = 0; i < scaled; i++)
        {
            float ang = NextFloat() * MathF.Tau;
            float r = MathF.Sqrt(NextFloat()) * MathF.Max(0.05f, spreadRadius);
            Vector3 spawnPos = pos + new Vector3(MathF.Cos(ang) * r, NextFloat() * MathF.Max(0.2f, spreadRadius * 0.55f), MathF.Sin(ang) * r);
            Vector3 vel = new(NextSigned() * speed, 0.8f + NextFloat() * (speed * 1.15f), NextSigned() * speed);
            float shade = Mathf.Lerp(0.06f, 0.44f, NextFloat());
            Color ashColor = new(shade, shade * 0.96f, shade * 0.92f, 0.90f);
            float life = Mathf.Lerp(minL, maxL, NextFloat());
            EmitRaw(spawnPos, vel, ashColor, widthM, life, TypeAshFlake, 2.6f);
        }
    }

    public void EmitEmberBurst(Vector3 pos, int count, Color hdrColor, float spreadSpeed, float widthM = 0.030f)
    {
        EnsureInitialized();
        int scaled = ScaleBurstCount(count);
        for (int i = 0; i < scaled; i++)
        {
            Vector3 vel = new(NextSigned() * spreadSpeed, 2.5f + NextFloat() * 5.5f, NextSigned() * spreadSpeed);
            float life = 0.90f + NextFloat() * 1.25f;
            EmitRaw(pos + new Vector3(NextSigned() * 0.7f, NextFloat() * 0.6f, NextSigned() * 0.7f), vel, hdrColor, widthM, life, TypeBuoyantEmber, 1.5f);
        }
    }

    public void EmitPodAblationEmbers(Vector3 shoulderPos, Vector3 upTrail, float podScale, int count, Color hdrColor, float widthM = 0.030f)
    {
        EnsureInitialized();
        int scaled = ScaleBurstCount(count);
        Vector3 trailDir = upTrail.LengthSquared() > 1e-4f ? upTrail.Normalized() : Vector3.Up;
        Vector3 refVec = MathF.Abs(trailDir.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 tangentA = refVec.Cross(trailDir).Normalized();
        Vector3 tangentB = trailDir.Cross(tangentA).Normalized();
        float ringRadius = 1.32f * podScale;
        for (int i = 0; i < scaled; i++)
        {
            float ang = NextFloat() * MathF.Tau;
            Vector3 radial = tangentA * MathF.Cos(ang) + tangentB * MathF.Sin(ang);
            Vector3 spawnPos = shoulderPos + radial * (ringRadius * (0.85f + 0.25f * NextFloat())) + trailDir * (NextFloat() * 0.35f * podScale);
            float radialSpeed = (3.4f + NextFloat() * 4.8f) * podScale;
            float wakeSpeed = 9.0f + NextFloat() * 11.0f;
            Vector3 vel = radial * radialSpeed + trailDir * wakeSpeed;
            float life = 0.65f + NextFloat() * 0.95f;
            EmitRaw(spawnPos, vel, hdrColor, widthM, life, TypeBuoyantEmber, 1.6f);
        }
    }

    public void EmitDustMotes(Vector3 pos, Vector3 normal, int count, Color dustColor, float speed, float widthM = 0.065f)
    {
        EnsureInitialized();
        int scaled = ScaleBurstCount(count);
        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        for (int i = 0; i < scaled; i++)
        {
            float ang = NextFloat() * MathF.Tau;
            float spd = speed * (0.55f + 0.70f * NextFloat());
            Vector3 vel = new Vector3(MathF.Cos(ang) * spd, 0.8f + NextFloat() * 1.4f, MathF.Sin(ang) * spd) + n * (0.4f * spd);
            float life = 0.45f + NextFloat() * 0.45f;
            EmitRaw(pos + new Vector3(NextSigned() * 0.35f, 0.08f, NextSigned() * 0.35f), vel, dustColor, widthM, life, TypeDustMote, 3.6f);
        }
    }

    public void EmitThermalPoolEmber(Vector3 pos, float radius, Color accentCol)
    {
        EnsureInitialized();
        float ang = NextFloat() * MathF.Tau;
        float r = MathF.Sqrt(NextFloat()) * MathF.Max(0.5f, radius * 0.85f);
        Vector3 p = pos + new Vector3(MathF.Cos(ang) * r, 0.18f, MathF.Sin(ang) * r);
        Vector3 vel = new(NextSigned() * 0.7f, 2.0f + NextFloat() * 1.8f, NextSigned() * 0.7f);
        Color hdr = new(accentCol.R * 3.8f, accentCol.G * 3.8f, accentCol.B * 3.8f, 0.95f);
        EmitRaw(p, vel, hdr, 0.055f, 0.65f + NextFloat() * 0.45f, TypeBuoyantEmber, 1.4f);
    }

    public void EmitDropFlareShimmer(Vector3 pos, Color beaconCol)
    {
        EnsureInitialized();
        Vector3 p = pos + new Vector3(NextSigned() * 0.12f, 0.06f, NextSigned() * 0.12f);
        Vector3 vel = new(NextSigned() * 0.22f, 0.85f + NextFloat() * 0.55f, NextSigned() * 0.22f);
        Color hdr = new(beaconCol.R * 2.2f, beaconCol.G * 2.2f, beaconCol.B * 2.2f, 0.72f);
        EmitRaw(p, vel, hdr, 0.028f, 0.55f + NextFloat() * 0.30f, TypeBuoyantEmber, 1.6f);
    }

    public void EmitPodRetroSparksAndDust(Vector3 podBasePos, float agl, Color groundTint, Vector3 podUp, bool isContender)
    {
        EnsureInitialized();
        float scale = isContender ? 1.2f : 0.85f;
        Vector3 upDir = podUp.LengthSquared() > 1e-4f ? podUp.Normalized() : Vector3.Up;
        Vector3 refVec = MathF.Abs(upDir.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 tangentA = refVec.Cross(upDir).Normalized();
        Vector3 tangentB = upDir.Cross(tangentA).Normalized();
        Color sparkHdr = new(4.8f, 2.6f, 0.65f, 0.98f);
        int sparkCount = isContender ? 14 : 8;
        for (int i = 0; i < sparkCount; i++)
        {
            Vector3 vel = -upDir * (11f + NextFloat() * 7f) + tangentA * (NextSigned() * 7.5f) + tangentB * (NextSigned() * 7.5f);
            Vector3 spawnPos = podBasePos + upDir * 0.1f + tangentA * (NextSigned() * 0.7f) + tangentB * (NextSigned() * 0.7f);
            EmitRaw(spawnPos, vel, sparkHdr, 0.028f * scale, 0.24f + NextFloat() * 0.16f, TypeVelocitySpark, 1.2f);
        }

        if (agl < 60f)
        {
            float washT = Math.Clamp(1f - agl / 60f, 0.2f, 1f);
            Vector3 groundPos = podBasePos - new Vector3(0f, MathF.Max(0f, agl), 0f) + new Vector3(0f, 0.22f, 0f);
            Color dustCol = new(groundTint.R * 1.1f, groundTint.G * 1.1f, groundTint.B * 1.1f, 0.78f * washT);
            int moteCount = isContender ? 24 : 14;
            for (int d = 0; d < moteCount; d++)
            {
                float ang = NextFloat() * MathF.Tau;
                float spd = (7.5f + NextFloat() * 8.5f) * washT * scale;
                Vector3 vel = new(MathF.Cos(ang) * spd, 1.0f + NextFloat() * 1.6f, MathF.Sin(ang) * spd);
                EmitRaw(groundPos + new Vector3(MathF.Cos(ang) * 0.9f, 0f, MathF.Sin(ang) * 0.9f), vel, dustCol, 0.055f * scale, 0.55f + NextFloat() * 0.30f, TypeDustMote, 3.4f);
            }
        }
    }

    public void EmitPodTouchdownSparksAndDust(Vector3 pos, Vector3 normal, Color groundTint, bool isContender)
    {
        EnsureInitialized();
        float scale = isContender ? 1.3f : 0.95f;
        EmitSparkBurst(pos + normal * 0.45f, normal, isContender ? 160 : 90, new Color(5.2f, 2.8f, 0.70f, 0.98f), 19f * scale, 0.028f);
        EmitEmberBurst(pos + normal * 0.45f, isContender ? 85 : 48, new Color(4.0f, 1.6f, 0.35f, 0.95f), 7.5f * scale, 0.032f);
        EmitDustMotes(pos + normal * 0.25f, normal, isContender ? 75 : 45, groundTint with { A = 0.82f }, 10f * scale, 0.058f);
    }

    private void EmitRaw(Vector3 pos, Vector3 vel, Color hdrColor, float widthM, float lifetimeSec, int type, float drag)
    {
        float packedTypeAndDrag = type + Math.Clamp(drag, 0f, 19.9f) * 0.05f;
        _particles.EmitParticle(
            new Transform3D(Basis.Identity, pos),
            vel,
            hdrColor,
            new Color(widthM, 0f, lifetimeSec, packedTypeAndDrag),
            EmitFlagsAll);
        TotalEmittedCount++;
    }

    private static void BuildBasis(Vector3 axis, out Vector3 tangentA, out Vector3 tangentB)
    {
        Vector3 refVec = MathF.Abs(axis.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        tangentA = refVec.Cross(axis);
        if (tangentA.LengthSquared() < 1e-6f)
        {
            tangentA = Vector3.Right;
        }
        tangentA = tangentA.Normalized();
        tangentB = axis.Cross(tangentA).Normalized();
    }

    private Vector3 SampleConeDirection(Vector3 axis, Vector3 tangentA, Vector3 tangentB, float maxHalfAngleRad, float focusPow)
    {
        float u = MathF.Pow(NextFloat(), focusPow);
        float cosTheta = Mathf.Lerp(1f, MathF.Cos(maxHalfAngleRad), u);
        float sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
        float phi = NextFloat() * MathF.Tau;
        return (axis * cosTheta + (tangentA * MathF.Cos(phi) + tangentB * MathF.Sin(phi)) * sinTheta).Normalized();
    }

    private float NextFloat()
    {
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }

    private float NextSigned() => NextFloat() * 2f - 1f;
}
