using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Owns ONLY the strictly capped <see cref="OmniLight3D"/>[4] dynamic combat flash pool
/// plus idempotent <see cref="ISimEvent"/> deduplication and dispatch into
/// <see cref="VolumetricEmitterPool"/> (smoke/fire/shockwaves) and <see cref="GpuSparksSystem"/>
/// (<see cref="GpuParticles3D"/> sparks/embers/dust/muzzle bursts).
/// Zero CPU particle buffers or billboard MultiMeshes.
/// </summary>
public partial class ParticlePool : Node3D
{
    public const int MaxFlashLights = 4;

    private struct FlashLightSlot
    {
        public OmniLight3D Light;
        public bool Active;
        public int Priority;
        public float Age;
        public float Duration;
        public float StartEnergy;
        public float Range;
        public Color Color;
    }

    private readonly FlashLightSlot[] _flashLights = new FlashLightSlot[MaxFlashLights];

    // Bounded rolling dedupe buffers (zero polling cursor on MatchState)
    private readonly int[] _recentShotIds = new int[64];
    private int _recentShotCursor;
    private readonly long[] _recentHitIds = new long[64];
    private int _recentHitCursor;

    public delegate int SupplementaryFlashLightProvider(Span<VolumetricEmitterPool.GpuFlashLight> dst);

    private VolumetricEmitterPool? _volumetrics;
    private GpuSparksSystem? _gpuSparks;
    private SupplementaryFlashLightProvider? _supplementaryFlashProvider;
    private readonly List<VolumetricEmitterPool.CookOffEvent> _cookOffBuffer = new(4);
    private int _warmupFramesRemaining;
    private bool _initialized;

    public int FlashLightPoolSize => MaxFlashLights;

    public int ActiveFlashLightCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _flashLights.Length; i++)
            {
                if (_flashLights[i].Active) count++;
            }
            return count;
        }
    }

    public int PeakFlashLightCount { get; private set; }

    public void BindTargets(VolumetricEmitterPool volumetrics, GpuSparksSystem gpuSparks)
    {
        _volumetrics = volumetrics;
        _gpuSparks = gpuSparks;
    }

    public void BindSupplementaryFlashLightProvider(SupplementaryFlashLightProvider? provider)
    {
        _supplementaryFlashProvider = provider;
    }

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

        for (int i = 0; i < MaxFlashLights; i++)
        {
            var light = new OmniLight3D
            {
                Name = $"CombatFlashLight_{i}",
                ShadowEnabled = false,
                OmniAttenuation = 1.6f,
                OmniRange = 14f,
                LightEnergy = 0f,
                LightVolumetricFogEnergy = 0f,
                Visible = false
            };
            AddChild(light);
            _flashLights[i] = new FlashLightSlot { Light = light };
        }
    }

    /// <summary>
    /// Pre-warms the pooled <see cref="OmniLight3D"/> nodes on startup for 2 rendered frames
    /// with near-zero energy so Forward+ compiles lit shader variants before combat begins.
    /// </summary>
    public void PrewarmFlashLights(Vector3 nearPos, Vector3 forwardHoriz)
    {
        EnsureInitialized();
        _warmupFramesRemaining = 2;
        Vector3 fwd = forwardHoriz.LengthSquared() > 1e-4f ? forwardHoriz.Normalized() : Vector3.Forward;
        for (int i = 0; i < _flashLights.Length; i++)
        {
            ref FlashLightSlot slot = ref _flashLights[i];
            slot.Active = false;
            slot.Priority = 0;
            slot.Age = 0f;
            slot.Duration = 0f;
            slot.StartEnergy = 0f;
            slot.Range = 22f;
            slot.Light.Position = i == 0 ? nearPos + new Vector3(0f, 2f, 0f) : nearPos + fwd * 72f + new Vector3(0f, 3f, 0f);
            slot.Light.LightColor = Colors.White;
            slot.Light.OmniRange = 22f;
            slot.Light.OmniAttenuation = 1.6f;
            slot.Light.LightEnergy = 0.001f;
            slot.Light.Visible = true;
        }
    }

    public void ClearAll()
    {
        EnsureInitialized();
        Array.Clear(_recentShotIds, 0, _recentShotIds.Length);
        Array.Clear(_recentHitIds, 0, _recentHitIds.Length);
        _recentShotCursor = 0;
        _recentHitCursor = 0;
        _warmupFramesRemaining = 0;
        PeakFlashLightCount = 0;

        for (int i = 0; i < _flashLights.Length; i++)
        {
            _flashLights[i].Active = false;
            _flashLights[i].Age = 0f;
            _flashLights[i].Duration = 0f;
            _flashLights[i].Light.Visible = false;
            _flashLights[i].Light.LightEnergy = 0f;
        }
    }

    public void ConsumeEvents(
        IClientArenaSession session,
        IReadOnlyList<ISimEvent> events,
        Vector3 camPos,
        bool hasCam,
        Func<float, float, Color> sampleGroundTint,
        Func<ShotFiredEvent, Vector3?>? resolveMuzzleWorld = null)
    {
        EnsureInitialized();
        var state = session.ViewState;

        for (int i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case MatchResetEvent:
                    ClearAll();
                    break;

                case ShotFiredEvent shot:
                    HandleShotFired(shot, camPos, hasCam, sampleGroundTint, resolveMuzzleWorld);
                    break;

                case HitImpactEvent hit:
                    HandleHitImpact(hit, camPos, hasCam, sampleGroundTint);
                    break;

                case ContenderEliminatedEvent elim:
                    if ((elim.VictimId == session.LocalContenderId || session.IsContenderVisible(elim.VictimId)) &&
                        elim.VictimId >= 0 && elim.VictimId < state.Contenders.Count)
                    {
                        var v = state.Contenders[elim.VictimId];
                        EmitChassisExplosion(new Vector3(v.X, v.Y + 0.6f, v.Z), v.Grid.Spec.MassKg, camPos, hasCam, sampleGroundTint);
                    }
                    break;

                case SpectatorDestroyedEvent sdet:
                {
                    if (!session.IsSpectatorVisible(sdet.SpectatorId))
                    {
                        break;
                    }
                    var specs = state.Spectators.Spectators;
                    for (int s = 0; s < specs.Count; s++)
                    {
                        if (specs[s].Id == sdet.SpectatorId)
                        {
                            var sp = specs[s];
                            EmitChassisExplosion(new Vector3(sp.X, sp.Y + 0.5f, sp.Z), sp.Grid.Spec.MassKg, camPos, hasCam, sampleGroundTint);
                            break;
                        }
                    }
                    break;
                }

                case DropPodEvent dpe:
                    if ((DropPodEventKind)dpe.Kind == DropPodEventKind.PodTouchdownBlowPetals)
                    {
                        bool isLocal = dpe.ContenderId == session.LocalContenderId;
                        bool isContender = dpe.PodKind == (byte)OrbitalPodKind.Contender;
                        Vector3 pos = new(dpe.X, dpe.Y, dpe.Z);
                        Vector3 nrm = new(dpe.NormalX, dpe.NormalY, dpe.NormalZ);
                        if (nrm.LengthSquared() < 1e-4f) nrm = Vector3.Up;
                        nrm = nrm.Normalized();
                        EmitPodTouchdownBurst(pos, nrm, sampleGroundTint(pos.X, pos.Z), isContender, isLocal, camPos, hasCam);
                    }
                    else if ((DropPodEventKind)dpe.Kind == DropPodEventKind.PodRetroBurnStart)
                    {
                        bool isLocal = dpe.ContenderId == session.LocalContenderId;
                        Vector3 pos = new(dpe.X, dpe.Y, dpe.Z);
                        if (isLocal || !hasCam || pos.DistanceSquaredTo(camPos) <= 220f * 220f)
                        {
                            SpawnFlashLight(pos - new Vector3(0f, 0.8f, 0f), new Color(1.0f, 0.62f, 0.22f), 4.5f, 15f, 0.14f, priority: isLocal ? 9 : 4);
                        }
                    }
                    break;
            }
        }
    }

    public void EmitFootstepDust(in FootstepPulse pulse, Color groundTint, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        Vector3 footPos = new(pulse.WorldPos.X, pulse.WorldPos.Y + 0.14f, pulse.WorldPos.Z);
        if (hasCam && footPos.DistanceSquaredTo(camPos) > 115f * 115f)
        {
            return;
        }

        float massScale = Math.Clamp(pulse.MassKg / 2600f, 0.72f, 1.55f);
        float loadScale = Math.Clamp(pulse.LoadG, 0.5f, 1.8f);
        int count = pulse.MassKg >= 3600f ? 42 : 26;
        _gpuSparks?.EmitDustMotes(footPos, Vector3.Up, count, groundTint with { A = 0.76f }, 3.4f * massScale * MathF.Sqrt(loadScale), 0.048f * massScale);
        _volumetrics?.EmitFootstepOrTirePuff(footPos, groundTint, massScale);
    }

    public void EmitTireDust(Vector3 worldPos, Vector3 vehicleVel, Color groundTint, float intensity, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && worldPos.DistanceSquaredTo(camPos) > 95f * 95f)
        {
            return;
        }

        float scale = Math.Clamp(intensity, 0.5f, 1.5f);
        _gpuSparks?.EmitDustMotes(worldPos, Vector3.Up, 18, groundTint with { A = 0.70f }, 2.6f * scale, 0.045f * scale);
        _volumetrics?.EmitFootstepOrTirePuff(worldPos, groundTint, scale * 0.9f);
    }

    public void EmitWaterSplash(Vector3 worldPos, Vector3 vehicleVel, float intensity, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && worldPos.DistanceSquaredTo(camPos) > 105f * 105f)
        {
            return;
        }

        float scale = Math.Clamp(intensity, 0.5f, 1.6f);
        Color foamTint = new(0.76f, 0.89f, 0.97f, 1f);
        Vector3 wakeNormal = Vector3.Up;
        float speedSq = vehicleVel.LengthSquared();
        if (speedSq > 1f)
        {
            Vector3 horizDir = new Vector3(vehicleVel.X, 0f, vehicleVel.Z).Normalized();
            wakeNormal = (Vector3.Up * 0.85f - horizDir * 0.35f).Normalized();
        }
        int moteCount = Math.Clamp((int)MathF.Round(22f * scale), 14, 36);
        _gpuSparks?.EmitDustMotes(worldPos, wakeNormal, moteCount, foamTint with { A = 0.82f }, 3.8f * scale, 0.042f * scale);
        _volumetrics?.EmitFootstepOrTirePuff(worldPos, foamTint, scale * 0.85f);
    }

    public void EmitThermalVent(Vector3 worldPos, float thermalRatio, Vector3 camPos, bool hasCam, Vector3 rearDriftDir = default)
    {
        EnsureInitialized();
        if (hasCam && worldPos.DistanceSquaredTo(camPos) > 105f * 105f)
        {
            return;
        }

        _volumetrics?.EmitThermalVentPlume(worldPos, thermalRatio, rearDriftDir);
        if (thermalRatio >= 0.96f)
        {
            Vector3 upAndRear = rearDriftDir.LengthSquared() > 1e-4f
                ? (Vector3.Up + rearDriftDir.Normalized() * 0.65f).Normalized()
                : Vector3.Up;
            _gpuSparks?.EmitSparkBurst(worldPos, upAndRear, 4, new Color(3.6f, 1.8f, 0.45f, 0.85f), 4.2f, 0.018f);
        }
    }

    public void EmitDamageSmokeAndFire(Vector3 worldPos, float coreHpRatio, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && worldPos.DistanceSquaredTo(camPos) > 125f * 125f)
        {
            return;
        }

        _volumetrics?.EmitDamageSmokePlume(worldPos, coreHpRatio);
        if (coreHpRatio < 0.24f)
        {
            _gpuSparks?.EmitEmberBurst(worldPos, 16, new Color(4.2f, 1.8f, 0.35f, 0.94f), 2.4f, 0.030f);
        }
    }

    public void EmitOrdnanceBurst(Vector3 pos, Color accentCol, int sparkCount, float radiusScale, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && pos.DistanceSquaredTo(camPos) > 220f * 220f)
        {
            return;
        }

        Color moltenHdr = new(4.8f, 2.6f, 0.65f, 0.98f);
        Color subtleTint = new(
            Mathf.Lerp(moltenHdr.R, accentCol.R * 3.8f, 0.25f),
            Mathf.Lerp(moltenHdr.G, accentCol.G * 3.8f, 0.25f),
            Mathf.Lerp(moltenHdr.B, accentCol.B * 3.8f, 0.25f),
            0.98f);
        _gpuSparks?.EmitSparkBurst(pos, Vector3.Up, Math.Clamp(sparkCount * 16, 48, 160), subtleTint, 15f * radiusScale, 0.028f);
        _gpuSparks?.EmitEmberBurst(pos, Math.Clamp(sparkCount * 7, 22, 80), moltenHdr * 0.85f, 5.0f * radiusScale, 0.032f);
    }

    public void EmitThermalPoolEmber(Vector3 pos, float radius, Color accentCol, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && pos.DistanceSquaredTo(camPos) > 150f * 150f)
        {
            return;
        }

        _gpuSparks?.EmitThermalPoolEmber(pos, radius, accentCol);
    }

    public void EmitTreeImpactBurst(Vector3 canopyPos, float treeHeightM, bool isChar, Vector3 camPos, bool hasCam, bool isCrackOnly = false)
    {
        EnsureInitialized();
        if (hasCam && canopyPos.DistanceSquaredTo(camPos) > 260f * 260f)
        {
            return;
        }

        if (isChar)
        {
            _gpuSparks?.EmitEmberBurst(canopyPos, 24, new Color(4.0f, 1.4f, 0.25f, 0.92f), 3.6f, 0.036f);
            _volumetrics?.EmitDamageSmokePlume(canopyPos, 0.35f);
        }
        else if (isCrackOnly)
        {
            _gpuSparks?.EmitDustMotes(canopyPos, Vector3.Up, 18, new Color(0.28f, 0.44f, 0.16f, 0.85f), 4.2f, 0.060f);
            _gpuSparks?.EmitDustMotes(
                canopyPos - Vector3.Up * (treeHeightM * 0.30f),
                Vector3.Up,
                8,
                new Color(0.54f, 0.40f, 0.24f, 0.80f),
                3.4f,
                0.045f);
        }
        else
        {
            _gpuSparks?.EmitDustMotes(canopyPos, Vector3.Up, 44, new Color(0.28f, 0.44f, 0.16f, 0.88f), 6.5f, 0.075f);
            _gpuSparks?.EmitDustMotes(
                canopyPos - Vector3.Up * (treeHeightM * 0.25f),
                Vector3.Up,
                20,
                new Color(0.54f, 0.40f, 0.24f, 0.85f),
                5.0f,
                0.055f);
            _volumetrics?.EmitFootstepOrTirePuff(canopyPos, new Color(0.32f, 0.38f, 0.22f, 1f), 1.35f);
        }
    }

    public void EmitBuildingFractureBurst(
        Vector3 impactPos,
        CgaMaterialClass matClass,
        int collapsedZoneCount,
        float radiusM,
        Vector3 camPos,
        bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && impactPos.DistanceSquaredTo(camPos) > 420f * 420f)
        {
            return;
        }

        bool isCollapse = collapsedZoneCount > 0;
        Color gritCol = matClass switch
        {
            CgaMaterialClass.FortressStone => new Color(0.42f, 0.39f, 0.34f, 0.92f),
            CgaMaterialClass.Concrete => new Color(0.58f, 0.56f, 0.53f, 0.92f),
            CgaMaterialClass.Masonry => new Color(0.68f, 0.56f, 0.44f, 0.92f),
            CgaMaterialClass.Steel => new Color(0.38f, 0.40f, 0.44f, 0.92f),
            _ => new Color(0.62f, 0.52f, 0.40f, 0.90f)
        };

        int gritCount = isCollapse ? Math.Clamp(32 + collapsedZoneCount * 8, 40, 120) : 24;
        _gpuSparks?.EmitDustMotes(impactPos, Vector3.Up, gritCount, gritCol, isCollapse ? 8.5f : 5.2f, isCollapse ? 0.095f : 0.06f);
        if (isCollapse)
        {
            _gpuSparks?.EmitAshFlakes(impactPos + Vector3.Up * 1.4f, 52, spreadRadius: Math.Clamp(radiusM * 0.65f, 1.5f, 4.2f), speed: 2.8f, widthM: 0.08f, lifeMin: 2.0f, lifeMax: 4.0f);
        }
        if (isCollapse || matClass == CgaMaterialClass.Steel)
        {
            _gpuSparks?.EmitSparkBurst(
                impactPos,
                Vector3.Up,
                isCollapse ? 36 : 18,
                new Color(4.2f, 2.3f, 0.65f, 0.95f),
                isCollapse ? 11.5f : 7.5f,
                0.026f);
        }

        _volumetrics?.EmitBuildingCollapseDust(impactPos, radiusM, matClass, isFullCollapse: collapsedZoneCount >= 3);
    }

    public void EmitFloodlightDamageBurst(Vector3 pos, bool isCollapse, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && pos.DistanceSquaredTo(camPos) > 450f * 450f)
        {
            return;
        }

        // High-voltage blue-white electrical arc sparks + transformer smoke
        _gpuSparks?.EmitSparkBurst(
            pos,
            Vector3.Up,
            isCollapse ? 56 : 32,
            new Color(1.85f, 3.25f, 5.40f, 0.96f),
            isCollapse ? 12.5f : 8.8f,
            0.030f);
        _gpuSparks?.EmitDustMotes(
            pos,
            Vector3.Up,
            isCollapse ? 36 : 18,
            new Color(0.18f, 0.20f, 0.23f, 0.90f),
            isCollapse ? 7.2f : 4.2f,
            isCollapse ? 0.085f : 0.055f);

        SpawnFlashLight(
            pos,
            new Color(0.72f, 0.88f, 1.0f),
            isCollapse ? 6.5f : 4.4f,
            isCollapse ? 26f : 18f,
            isCollapse ? 0.16f : 0.11f,
            priority: 7);

        if (isCollapse)
        {
            _volumetrics?.EmitBuildingCollapseDust(pos, 5.5f, CgaMaterialClass.Steel, isFullCollapse: false);
        }
        else
        {
            _volumetrics?.EmitFootstepOrTirePuff(pos, new Color(0.22f, 0.24f, 0.28f, 1f), 1.6f);
        }
    }

    public void EmitCuratedPropBurst(
        Vector3 pos,
        CuratedPropMaterial material,
        bool wasExplosive,
        bool isCrackOnly,
        Vector3 camPos,
        bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && pos.DistanceSquaredTo(camPos) > 260f * 260f)
        {
            return;
        }

        if (isCrackOnly)
        {
            if (material is CuratedPropMaterial.Vehicle or CuratedPropMaterial.Industrial or CuratedPropMaterial.LightStreet)
            {
                _gpuSparks?.EmitSparkBurst(pos, Vector3.Up, 12, new Color(4.2f, 2.5f, 0.70f, 0.94f), 7.5f, 0.022f);
            }
            Color chipTint = material switch
            {
                CuratedPropMaterial.TimberMarket => new Color(0.58f, 0.44f, 0.28f, 0.85f),
                CuratedPropMaterial.HeavyStone => new Color(0.68f, 0.65f, 0.60f, 0.86f),
                _ => new Color(0.32f, 0.34f, 0.36f, 0.82f)
            };
            _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 10, chipTint, 3.8f, 0.048f);
            return;
        }

        switch (material)
        {
            case CuratedPropMaterial.LightStreet:
                _gpuSparks?.EmitSparkBurst(pos, Vector3.Up, 18, new Color(4.4f, 2.6f, 0.75f, 0.95f), 8.5f, 0.024f);
                _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 14, new Color(0.45f, 0.44f, 0.42f, 0.84f), 4.6f, 0.055f);
                _volumetrics?.EmitFootstepOrTirePuff(pos, new Color(0.46f, 0.44f, 0.41f, 1f), 0.95f);
                break;

            case CuratedPropMaterial.TimberMarket:
                _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 28, new Color(0.62f, 0.47f, 0.30f, 0.88f), 6.2f, 0.068f);
                _volumetrics?.EmitFootstepOrTirePuff(pos, new Color(0.58f, 0.46f, 0.32f, 1f), 1.35f);
                break;

            case CuratedPropMaterial.Vehicle:
                _gpuSparks?.EmitSparkBurst(
                    pos,
                    Vector3.Up,
                    wasExplosive ? 72 : 34,
                    new Color(5.0f, 2.7f, 0.65f, 0.98f),
                    wasExplosive ? 15.5f : 10.5f,
                    0.028f);
                _gpuSparks?.EmitEmberBurst(
                    pos,
                    wasExplosive ? 36 : 14,
                    new Color(4.4f, 1.8f, 0.38f, 0.95f),
                    wasExplosive ? 7.2f : 4.2f,
                    0.032f);
                _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 24, new Color(0.18f, 0.19f, 0.21f, 0.90f), 6.8f, 0.078f);
                _volumetrics?.EmitDamageSmokePlume(pos, coreHpRatio: wasExplosive ? 0.12f : 0.28f);
                if (wasExplosive)
                {
                    SpawnFlashLight(pos + Vector3.Up * 0.7f, new Color(1.0f, 0.60f, 0.20f), 5.6f, 22f, 0.18f, priority: 7);
                }
                break;

            case CuratedPropMaterial.HeavyStone:
                _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 38, new Color(0.72f, 0.69f, 0.63f, 0.92f), 7.2f, 0.088f);
                _volumetrics?.EmitBuildingCollapseDust(pos, 3.6f, CgaMaterialClass.FortressStone, isFullCollapse: false);
                break;

            case CuratedPropMaterial.Industrial:
                _gpuSparks?.EmitSparkBurst(
                    pos,
                    Vector3.Up,
                    wasExplosive ? 84 : 38,
                    new Color(4.8f, 2.5f, 0.65f, 0.98f),
                    wasExplosive ? 16.5f : 11.0f,
                    0.028f);
                if (wasExplosive)
                {
                    _gpuSparks?.EmitEmberBurst(pos, 42, new Color(4.6f, 1.9f, 0.38f, 0.96f), 7.8f, 0.034f);
                    _volumetrics?.EmitDamageSmokePlume(pos, coreHpRatio: 0.10f);
                    SpawnFlashLight(pos + Vector3.Up * 0.9f, new Color(1.0f, 0.58f, 0.18f), 6.2f, 24f, 0.20f, priority: 8);
                }
                else
                {
                    _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 26, new Color(0.30f, 0.32f, 0.34f, 0.88f), 6.5f, 0.075f);
                    _volumetrics?.EmitFootstepOrTirePuff(pos, new Color(0.32f, 0.34f, 0.36f, 1f), 1.45f);
                }
                break;
        }
    }

    public void EmitStreetLanternSparkBurst(
        Vector3 basePos,
        Vector3 headPos,
        bool hasHeadPos,
        bool isCrackOnly,
        Vector3 camPos,
        bool hasCam)
    {
        EnsureInitialized();
        if (hasCam && basePos.DistanceSquaredTo(camPos) > 260f * 260f)
        {
            return;
        }

        _gpuSparks?.EmitSparkBurst(
            basePos,
            Vector3.Up,
            isCrackOnly ? 10 : 20,
            new Color(5.0f, 3.9f, 1.3f, 0.96f),
            isCrackOnly ? 7.0f : 10.5f,
            0.024f);

        if (hasHeadPos)
        {
            _gpuSparks?.EmitSparkBurst(
                headPos,
                Vector3.Up,
                isCrackOnly ? 12 : 26,
                new Color(5.6f, 5.2f, 2.2f, 0.98f),
                isCrackOnly ? 6.5f : 11.5f,
                0.026f);
            SpawnFlashLight(
                headPos,
                new Color(1.0f, 0.92f, 0.58f),
                isCrackOnly ? 2.4f : 4.2f,
                14f,
                0.12f,
                priority: 6);
        }

        if (!isCrackOnly)
        {
            _volumetrics?.EmitFootstepOrTirePuff(basePos, new Color(0.45f, 0.44f, 0.41f, 1f), 0.75f);
        }
    }

    public void EmitPodReentryRibbon(int podId, Vector3 podPos, Vector3 podVel, Vector3 podUp, float heatGlow, bool isContender, Vector3 camPos, bool hasCam, bool emitSparks)
    {
        EnsureInitialized();
        if (hasCam && podPos.DistanceSquaredTo(camPos) > 650f * 650f)
        {
            return;
        }

        Vector3 upTrail = podUp.LengthSquared() > 1e-4f ? podUp.Normalized() : Vector3.Up;
        _volumetrics?.UpdatePodReentryRibbon(podId, podPos, podVel, upTrail, heatGlow, isContender);
        if (emitSparks)
        {
            float podScale = isContender ? 1.0f : 0.72f;
            Vector3 shoulderPos = podPos + upTrail * (0.45f * podScale);
            _gpuSparks?.EmitPodAblationEmbers(shoulderPos, upTrail, podScale, isContender ? 20 : 12, new Color(4.4f, 2.2f, 0.55f, 0.95f));
        }
    }

    public void RetirePodReentryRibbon(int podId) =>
        _volumetrics?.RetirePodReentryRibbon(podId);

    public void EmitPodRetroBurn(
        Vector3 podBasePos,
        float agl,
        Color groundTint,
        Vector3 podUp,
        bool isContender,
        bool isLocal,
        Vector3 camPos,
        bool hasCam)
    {
        EnsureInitialized();
        float distSq = hasCam ? podBasePos.DistanceSquaredTo(camPos) : 0f;
        if (hasCam && distSq > 480f * 480f)
        {
            return;
        }

        Vector3 upDir = podUp.LengthSquared() > 1e-4f ? podUp.Normalized() : Vector3.Up;
        _volumetrics?.EmitPodRetroPlume(podBasePos, agl, groundTint, upDir, isContender);
        _gpuSparks?.EmitPodRetroSparksAndDust(podBasePos, agl, groundTint, upDir, isContender);

        if (isLocal || !hasCam || distSq <= 95f * 95f)
        {
            SpawnFlashLight(podBasePos - upDir * 0.6f, new Color(1.0f, 0.60f, 0.18f), 3.8f, 14f, 0.09f, priority: isLocal ? 8 : 3);
        }
    }

    public void EmitPodTouchdownBurst(
        Vector3 pos,
        Vector3 normal,
        Color groundTint,
        bool isContender,
        bool isLocal,
        Vector3 camPos,
        bool hasCam)
    {
        EnsureInitialized();
        float distSq = hasCam ? pos.DistanceSquaredTo(camPos) : 0f;
        if (!isLocal && hasCam && distSq > 360f * 360f)
        {
            return;
        }

        _volumetrics?.EmitPodTouchdownPlume(pos, normal, groundTint, isContender);
        _gpuSparks?.EmitPodTouchdownSparksAndDust(pos, normal, groundTint, isContender);

        if (isLocal || !hasCam || distSq <= 140f * 140f)
        {
            SpawnFlashLight(pos + normal * 1.2f, new Color(1.0f, 0.58f, 0.16f), 5.8f, 18f, 0.18f, priority: isLocal ? 10 : 6);
        }
    }

    public void TriggerFlashLightForTest(Vector3 pos, Color color, float energy, float range, float duration, int priority)
    {
        EnsureInitialized();
        SpawnFlashLight(pos, color, energy, range, duration, priority);
    }

    public void AdvanceAndCommit(float dt)
    {
        EnsureInitialized();
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;

        int activeLights = 0;
        Span<VolumetricEmitterPool.GpuFlashLight> gpuLights = stackalloc VolumetricEmitterPool.GpuFlashLight[MaxFlashLights];
        int gpuLightCount = 0;

        // Dispatch sparks, embers, ash flakes, and flash light for any delayed mech cook-off pops.
        if (_volumetrics is not null)
        {
            _cookOffBuffer.Clear();
            if (_volumetrics.DrainTriggeredCookOffs(_cookOffBuffer) > 0)
            {
                for (int c = 0; c < _cookOffBuffer.Count; c++)
                {
                    var co = _cookOffBuffer[c];
                    _gpuSparks?.EmitSparkBurst(co.Position, Vector3.Up, 95, new Color(5.2f, 2.5f, 0.55f, 0.98f), 16f, 0.026f);
                    _gpuSparks?.EmitEmberBurst(co.Position, 54, new Color(4.4f, 1.7f, 0.30f, 0.95f), 6.0f, 0.032f);
                    _gpuSparks?.EmitAshFlakes(co.Position + Vector3.Up * 0.8f, 36, spreadRadius: 1.6f * co.Scale, speed: 2.9f, widthM: 0.072f, lifeMin: 1.8f, lifeMax: 3.6f);
                    SpawnFlashLight(co.Position + new Vector3(0f, 0.6f, 0f), new Color(1.0f, 0.54f, 0.14f), 5.0f, 15f, 0.16f, priority: 9);
                }
            }
        }

        for (int i = 0; i < _flashLights.Length; i++)
        {
            ref FlashLightSlot slot = ref _flashLights[i];
            if (!slot.Active)
            {
                continue;
            }

            if (stepDt > 0f)
            {
                slot.Age += stepDt;
                if (slot.Age >= slot.Duration)
                {
                    slot.Active = false;
                    slot.Light.Visible = false;
                    slot.Light.LightEnergy = 0f;
                    continue;
                }
            }

            float t = Math.Clamp(slot.Age / MathF.Max(0.01f, slot.Duration), 0f, 1f);
            // Fast 1-frame rise + sharp exponential decay so flashes punch cleanly in slow-mo.
            float rise = Math.Clamp(t / 0.045f, 0.35f, 1.0f);
            float decay = rise * MathF.Pow(1f - t, 1.85f);
            float energy = slot.StartEnergy * decay;
            slot.Light.LightColor = slot.Color;
            slot.Light.OmniRange = slot.Range;
            slot.Light.LightEnergy = energy;
            slot.Light.Visible = energy > 0.01f;
            if (slot.Light.Visible)
            {
                activeLights++;
                if (gpuLightCount < MaxFlashLights)
                {
                    Color lin = slot.Color.SrgbToLinear();
                    Vector3 lPos = slot.Light.Position;
                    gpuLights[gpuLightCount++] = new VolumetricEmitterPool.GpuFlashLight
                    {
                        PosX = lPos.X,
                        PosY = lPos.Y,
                        PosZ = lPos.Z,
                        Range = slot.Range,
                        R = lin.R,
                        G = lin.G,
                        B = lin.B,
                        Energy = energy
                    };
                }
            }
        }
        if (gpuLightCount < MaxFlashLights && _supplementaryFlashProvider is not null)
        {
            int added = _supplementaryFlashProvider(gpuLights.Slice(gpuLightCount, MaxFlashLights - gpuLightCount));
            if (added > 0)
            {
                gpuLightCount = Math.Min(MaxFlashLights, gpuLightCount + added);
            }
        }
        _volumetrics?.SetFlashLights(gpuLights.Slice(0, gpuLightCount));
        if (_warmupFramesRemaining > 0)
        {
            _warmupFramesRemaining--;
            if (_warmupFramesRemaining == 0)
            {
                for (int i = 0; i < _flashLights.Length; i++)
                {
                    if (!_flashLights[i].Active)
                    {
                        _flashLights[i].Light.Visible = false;
                        _flashLights[i].Light.LightEnergy = 0f;
                    }
                }
            }
        }
        if (activeLights > PeakFlashLightCount)
        {
            PeakFlashLightCount = activeLights;
        }
    }

    private void HandleShotFired(
        ShotFiredEvent shot,
        Vector3 camPos,
        bool hasCam,
        Func<float, float, Color> sampleGroundTint,
        Func<ShotFiredEvent, Vector3?>? resolveMuzzleWorld = null)
    {
        if (shot.TracerId != 0)
        {
            for (int k = 0; k < _recentShotIds.Length; k++)
            {
                if (_recentShotIds[k] == shot.TracerId)
                {
                    return;
                }
            }
            _recentShotIds[_recentShotCursor] = shot.TracerId;
            _recentShotCursor = (_recentShotCursor + 1) % _recentShotIds.Length;
        }

        Vector3 start = resolveMuzzleWorld?.Invoke(shot) ?? new Vector3(shot.StartX, shot.StartY, shot.StartZ);
        Vector3 end = new(shot.EndX, shot.EndY, shot.EndZ);
        if (hasCam && start.DistanceSquaredTo(camPos) > 140f * 140f)
        {
            return;
        }

        var wClass = (WeaponVisualClass)shot.WeaponClass;
        bool isRecoilless = string.Equals(shot.WeaponId, "recoilless", StringComparison.Ordinal);
        bool isLance = string.Equals(shot.WeaponId, "gilded_lance", StringComparison.Ordinal);
        bool isVuvuzela = string.Equals(shot.WeaponId, "vuvuzela", StringComparison.Ordinal);
        Vector3 aimDir = (end - start).LengthSquared() > 1e-4f ? (end - start).Normalized() : Vector3.Forward;

        if (isVuvuzela)
        {
            // Stream of cacophonous discord: dissonant chromatic amber/magenta/cyan wave particles
            _gpuSparks?.EmitSparkBurst(start, aimDir, 18, new Color(4.6f, 0.75f, 3.8f, 0.96f), 22f, 0.042f);
            _gpuSparks?.EmitSparkBurst(start + aimDir * 0.6f, aimDir, 14, new Color(0.55f, 3.9f, 4.4f, 0.96f), 19f, 0.038f);
            _gpuSparks?.EmitEmberBurst(start + aimDir * 1.2f, 10, new Color(4.8f, 3.2f, 0.45f, 0.94f), 9.5f, 0.048f);
            if (!hasCam || start.DistanceSquaredTo(camPos) <= 55f * 55f)
            {
                SpawnFlashLight(start, new Color(1.0f, 0.45f, 0.85f), 2.8f, 11f, 0.11f, priority: 4);
            }
            return;
        }

        switch (wClass)
        {
            case WeaponVisualClass.KineticLight:
                _gpuSparks?.EmitSparkBurst(start, aimDir, 18, new Color(4.5f, 2.8f, 0.8f, 0.96f), 11f, 0.024f);
                break;

            case WeaponVisualClass.Autocannon:
                _gpuSparks?.EmitSparkBurst(start, aimDir, 32, new Color(4.8f, 2.6f, 0.65f, 0.96f), 13f, 0.026f);
                _volumetrics?.EmitMuzzleBreechPuff(start, end, sampleGroundTint(start.X, start.Z), wClass, isRecoilless: false);
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 45f * 45f)
                {
                    SpawnFlashLight(start, new Color(1.0f, 0.68f, 0.24f), 2.8f, 10.5f, 0.10f, priority: 3);
                }
                break;

            case WeaponVisualClass.Explosive:
                _gpuSparks?.EmitSparkBurst(start, aimDir, isRecoilless ? 64 : 32, new Color(5.0f, 2.5f, 0.60f, 0.98f), 15f, 0.028f);
                _volumetrics?.EmitMuzzleBreechPuff(start, end, sampleGroundTint(start.X, start.Z), wClass, isRecoilless);
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 65f * 65f)
                {
                    SpawnFlashLight(start, new Color(1.0f, 0.58f, 0.18f), isRecoilless ? 3.2f : 2.6f, isRecoilless ? 12f : 10f, 0.13f, priority: 5);
                    if (isRecoilless)
                    {
                        Vector3 breechLightPos = start - aimDir * 2.5f;
                        SpawnFlashLight(breechLightPos, new Color(1.0f, 0.52f, 0.16f), 4.6f, 15f, 0.16f, priority: 6);
                    }
                }
                break;

            case WeaponVisualClass.ThermalBeam:
            {
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 45f * 45f)
                {
                    Color lCol = isLance ? new Color(1.0f, 0.78f, 0.28f) : new Color(0.32f, 0.90f, 1.0f);
                    SpawnFlashLight(start, lCol, isLance ? 3.5f : 2.6f, 11f, 0.12f, priority: 4);
                }
                break;
            }

            case WeaponVisualClass.GaussRail:
            {
                Color gaussHdr = new(3.6f, 2.8f, 1.8f, 0.98f);
                _gpuSparks?.EmitSparkBurst(start, aimDir, 56, gaussHdr, 19f, 0.026f);
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 65f * 65f)
                {
                    SpawnFlashLight(start, new Color(0.22f, 0.78f, 1.0f), 4.2f, 14f, 0.11f, priority: 5);
                }
                break;
            }

            case WeaponVisualClass.PlasmaPpc:
            {
                Color plasmaHdr = new(3.4f, 2.8f, 1.6f, 0.96f);
                _gpuSparks?.EmitSparkBurst(start, aimDir, 38, plasmaHdr, 12f, 0.028f);
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 55f * 55f)
                {
                    SpawnFlashLight(start, new Color(0.16f, 0.88f, 0.95f), 3.4f, 12f, 0.12f, priority: 4);
                }
                break;
            }

            case WeaponVisualClass.RocketSalvo:
                _gpuSparks?.EmitSparkBurst(start, aimDir, 42, new Color(4.8f, 2.4f, 0.60f, 0.96f), 13f, 0.028f);
                _volumetrics?.EmitMuzzleBreechPuff(start, end, sampleGroundTint(start.X, start.Z), wClass, isRecoilless: false);
                break;

            case WeaponVisualClass.SwarmSmart:
                _gpuSparks?.EmitSparkBurst(start, aimDir, 18, new Color(3.2f, 3.6f, 1.1f, 0.94f), 9.5f, 0.024f);
                _volumetrics?.EmitSwarmLaunchPuff(start, aimDir, sampleGroundTint(start.X, start.Z));
                if (!hasCam || start.DistanceSquaredTo(camPos) <= 55f * 55f)
                {
                    SpawnFlashLight(start, new Color(0.68f, 1.0f, 0.36f), 2.4f, 10f, 0.10f, priority: 3);
                }
                break;
        }
    }

    private void HandleHitImpact(
        HitImpactEvent hit,
        Vector3 camPos,
        bool hasCam,
        Func<float, float, Color> sampleGroundTint)
    {
        if (hit.EventId != 0)
        {
            for (int k = 0; k < _recentHitIds.Length; k++)
            {
                if (_recentHitIds[k] == hit.EventId)
                {
                    return;
                }
            }
            _recentHitIds[_recentHitCursor] = hit.EventId;
            _recentHitCursor = (_recentHitCursor + 1) % _recentHitIds.Length;
        }

        Vector3 pos = new(hit.HitX, hit.HitY, hit.HitZ);
        if (hasCam && pos.DistanceSquaredTo(camPos) > 180f * 180f)
        {
            return;
        }

        Vector3 normal = new(hit.NormalX, hit.NormalY, hit.NormalZ);
        if (normal.LengthSquared() < 1e-4f) normal = Vector3.Up;
        normal = normal.Normalized();

        Vector3 rawIn = new(hit.HitX - hit.SourceX, hit.HitY - hit.SourceY, hit.HitZ - hit.SourceZ);
        Vector3? inDir = rawIn.LengthSquared() > 1e-4f ? rawIn.Normalized() : null;

        var wClass = (WeaponVisualClass)hit.WeaponClass;
        bool isTerrain = hit.TargetKind == (byte)HitTargetKind.Terrain;
        Color groundTint = isTerrain ? sampleGroundTint(pos.X, pos.Z) : new Color(0.46f, 0.42f, 0.38f, 1f);

        if (hit.IsAirburst || (wClass == WeaponVisualClass.KineticLight && string.Equals(hit.WeaponId, "pd_flak", StringComparison.Ordinal)))
        {
            _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless: false, isAirburst: true);
            _gpuSparks?.EmitSparkBurst(pos, normal, 76, new Color(5.0f, 2.7f, 0.70f, 0.98f), 14f, 0.026f);
            _gpuSparks?.EmitEmberBurst(pos, 28, new Color(4.0f, 1.8f, 0.35f, 0.95f), 4.5f, 0.030f);
            if (!hasCam || pos.DistanceSquaredTo(camPos) <= 85f * 85f)
            {
                SpawnFlashLight(pos, new Color(1.0f, 0.72f, 0.28f), 3.4f, 12f, 0.11f, priority: 6);
            }
            return;
        }

        switch (wClass)
        {
            case WeaponVisualClass.KineticLight:
                if (isTerrain)
                {
                    _gpuSparks?.EmitDustMotes(pos, normal, 36, groundTint with { A = 0.76f }, 4.5f, 0.045f);
                }
                else
                {
                    _gpuSparks?.EmitImpact(pos, normal, 62, new Color(4.8f, 3.0f, 0.95f, 0.96f), 11f, 0.024f, inDir);
                }
                break;

            case WeaponVisualClass.Autocannon:
                _gpuSparks?.EmitImpact(pos, normal, 76, new Color(4.8f, 2.6f, 0.70f, 0.98f), 13.5f, 0.026f, inDir);
                _gpuSparks?.EmitDustMotes(pos, normal, 42, groundTint with { A = 0.78f }, 5.5f, 0.048f);
                _volumetrics?.EmitFootstepOrTirePuff(pos, groundTint, 1.0f);
                break;

            case WeaponVisualClass.Explosive:
            {
                bool isRecoilless = string.Equals(hit.WeaponId, "recoilless", StringComparison.Ordinal);
                _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless, isAirburst: false);
                _gpuSparks?.EmitImpact(pos, normal, isRecoilless ? 140 : 88, new Color(5.2f, 2.6f, 0.65f, 0.98f), 17f, 0.028f, inDir);
                _gpuSparks?.EmitEmberBurst(pos, isRecoilless ? 54 : 32, new Color(4.2f, 1.7f, 0.35f, 0.95f), 5.5f, 0.032f);
                _gpuSparks?.EmitAshFlakes(pos + normal * 0.4f, isRecoilless ? 32 : 18, spreadRadius: 1.4f, speed: 2.8f, widthM: 0.068f, lifeMin: 1.6f, lifeMax: 3.2f);
                _gpuSparks?.EmitDustMotes(pos, normal, isRecoilless ? 68 : 44, groundTint with { A = 0.80f }, 7.5f, 0.052f);
                if (!hasCam || pos.DistanceSquaredTo(camPos) <= 75f * 75f)
                {
                    SpawnFlashLight(pos + normal * 0.45f, new Color(1.0f, 0.55f, 0.16f), isRecoilless ? 4.8f : 3.2f, isRecoilless ? 14.5f : 11f, 0.14f, priority: 7);
                }
                break;
            }

            case WeaponVisualClass.ThermalBeam:
                _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless: false, isAirburst: false);
                _gpuSparks?.EmitImpact(pos, normal, 68, new Color(4.6f, 2.8f, 1.4f, 0.98f), 13f, 0.026f, inDir);
                break;

            case WeaponVisualClass.GaussRail:
                _gpuSparks?.EmitImpact(pos, normal, 96, new Color(4.2f, 3.0f, 1.8f, 0.98f), 20f, 0.026f, inDir);
                _gpuSparks?.EmitDustMotes(pos, normal, 48, groundTint with { A = 0.78f }, 6.5f, 0.048f);
                _volumetrics?.EmitFootstepOrTirePuff(pos, groundTint, 1.2f);
                if (!hasCam || pos.DistanceSquaredTo(camPos) <= 65f * 65f)
                {
                    SpawnFlashLight(pos + normal * 0.35f, new Color(0.28f, 0.82f, 1.0f), 4.0f, 13f, 0.12f, priority: 6);
                }
                break;

            case WeaponVisualClass.PlasmaPpc:
                _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless: false, isAirburst: false);
                _gpuSparks?.EmitImpact(pos, normal, 84, new Color(4.0f, 2.8f, 1.6f, 0.98f), 15f, 0.028f, inDir);
                _gpuSparks?.EmitEmberBurst(pos, 40, new Color(3.6f, 2.0f, 0.85f, 0.92f), 4.5f, 0.032f);
                if (!hasCam || pos.DistanceSquaredTo(camPos) <= 75f * 75f)
                {
                    SpawnFlashLight(pos + normal * 0.45f, new Color(0.18f, 0.88f, 1.0f), 3.8f, 13f, 0.14f, priority: 6);
                }
                break;

            case WeaponVisualClass.RocketSalvo:
                _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless: false, isAirburst: false);
                _gpuSparks?.EmitImpact(pos, normal, 112, new Color(5.0f, 2.7f, 0.65f, 0.98f), 16f, 0.028f, inDir);
                _gpuSparks?.EmitEmberBurst(pos, 38, new Color(4.0f, 1.7f, 0.35f, 0.95f), 5.0f, 0.032f);
                _gpuSparks?.EmitAshFlakes(pos + normal * 0.4f, 28, spreadRadius: 1.4f, speed: 2.6f, widthM: 0.068f, lifeMin: 1.6f, lifeMax: 3.2f);
                _gpuSparks?.EmitDustMotes(pos, normal, 56, groundTint with { A = 0.80f }, 7.0f, 0.052f);
                if (!hasCam || pos.DistanceSquaredTo(camPos) <= 75f * 75f)
                {
                    SpawnFlashLight(pos + normal * 0.45f, new Color(1.0f, 0.56f, 0.16f), 4.5f, 14f, 0.14f, priority: 7);
                }
                break;

            case WeaponVisualClass.SwarmSmart:
                _volumetrics?.EmitExplosiveHit(pos, normal, groundTint, wClass, isRecoilless: false, isAirburst: false);
                _gpuSparks?.EmitImpact(pos, normal, 68, new Color(4.2f, 2.8f, 0.85f, 0.98f), 13f, 0.026f, inDir);
                break;
        }
    }

    private void EmitChassisExplosion(
        Vector3 pos,
        float massKg,
        Vector3 camPos,
        bool hasCam,
        Func<float, float, Color> sampleGroundTint)
    {
        if (hasCam && pos.DistanceSquaredTo(camPos) > 280f * 280f)
        {
            return;
        }

        Color gTint = sampleGroundTint(pos.X, pos.Z);
        float scale = Math.Clamp(massKg / 2800f, 0.85f, 1.55f);
        _volumetrics?.EmitChassisExplosion(pos, massKg, gTint);
        _gpuSparks?.EmitSparkBurst(pos, Vector3.Up, 260, new Color(5.6f, 2.9f, 0.70f, 0.98f), 22f, 0.028f);
        _gpuSparks?.EmitEmberBurst(pos, 140, new Color(4.4f, 1.8f, 0.35f, 0.95f), 7.5f, 0.034f);
        _gpuSparks?.EmitAshFlakes(pos + Vector3.Up * 1.1f, 96, spreadRadius: 2.2f * scale, speed: 3.1f, widthM: 0.075f, lifeMin: 1.8f, lifeMax: 3.8f);
        _gpuSparks?.EmitDustMotes(pos, Vector3.Up, 64, gTint with { A = 0.82f }, 9.0f, 0.056f);

        if (!hasCam || pos.DistanceSquaredTo(camPos) <= 95f * 95f)
        {
            SpawnFlashLight(pos + new Vector3(0f, 1.2f, 0f), new Color(1.0f, 0.56f, 0.14f), 6.2f, 16f, 0.18f, priority: 10);
        }
    }

    private void SpawnFlashLight(Vector3 pos, Color color, float energy, float range, float duration, int priority)
    {
        const float CoalesceRadiusSq = 12.25f; // 3.5m
        int coalesceIdx = -1;
        float bestDistSq = float.MaxValue;
        float coalesceCurEnergy = 0f;
        for (int i = 0; i < _flashLights.Length; i++)
        {
            if (!_flashLights[i].Active || priority > _flashLights[i].Priority + 1)
            {
                continue;
            }
            float distSq = _flashLights[i].Light.Position.DistanceSquaredTo(pos);
            if (distSq <= CoalesceRadiusSq && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                coalesceIdx = i;
                float t = Math.Clamp(_flashLights[i].Age / MathF.Max(0.01f, _flashLights[i].Duration), 0f, 1f);
                coalesceCurEnergy = _flashLights[i].StartEnergy * MathF.Pow(1f - t, 1.8f);
            }
        }

        if (coalesceIdx >= 0)
        {
            ref FlashLightSlot coal = ref _flashLights[coalesceIdx];
            float wNew = energy / MathF.Max(0.01f, coalesceCurEnergy + energy);
            Vector3 blendedPos = coal.Light.Position.Lerp(pos, wNew);
            Color blendedColor = coal.Color.Lerp(color, wNew);
            float blendedRange = Math.Clamp(MathF.Max(coal.Range, range), 6.5f, 22f);
            float blendedEnergy = MathF.Min(12.0f, MathF.Max(coalesceCurEnergy, energy) * 1.15f);

            coal.Priority = Math.Max(coal.Priority, priority);
            coal.Duration = MathF.Max(coal.Duration - coal.Age, MathF.Max(0.04f, duration));
            coal.Age = 0f;
            coal.StartEnergy = blendedEnergy;
            coal.Range = blendedRange;
            coal.Color = blendedColor;
            coal.Light.Position = blendedPos;
            coal.Light.LightColor = blendedColor;
            coal.Light.OmniRange = blendedRange;
            coal.Light.LightEnergy = blendedEnergy;
            coal.Light.Visible = true;

            int activeCoalesced = ActiveFlashLightCount;
            if (activeCoalesced > PeakFlashLightCount)
            {
                PeakFlashLightCount = activeCoalesced;
            }
            return;
        }

        int targetIdx = -1;
        for (int i = 0; i < _flashLights.Length; i++)
        {
            if (!_flashLights[i].Active)
            {
                targetIdx = i;
                break;
            }
        }

        if (targetIdx < 0)
        {
            int lowestPri = int.MaxValue;
            float victimCurEnergy = float.MaxValue;
            float victimRemainingRatio = 0f;
            for (int i = 0; i < _flashLights.Length; i++)
            {
                float t = Math.Clamp(_flashLights[i].Age / MathF.Max(0.01f, _flashLights[i].Duration), 0f, 1f);
                float remainingRatio = 1f - t;
                float curEnergy = _flashLights[i].StartEnergy * MathF.Pow(remainingRatio, 1.8f);
                if (_flashLights[i].Priority < lowestPri ||
                    (_flashLights[i].Priority == lowestPri && curEnergy < victimCurEnergy))
                {
                    lowestPri = _flashLights[i].Priority;
                    victimCurEnergy = curEnergy;
                    victimRemainingRatio = remainingRatio;
                    targetIdx = i;
                }
            }
            if (targetIdx < 0 || lowestPri > priority ||
                (lowestPri == priority && victimRemainingRatio > 0.30f && energy < victimCurEnergy * 1.5f))
            {
                return;
            }
        }

        float clampedRange = Math.Clamp(range, 6.5f, 22f);
        ref FlashLightSlot slot = ref _flashLights[targetIdx];
        slot.Active = true;
        slot.Priority = priority;
        slot.Age = 0f;
        slot.Duration = MathF.Max(0.04f, duration);
        slot.StartEnergy = energy;
        slot.Range = clampedRange;
        slot.Color = color;
        slot.Light.Position = pos;
        slot.Light.LightColor = color;
        slot.Light.OmniRange = clampedRange;
        slot.Light.LightEnergy = energy;
        slot.Light.Visible = true;

        int active = ActiveFlashLightCount;
        if (active > PeakFlashLightCount)
        {
            PeakFlashLightCount = active;
        }
    }
}
