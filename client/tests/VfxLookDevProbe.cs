using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;
using SysQuat = System.Numerics.Quaternion;
using SysVec3 = System.Numerics.Vector3;

namespace RustToDust.Client.Tests;

/// <summary>
/// Deterministic standalone slow-motion VFX look-dev capture harness.
/// Drives the exact unmodified ArenaRenderer + AtmosphereSystem + VolumetricCompositorEffect
/// + GpuSparksSystem + ParticlePool + PomDecalPool + ClientOrdnanceMirror pipeline with
/// fixed-dt stepping, saving PNG frame sequences and honest pixel/anchor telemetry JSON.
/// </summary>
public partial class VfxLookDevProbe : Node3D
{
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 720;
    private const float FloorY = 0f;
    private static readonly Color GroundTint = new(0.54f, 0.45f, 0.34f, 1.0f);

    private sealed class ProbeScenarioSpec
    {
        public required string Id { get; init; }
        public required string Description { get; init; }
        public required float DefaultSlowMo { get; init; }
        public required float DefaultDurationSim { get; init; }
        public required Vector3 CamPos { get; init; }
        public required Vector3 CamTarget { get; init; }
        public required float FovDeg { get; init; }
        public required bool ShowShooter { get; init; }
        public required bool ShowTarget { get; init; }
        public required bool ShowSteelPlate { get; init; }
        public required Vector3 ShooterPos { get; init; }
        public required float ShooterYawRad { get; init; }
        public required Vector3 TargetPos { get; init; }
        public required float TargetYawRad { get; init; }
        public ChassisSpec? ShooterChassis { get; init; }
        public required string ShooterHardpointId { get; init; }
        public required ModuleSpec ShooterWeapon { get; init; }
        public required bool IsNightBackdrop { get; init; }
        public Vector3 SunRotDeg { get; init; } = new(-32f, 42f, 0f);
        public required Action<ProbeRuntime, float, List<ISimEvent>, List<TracerEvent>> EmitEventsAtSimTime { get; init; }
    }

    private sealed class ProbeRuntime
    {
        public required ProbeArenaSession Session;
        public required ArenaRenderer Arena;
        public required Camera3D Camera;
        public required ProbeScenarioSpec Spec;
        public int NextTracerId = 1000;
        public long NextHitId = 50000;
        public int NextOrdnanceId = 9000;
        public bool FirstShotFired;
        public int FirstShotFrameIdx = -1;
        public Vector3 FirstShotVisualMuzzle;
        public Vector3 FirstShotVfxOrigin;
        public float FirstShotSparkSpeed;
        public readonly List<PendingAnchorProbe> PendingAnchors = new();
        public readonly List<MuzzleAnchorSample> AnchorSamples = new();
        public readonly HashSet<string> FiredKeys = new(StringComparer.Ordinal);
        public int ShotCount;
        public int ImpactCount;
        public int OrdnanceEventCount;
        public Vector3 PlateCenter = new(0f, 4.2f, 16.0f);
        public Vector3 PlateNormal = new Vector3(-0.42f, 0.14f, -0.896f).Normalized();

        public Vector3 ShooterVisualMuzzleOrFallback()
        {
            var vis = Arena.GetContenderVisual(0);
            if (vis is not null && vis.TryGetMountedWeaponMuzzleWorld(Spec.ShooterHardpointId, out Vector3 muzzle))
            {
                return muzzle;
            }
            return ComputeSimMuzzle(0, Spec.TargetPos.X, Spec.TargetPos.Z);
        }

        public Vector3 ComputeSimMuzzle(int contenderId, float aimX, float aimZ)
        {
            var c = Session.ViewState.Contenders[contenderId];
            var spec = c.Grid.Spec;
            double dx = (double)aimX - c.X;
            double dz = (double)aimZ - c.Z;
            double aimLenD = Math.Sqrt(dx * dx + dz * dz);
            float aimLen = double.IsFinite(aimLenD) ? (float)aimLenD : 0f;
            Vector3 horizDir = !double.IsFinite(aimLenD) || aimLenD < 1e-3
                ? new Vector3(MathF.Sin(c.Yaw), 0f, MathF.Cos(c.Yaw))
                : new Vector3((float)(dx / aimLenD), 0f, (float)(dz / aimLenD));

            float cosYaw = MathF.Cos(c.Yaw);
            float sinYaw = MathF.Sin(c.Yaw);
            float localDirX = horizDir.X * cosYaw - horizDir.Z * sinYaw;
            float localDirZ = horizDir.X * sinYaw + horizDir.Z * cosYaw;
            float clearance =
                MathF.Abs(localDirX) * spec.HalfWidth +
                MathF.Abs(localDirZ) * spec.HalfLength +
                0.35f;
            float muzzleClearance = aimLen < clearance + 0.45f
                ? MathF.Min(clearance, MathF.Max(0.25f, aimLen - 0.45f))
                : clearance;

            return new Vector3(
                c.X + horizDir.X * muzzleClearance,
                c.Y + spec.HalfHeight * 0.25f,
                c.Z + horizDir.Z * muzzleClearance);
        }

        public bool FireOnce(string key, float simTime, float triggerAt)
        {
            if (simTime + 1e-6f < triggerAt || !FiredKeys.Add(key))
            {
                return false;
            }
            return true;
        }

        public void EmitShot(
            List<ISimEvent> events,
            List<TracerEvent> tracers,
            int shooterId,
            Vector3 start,
            Vector3 end,
            WeaponVisualClass wClass,
            string weaponId,
            uint colorRgba,
            float ttl,
            float expectedSparkSpeed,
            int frameIdx)
        {
            int tid = NextTracerId++;
            events.Add(new ShotFiredEvent
            {
                TracerId = tid,
                IsSpectatorShooter = false,
                ShooterId = shooterId,
                StartX = start.X,
                StartY = start.Y,
                StartZ = start.Z,
                EndX = end.X,
                EndY = end.Y,
                EndZ = end.Z,
                ColorRgba = colorRgba,
                Ttl = ttl,
                WeaponClass = (byte)wClass,
                WeaponId = weaponId
            });
            tracers.Add(new TracerEvent(
                start.X, start.Y, start.Z,
                end.X, end.Y, end.Z,
                colorRgba, ttl, wClass, weaponId, tid));
            ShotCount++;

            // Defer muzzle anchor measurement until after ArenaRenderer.ConsumeEvents resolves the actual snapped origin.
            PendingAnchors.Add(new PendingAnchorProbe(
                tid,
                shooterId,
                weaponId,
                Session.ViewState.Contenders[shooterId].Grid.Spec.Id,
                Spec.ShooterHardpointId,
                start,
                expectedSparkSpeed,
                frameIdx));
        }

        public void ResolvePendingAnchors(int currentFrameIdx)
        {
            for (int i = 0; i < PendingAnchors.Count; i++)
            {
                var p = PendingAnchors[i];
                int effectiveFrameIdx = p.FrameIdx >= 0 ? p.FrameIdx : currentFrameIdx;
                Vector3 usedOrigin = Arena.TryGetSnappedTracerOrigin(p.TracerId, out Vector3 snappedOrigin)
                    ? snappedOrigin
                    : p.FallbackStart;
                var vis = Arena.GetContenderVisual(p.ShooterId);
                if (vis is not null && vis.TryGetMountedWeaponMuzzleWorld(p.HardpointId, out Vector3 visualMuzzle))
                {
                    float errM = visualMuzzle.DistanceTo(usedOrigin);
                    float errPx = 0f;
                    if (!Camera.IsPositionBehind(visualMuzzle) && !Camera.IsPositionBehind(usedOrigin))
                    {
                        errPx = Camera.UnprojectPosition(visualMuzzle).DistanceTo(Camera.UnprojectPosition(usedOrigin));
                    }
                    AnchorSamples.Add(new MuzzleAnchorSample(
                        p.WeaponId,
                        p.ChassisId,
                        p.HardpointId,
                        errM,
                        errPx,
                        new[] { visualMuzzle.X, visualMuzzle.Y, visualMuzzle.Z },
                        new[] { usedOrigin.X, usedOrigin.Y, usedOrigin.Z }));

                    if (!FirstShotFired)
                    {
                        FirstShotFired = true;
                        FirstShotFrameIdx = effectiveFrameIdx;
                        FirstShotVisualMuzzle = visualMuzzle;
                        FirstShotVfxOrigin = usedOrigin;
                        FirstShotSparkSpeed = p.ExpectedSparkSpeed;
                    }
                }
                else if (!FirstShotFired)
                {
                    FirstShotFired = true;
                    FirstShotFrameIdx = effectiveFrameIdx;
                    FirstShotVisualMuzzle = p.FallbackStart;
                    FirstShotVfxOrigin = usedOrigin;
                    FirstShotSparkSpeed = p.ExpectedSparkSpeed;
                }
            }
            PendingAnchors.Clear();
        }

        public void EmitImpact(
            List<ISimEvent> events,
            Vector3 hitPos,
            Vector3 normal,
            Vector3 sourcePos,
            HitTargetKind targetKind,
            int targetId,
            WeaponVisualClass wClass,
            string weaponId,
            bool isAirburst = false)
        {
            Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
            events.Add(new HitImpactEvent
            {
                EventId = NextHitId++,
                HitX = hitPos.X,
                HitY = hitPos.Y,
                HitZ = hitPos.Z,
                NormalX = n.X,
                NormalY = n.Y,
                NormalZ = n.Z,
                SourceX = sourcePos.X,
                SourceY = sourcePos.Y,
                SourceZ = sourcePos.Z,
                TargetKind = (byte)targetKind,
                TargetId = targetId,
                CellX = 1,
                CellY = 1,
                WeaponClass = (byte)wClass,
                WeaponId = weaponId,
                IsAirburst = isAirburst,
                Ttl = 0.25f,
                NewCellArmor = 20f,
                NewCellTemp = 120f,
                NewCoreHp = 80f,
                HitSequence = 1,
                ShooterId = 0,
                IsContenderShooter = true,
                ArmorDamage = 18f,
                CoreDamage = 0f,
                Killed = false
            });
            ImpactCount++;
        }

        public void EmitOrdnance(
            List<ISimEvent> events,
            int ordnanceId,
            int parentId,
            OrdnanceEventKind kind,
            ProceduralWeaponKey? weaponKey,
            byte nodeDefIndex,
            OrdnanceVisualShape shape,
            Vector3 pos,
            Vector3 vel,
            uint colorRgba,
            float simTime,
            int targetEntityId = -1)
        {
            events.Add(new OrdnanceNodeEvent
            {
                OrdnanceId = ordnanceId,
                ParentOrdnanceId = parentId,
                Kind = (byte)kind,
                IsSpectatorShooter = false,
                ShooterId = 0,
                WeaponKey = weaponKey,
                NodeDefIndex = nodeDefIndex,
                PosX = pos.X,
                PosY = pos.Y,
                PosZ = pos.Z,
                VelX = vel.X,
                VelY = vel.Y,
                VelZ = vel.Z,
                TargetEntityId = targetEntityId,
                TargetIsSpectator = false,
                SimTime = simTime,
                VisualShape = (byte)shape,
                ColorRgba = colorRgba
            });
            OrdnanceEventCount++;
        }
    }

    private sealed record PendingAnchorProbe(
        int TracerId,
        int ShooterId,
        string WeaponId,
        string ChassisId,
        string HardpointId,
        Vector3 FallbackStart,
        float ExpectedSparkSpeed,
        int FrameIdx);

    private sealed record MuzzleAnchorSample(
        string WeaponId,
        string ChassisId,
        string HardpointId,
        float ErrorM,
        float ErrorPx,
        float[] VisualMuzzleWorld,
        float[] UsedVfxOriginWorld);

    private sealed class ProbeArenaSession : IClientArenaSession
    {
        private readonly LocalArenaSession _inner;
        private readonly Dictionary<int, (SysVec3 Pos, SysQuat Rot, SysVec3 Vel)> _pinnedPoses = new();
        private readonly HashSet<int> _visibleContenders = new();

        public ProbeArenaSession(LocalArenaSession inner)
        {
            _inner = inner;
        }

        public void SetContenderPose(int id, Vector3 pos, float yawRad, bool visible)
        {
            var c = _inner.ViewState.Contenders[id];
            c.X = pos.X;
            c.Y = pos.Y;
            c.Z = pos.Z;
            c.Yaw = yawRad;
            c.VelX = 0f;
            c.VelY = 0f;
            c.VelZ = 0f;
            c.AimX = pos.X + MathF.Sin(yawRad) * 20f;
            c.AimZ = pos.Z + MathF.Cos(yawRad) * 20f;
            _pinnedPoses[id] = (
                new SysVec3(pos.X, pos.Y, pos.Z),
                SysQuat.CreateFromAxisAngle(SysVec3.UnitY, yawRad),
                SysVec3.Zero);
            if (visible) _visibleContenders.Add(id);
            else _visibleContenders.Remove(id);
        }

        public MatchState ViewState => _inner.ViewState;
        public int LocalContenderId => _inner.LocalContenderId;
        public ContenderState LocalContender => _inner.LocalContender;
        public ClientMatchOutcome LocalOutcome => ClientMatchOutcome.Active;
        public int LocalDetectedByCount => 0;
        public bool TryGetLocalContenderContact(int contenderId, out PlayerContactMemory mem) { mem = default; return false; }
        public bool TryGetLocalSpectatorContact(int spectatorId, out PlayerContactMemory mem) { mem = default; return false; }
        public NetworkStatusSnapshot ConnectionStatus => new(NetworkMode.Solo, true, 0, 1, 1, "Probe");
        public IReadOnlyList<OrbitalPod> ActivePods => Array.Empty<OrbitalPod>();
        public DropWaveState DropWaveState => _inner.DropWaveState;
        public IReadOnlyList<DropPodLifecycleEvent> PodEvents => Array.Empty<DropPodLifecycleEvent>();
        public bool IsContenderVisible(int contenderId) => _visibleContenders.Contains(contenderId);
        public bool IsSpectatorVisible(int spectatorId) => false;
        public void BeginRenderFrame(double dt, float physicsAlpha) { }
        public void SubmitLocalInput(in PlayerInput input, bool isPhysicsTick) { }
        public void DrainSimEvents(List<ISimEvent> dest) => dest.Clear();
        public bool RequestEquipCargo(int cargoIndex, string hardpointId) => false;
        public bool RequestJettisonCargo(int cargoIndex) => false;
        public bool RequestJettisonMounted(string hardpointId) => false;
        public bool RequestSetWeaponGroupMask(string hardpointId, byte groupMask) => false;
        public bool RequestToggleChainFireGroup(int groupIndex) => false;
        public bool RequestAutoAssignWeaponGroups() => false;
        public void RequestNewMatch(int seed, ArenaMapKind mapKind) { }

        public (SysVec3 Pos, SysQuat Rot, SysVec3 Vel) GetInterpolatedContenderPose(int contenderId, float alpha) =>
            _pinnedPoses.TryGetValue(contenderId, out var p) ? p : _inner.GetInterpolatedContenderPose(contenderId, alpha);

        public (SysVec3 Pos, SysQuat Rot, SysVec3 Vel) GetInterpolatedSpectatorPose(int spectatorId, float alpha) =>
            _inner.GetInterpolatedSpectatorPose(spectatorId, alpha);

        public bool TryGetInterpolatedPodPose(int podId, float alpha, out SysVec3 pos, out SysQuat rot, out SysVec3 vel)
        {
            pos = SysVec3.Zero;
            rot = SysQuat.Identity;
            vel = SysVec3.Zero;
            return false;
        }

        public bool TrySampleInterpolatedWalkerPose(bool isContender, int id, float alpha, out WalkerVisualSnapshot snap)
        {
            snap = default;
            return false;
        }

        public ClientRayHit CastWorldRayClosest(SysVec3 origin, SysVec3 translation) =>
            new(false, 0UL, origin + translation, SysVec3.UnitY, 1f);

        public void Dispose() => _inner.Dispose();
    }

    private sealed class TelemetryOutput
    {
        public string Scenario { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public float SlowMo { get; set; }
        public int Fps { get; set; }
        public float DurationSim { get; set; }
        public float StepDt { get; set; }
        public int FrameCount { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string GitCommit { get; set; } = string.Empty;
        public string MuzzleChassisId { get; set; } = string.Empty;
        public string MuzzleHardpointId { get; set; } = string.Empty;
        public string MuzzleWeaponId { get; set; } = string.Empty;
        public float MuzzleAnchorErrorPxMax { get; set; }
        public float MuzzleAnchorErrorPxMean { get; set; }
        public float MuzzleAnchorErrorMMax { get; set; }
        public int FirstShotFrameIdx { get; set; } = -1;
        public float Frame0MaxSparkDistM { get; set; }
        public float Frame0DiffMaxDistM { get; set; }
        public float ShaderDt0ConstantSec { get; set; }
        public float ShaderDt0MaxJumpM { get; set; }
        public int PeakActiveFlashLights { get; set; }
        public int FlashLightPoolSize { get; set; }
        public int TotalSparksEmitted { get; set; }
        public int PeakVolumetricEmitters { get; set; }
        public int PeakTransientVfx { get; set; }
        public int ShotCount { get; set; }
        public int ImpactCount { get; set; }
        public int OrdnanceEventCount { get; set; }
        public double GpuMsMedian { get; set; }
        public double VolumetricGpuMsMedian { get; set; }
        public float MinLum { get; set; }
        public float MaxLum { get; set; }
        public int NanPixelCount { get; set; }
        public int BlankFrameCount { get; set; }
        public int BlackFrameCount { get; set; }
        public List<MuzzleAnchorSample> AnchorSamples { get; set; } = new();
    }

    private static uint PackRgba(byte r, byte g, byte b, byte a = 255) =>
        ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;

    private static readonly ProceduralWeaponKey LoalSwarmKey = new(
        Seed: 0x42A1B2C3u,
        Manufacturer: (byte)ManufacturerId.VexNineCollective,
        Archetype: (byte)WeaponArchetypeKind.HomingSwarmPod,
        Tier: 2,
        Flags: 0);

    private static readonly ProceduralWeaponKey DumbRocketKey = new(
        Seed: 0x19F3C4D5u,
        Manufacturer: (byte)ManufacturerId.KorrathiIronworks,
        Archetype: (byte)WeaponArchetypeKind.DumbRocketPod,
        Tier: 1,
        Flags: 0);

    private static readonly ProceduralWeaponKey SabotCannonKey = new(
        Seed: 0x77112233u,
        Manufacturer: (byte)ManufacturerId.KorrathiIronworks,
        Archetype: (byte)WeaponArchetypeKind.SabotSlugCannon,
        Tier: 2,
        Flags: 0);

    private static List<ProbeScenarioSpec> BuildScenarios() => new()
    {
        new ProbeScenarioSpec
        {
            Id = "01_autocannon_mg",
            Description = "Paladin firing mg_762 + autocannon burst onto angled steel plate (3/4 full-chassis muzzle + impact).",
            DefaultSlowMo = 0.10f,
            DefaultDurationSim = 0.12f,
            CamPos = new Vector3(18.5f, 6.4f, 8.8f),
            CamTarget = new Vector3(0.0f, 4.9f, 7.6f),
            FovDeg = 46f,
            ShowShooter = true,
            ShowTarget = false,
            ShowSteelPlate = true,
            ShooterPos = new Vector3(0f, 0f, 0f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 16.0f),
            TargetYawRad = MathF.PI,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.Autocannon,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                Vector3 simMuzzle = rt.ComputeSimMuzzle(0, rt.PlateCenter.X, rt.PlateCenter.Z);
                Vector3 hit = rt.PlateCenter;
                if (rt.FireOnce("ac_0", t, 0.008f))
                {
                    rt.EmitShot(events, tracers, 0, simMuzzle, hit, WeaponVisualClass.Autocannon, "autocannon", PackRgba(255, 165, 65), 0.14f, 13f, -1);
                    rt.EmitImpact(events, hit, rt.PlateNormal, simMuzzle, HitTargetKind.StaticCover, 1, WeaponVisualClass.Autocannon, "autocannon");
                }
                if (rt.FireOnce("mg_1", t, 0.036f))
                {
                    Vector3 h2 = hit + new Vector3(0.45f, 0.35f, 0.05f);
                    rt.EmitShot(events, tracers, 0, simMuzzle, h2, WeaponVisualClass.KineticLight, "mg_762", PackRgba(255, 220, 120), 0.11f, 11f, -1);
                    rt.EmitImpact(events, h2, rt.PlateNormal, simMuzzle, HitTargetKind.StaticCover, 1, WeaponVisualClass.KineticLight, "mg_762");
                }
                if (rt.FireOnce("ac_2", t, 0.072f))
                {
                    Vector3 h3 = hit + new Vector3(-0.40f, -0.25f, -0.04f);
                    rt.EmitShot(events, tracers, 0, simMuzzle, h3, WeaponVisualClass.Autocannon, "autocannon", PackRgba(255, 155, 55), 0.14f, 13f, -1);
                    rt.EmitImpact(events, h3, rt.PlateNormal, simMuzzle, HitTargetKind.StaticCover, 1, WeaponVisualClass.Autocannon, "autocannon");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "02_gauss_lance",
            Description = "Paladin firing gauss railgun + gilded_lance thermal beam into armored Jackal.",
            DefaultSlowMo = 0.10f,
            DefaultDurationSim = 0.12f,
            CamPos = new Vector3(24.0f, 7.6f, 11.5f),
            CamTarget = new Vector3(0.0f, 5.0f, 11.5f),
            FovDeg = 48f,
            ShowShooter = true,
            ShowTarget = true,
            ShowSteelPlate = false,
            ShooterPos = new Vector3(0f, 0f, 0f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 23.0f),
            TargetYawRad = MathF.PI,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.GildedLance,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                Vector3 simMuzzle = rt.ComputeSimMuzzle(0, 0f, 23.0f);
                Vector3 targetHit = new(0f, 3.2f, 21.0f);
                Vector3 hitNormal = new Vector3(0.12f, 0.15f, -0.98f).Normalized();
                if (rt.FireOnce("gauss_0", t, 0.008f))
                {
                    rt.EmitShot(events, tracers, 0, simMuzzle, targetHit, WeaponVisualClass.GaussRail, "gauss", PackRgba(90, 210, 255), 0.22f, 19f, -1);
                    rt.EmitImpact(events, targetHit, hitNormal, simMuzzle, HitTargetKind.Contender, 1, WeaponVisualClass.GaussRail, "gauss");
                }
                if (rt.FireOnce("lance_1", t, 0.052f))
                {
                    Vector3 h2 = targetHit + new Vector3(0.4f, 0.35f, 0.05f);
                    rt.EmitShot(events, tracers, 0, simMuzzle, h2, WeaponVisualClass.ThermalBeam, "gilded_lance", PackRgba(255, 210, 95), 0.28f, 13f, -1);
                    rt.EmitImpact(events, h2, hitNormal, simMuzzle, HitTargetKind.Contender, 1, WeaponVisualClass.ThermalBeam, "gilded_lance");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "03_recoilless_artillery",
            Description = "Low rear-3/4 shot of Manticore recoilless rifle firing (rear backblast + muzzle flash) + HE ground crater.",
            DefaultSlowMo = 0.10f,
            DefaultDurationSim = 0.13f,
            CamPos = new Vector3(17.5f, 5.8f, -10.5f),
            CamTarget = new Vector3(0.0f, 4.4f, 5.0f),
            FovDeg = 54f,
            ShowShooter = true,
            ShowTarget = false,
            ShowSteelPlate = false,
            ShooterPos = new Vector3(0f, 0f, 0f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 18.0f),
            TargetYawRad = MathF.PI,
            ShooterChassis = Catalog.Manticore,
            ShooterHardpointId = "hp.weapon.tail",
            ShooterWeapon = Catalog.Recoilless,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                Vector3 simMuzzle = rt.ComputeSimMuzzle(0, 0f, 18.0f);
                Vector3 groundHit = new(0f, 0.08f, 18.0f);
                if (rt.FireOnce("recoilless_0", t, 0.008f))
                {
                    rt.EmitShot(events, tracers, 0, simMuzzle, groundHit, WeaponVisualClass.Explosive, "recoilless", PackRgba(255, 145, 55), 0.24f, 15f, -1);
                }
                if (rt.FireOnce("recoilless_hit", t, 0.045f))
                {
                    rt.EmitImpact(events, groundHit, Vector3.Up, simMuzzle, HitTargetKind.Terrain, -1, WeaponVisualClass.Explosive, "recoilless");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "04_rockets_loal",
            Description = "HomingSwarm LOAL 2-stage launch + stage transition + sabot split + rocket detonation.",
            DefaultSlowMo = 0.25f,
            DefaultDurationSim = 0.45f,
            CamPos = new Vector3(28.0f, 10.0f, 14.0f),
            CamTarget = new Vector3(0.0f, 6.8f, 16.0f),
            FovDeg = 54f,
            ShowShooter = true,
            ShowTarget = true,
            ShowSteelPlate = false,
            ShooterPos = new Vector3(0f, 0f, 0f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 32.0f),
            TargetYawRad = MathF.PI,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.Flak,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                Vector3 simMuzzle = rt.ComputeSimMuzzle(0, 0f, 32.0f);
                if (rt.FireOnce("swarm_launch", t, 0.012f))
                {
                    rt.EmitShot(events, tracers, 0, simMuzzle, new Vector3(0f, 10.5f, 10f), WeaponVisualClass.SwarmSmart, "swarm_pod", PackRgba(165, 255, 95), 0.16f, 12f, -1);
                    rt.EmitOrdnance(events, 9101, 0, OrdnanceEventKind.Spawned, LoalSwarmKey, 0, OrdnanceVisualShape.SabotCarrier, simMuzzle, new Vector3(0.2f, 12f, 18f), PackRgba(180, 255, 90), t, 1);
                    rt.EmitShot(events, tracers, 0, simMuzzle + new Vector3(-0.8f, 0.3f, 0f), new Vector3(-0.8f, 4.5f, 32f), WeaponVisualClass.RocketSalvo, "rocket_salvo", PackRgba(255, 165, 65), 0.18f, 13f, -1);
                    rt.EmitOrdnance(events, 9201, 0, OrdnanceEventKind.Spawned, DumbRocketKey, 0, OrdnanceVisualShape.Rocket, simMuzzle + new Vector3(-0.8f, 0.3f, 0f), new Vector3(-0.5f, 6f, 30f), PackRgba(255, 150, 55), t, 1);
                }
                if (rt.FireOnce("sabot_stage", t, 0.110f))
                {
                    Vector3 p = new(0.25f, 9.2f, 7.5f);
                    rt.EmitOrdnance(events, 9102, 9101, OrdnanceEventKind.StageTransition, LoalSwarmKey, 1, OrdnanceVisualShape.Rocket, p, new Vector3(0.1f, 9f, 32f), PackRgba(150, 255, 85), t, 1);
                }
                if (rt.FireOnce("loal_split", t, 0.220f))
                {
                    Vector3 p = new(0.35f, 10.6f, 16.2f);
                    rt.EmitOrdnance(events, 9102, 9101, OrdnanceEventKind.Split, LoalSwarmKey, 1, OrdnanceVisualShape.Rocket, p, new Vector3(0f, 2f, 34f), PackRgba(165, 255, 95), t, 1);
                    rt.EmitOrdnance(events, 9103, 9102, OrdnanceEventKind.Spawned, LoalSwarmKey, 2, OrdnanceVisualShape.Rocket, p + new Vector3(0.6f, 0.4f, 0f), new Vector3(1.5f, -4f, 32f), PackRgba(180, 255, 95), t, 1);
                    rt.EmitOrdnance(events, 9104, 9102, OrdnanceEventKind.Spawned, LoalSwarmKey, 2, OrdnanceVisualShape.Rocket, p + new Vector3(-0.6f, 0.2f, 0f), new Vector3(-1.5f, -5f, 32f), PackRgba(180, 255, 95), t, 1);
                }
                if (rt.FireOnce("rocket_det", t, 0.340f))
                {
                    Vector3 p = new(-0.5f, 3.2f, 30.2f);
                    rt.EmitOrdnance(events, 9201, 0, OrdnanceEventKind.Detonated, DumbRocketKey, 0, OrdnanceVisualShape.Rocket, p, Vector3.Zero, PackRgba(255, 145, 50), t, 1);
                    rt.EmitImpact(events, p, new Vector3(0f, 0.2f, -0.98f), simMuzzle, HitTargetKind.Contender, 1, WeaponVisualClass.RocketSalvo, "rocket_salvo");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "05_plasma_pd",
            Description = "Dusk backdrop: touring_plasma shot + pd_flak airburst + OrdnanceEventKind.Intercepted.",
            DefaultSlowMo = 0.15f,
            DefaultDurationSim = 0.20f,
            CamPos = new Vector3(21.0f, 7.2f, 10.0f),
            CamTarget = new Vector3(0.0f, 6.0f, 12.0f),
            FovDeg = 50f,
            ShowShooter = true,
            ShowTarget = false,
            ShowSteelPlate = false,
            ShooterPos = new Vector3(0f, 0f, 0f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 22f),
            TargetYawRad = MathF.PI,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.TouringPlasma,
            IsNightBackdrop = true,
            SunRotDeg = new Vector3(-12f, 68f, 0f),
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                Vector3 simMuzzle = rt.ComputeSimMuzzle(0, 0f, 22f);
                if (rt.FireOnce("plasma_0", t, 0.012f))
                {
                    rt.EmitShot(events, tracers, 0, simMuzzle, new Vector3(0f, 4.0f, 20.5f), WeaponVisualClass.PlasmaPpc, "touring_plasma", PackRgba(75, 225, 255), 0.22f, 12f, -1);
                    rt.EmitOrdnance(events, 9301, 0, OrdnanceEventKind.Spawned, DumbRocketKey, 0, OrdnanceVisualShape.Rocket, new Vector3(0.5f, 8.2f, 19.0f), new Vector3(-0.2f, -1.0f, -22f), PackRgba(255, 165, 65), t, 0);
                }
                if (rt.FireOnce("pd_intercept", t, 0.068f))
                {
                    Vector3 airPos = new(0.35f, 7.5f, 14.5f);
                    rt.EmitShot(events, tracers, 0, simMuzzle, airPos, WeaponVisualClass.KineticLight, "pd_flak", PackRgba(255, 195, 75), 0.14f, 14f, -1);
                    rt.EmitImpact(events, airPos, new Vector3(0f, 0f, -1f), simMuzzle, HitTargetKind.StaticCover, -1, WeaponVisualClass.KineticLight, "pd_flak", isAirburst: true);
                    rt.EmitOrdnance(events, 9301, 0, OrdnanceEventKind.Intercepted, DumbRocketKey, 0, OrdnanceVisualShape.Rocket, airPos + new Vector3(0.5f, 0.2f, -0.5f), Vector3.Zero, PackRgba(255, 190, 70), t, 0);
                }
                if (rt.FireOnce("plasma_hit", t, 0.120f))
                {
                    rt.EmitImpact(events, new Vector3(0f, 0.10f, 19.5f), Vector3.Up, simMuzzle, HitTargetKind.Terrain, -1, WeaponVisualClass.PlasmaPpc, "touring_plasma");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "06_hit_impact",
            Description = "Macro grazing impact bay: ~24 deg steel armor hit (tests spark reflection vs normal bias) + fresh crater heat.",
            DefaultSlowMo = 0.10f,
            DefaultDurationSim = 0.12f,
            CamPos = new Vector3(7.6f, 4.4f, 8.6f),
            CamTarget = new Vector3(-0.3f, 3.2f, 15.8f),
            FovDeg = 44f,
            ShowShooter = false,
            ShowTarget = false,
            ShowSteelPlate = true,
            ShooterPos = new Vector3(-9.0f, 0f, 11.8f),
            ShooterYawRad = 0.65f,
            TargetPos = new Vector3(0f, 0f, 16.0f),
            TargetYawRad = MathF.PI,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.Autocannon,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                // Grazing shot arriving from front-left (~24 deg off plate plane) so specular reflect(inDir, normal) points cleanly RIGHT!
                Vector3 sourcePos = new(-9.0f, 3.8f, 11.8f);
                Vector3 hit = new(0.0f, 3.8f, 15.8f);
                Vector3 plateN = new Vector3(0f, 0.12f, -0.9928f).Normalized();
                if (rt.FireOnce("grazing_ac", t, 0.008f))
                {
                    rt.EmitShot(events, tracers, 0, sourcePos, hit, WeaponVisualClass.Autocannon, "autocannon", PackRgba(255, 165, 65), 0.10f, 13.5f, -1);
                    rt.EmitImpact(events, hit, plateN, sourcePos, HitTargetKind.StaticCover, 1, WeaponVisualClass.Autocannon, "autocannon");
                }
                if (rt.FireOnce("ground_he", t, 0.045f))
                {
                    Vector3 gHit = new(-0.8f, 0.05f, 14.2f);
                    rt.EmitImpact(events, gHit, Vector3.Up, sourcePos, HitTargetKind.Terrain, -1, WeaponVisualClass.Explosive, "recoilless");
                }
            }
        },
        new ProbeScenarioSpec
        {
            Id = "07_mech_destruction",
            Description = "Hero 3/4 Paladin elimination explosion (reactor flash, fireball cooling, embers, debris, smoke).",
            DefaultSlowMo = 0.35f,
            DefaultDurationSim = 0.70f,
            CamPos = new Vector3(21.5f, 8.8f, 18.0f),
            CamTarget = new Vector3(0.0f, 5.2f, 0.0f),
            FovDeg = 50f,
            ShowShooter = false,
            ShowTarget = true,
            ShowSteelPlate = false,
            ShooterPos = new Vector3(-40f, 0f, -40f),
            ShooterYawRad = 0f,
            TargetPos = new Vector3(0f, 0f, 0f),
            TargetYawRad = 0.48f,
            ShooterHardpointId = "hp.weapon.arm_r",
            ShooterWeapon = Catalog.Autocannon,
            IsNightBackdrop = false,
            EmitEventsAtSimTime = (rt, t, events, tracers) =>
            {
                if (rt.FireOnce("elim_0", t, 0.020f))
                {
                    events.Add(new ContenderEliminatedEvent
                    {
                        VictimId = 1,
                        KillerId = 0,
                        IsSpectatorKiller = false,
                        KillerKills = 1,
                        VictimLifecycleByte = (byte)ContenderLifecycle.Eliminated
                    });
                    rt.ImpactCount++;
                }
            }
        }
    };

    public override void _Ready() => _ = RunAsync();

    private async Task RunAsync()
    {
        int exitCode = 0;
        try
        {
            var args = ParseArgs(OS.GetCmdlineUserArgs());
            string scenarioArg = args.TryGetValue("scenario", out var sVal) ? sVal : "all";
            float? slowMoOverride = args.TryGetValue("slowmo", out var smVal) && float.TryParse(smVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float sm) ? sm : null;
            int fps = args.TryGetValue("fps", out var fpsVal) && int.TryParse(fpsVal, out int f) ? Math.Clamp(f, 15, 240) : 120;
            float? durOverride = args.TryGetValue("duration-sim", out var dVal) && float.TryParse(dVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float d) ? d : null;
            string outRoot = args.TryGetValue("out", out var oVal) && !string.IsNullOrWhiteSpace(oVal)
                ? oVal
                : Path.Combine(ProjectSettings.GlobalizePath("res://"), "..", "tools", "vfx", "out");
            int maxFramesCap = args.TryGetValue("max-frames", out var mfVal) && int.TryParse(mfVal, out int mf) ? Math.Clamp(mf, 8, 2000) : 480;

            Directory.CreateDirectory(outRoot);
            AudioServer.SetBusMute(0, true);
            GetViewport().UseTaa = false; // Keep crisp single-frame slow-mo edges during capture

            string gitCommit = args.TryGetValue("commit", out var cVal) && !string.IsNullOrWhiteSpace(cVal)
                ? cVal
                : ReadGitCommitShort();
            float shaderDt0Const = ReadSparkShaderDt0Constant();
            var allScenarios = BuildScenarios();
            var selected = string.Equals(scenarioArg, "all", StringComparison.OrdinalIgnoreCase)
                ? allScenarios
                : allScenarios.Where(s => string.Equals(s.Id, scenarioArg, StringComparison.OrdinalIgnoreCase)).ToList();

            if (selected.Count == 0)
            {
                GD.PushError($"VFX_LOOKDEV FAIL: unknown scenario '{scenarioArg}'");
                GetTree().Quit(2);
                return;
            }

            foreach (var spec in selected)
            {
                float slowMo = slowMoOverride ?? spec.DefaultSlowMo;
                float durationSim = durOverride ?? spec.DefaultDurationSim;
                string scenarioDir = Path.Combine(outRoot, spec.Id);
                Directory.CreateDirectory(scenarioDir);

                GD.Print($"VFX_LOOKDEV START: {spec.Id} slowMo={slowMo:F2} fps={fps} durationSim={durationSim:F3} out={scenarioDir}");
                var telemetry = await RunScenarioAsync(spec, slowMo, fps, durationSim, maxFramesCap, scenarioDir, gitCommit, shaderDt0Const);

                string jsonPath = Path.Combine(scenarioDir, "telemetry.json");
                File.WriteAllText(jsonPath, JsonSerializer.Serialize(telemetry, new JsonSerializerOptions { WriteIndented = true }));
                GD.Print(
                    $"VFX_LOOKDEV DONE: {spec.Id} frames={telemetry.FrameCount} " +
                    $"muzzleErrPx={telemetry.MuzzleAnchorErrorPxMax:F2} " +
                    $"f0DiffM={telemetry.Frame0DiffMaxDistM:F3} shaderDt0MaxM={telemetry.ShaderDt0MaxJumpM:F3} " +
                    $"lights={telemetry.PeakActiveFlashLights}/{telemetry.FlashLightPoolSize} " +
                    $"gpuMsMed={telemetry.GpuMsMedian:F2} volMsMed={telemetry.VolumetricGpuMsMedian:F2} " +
                    $"nan={telemetry.NanPixelCount} blank={telemetry.BlankFrameCount}");
            }
        }
        catch (Exception ex)
        {
            GD.PushError($"VFX_LOOKDEV FAIL: {ex}");
            exitCode = 1;
        }

        GetTree().Quit(exitCode);
    }

    private async Task<TelemetryOutput> RunScenarioAsync(
        ProbeScenarioSpec spec,
        float slowMo,
        int fps,
        float durationSim,
        int maxFramesCap,
        string scenarioDir,
        string gitCommit,
        float shaderDt0Const)
    {
        float stepDt = slowMo / fps;
        int frameCount = Math.Clamp((int)MathF.Ceiling(durationSim / stepDt), 16, maxFramesCap);
        Engine.TimeScale = slowMo;
        RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);

        var stage = new Node3D { Name = $"Stage_{spec.Id}" };
        AddChild(stage);

        // Fresh AtmosphereSystem + ArenaRenderer matching live game wiring
        var atmosphere = new AtmosphereSystem { Name = "AtmosphereSystem" };
        stage.AddChild(atmosphere);
        atmosphere.ApplyMap(ArenaMapKind.Desert);
        atmosphere.Sun.RotationDegrees = spec.SunRotDeg;
        if (spec.IsNightBackdrop)
        {
            atmosphere.SetTargetWeather(WeatherPresets.ClearAlpine);
            atmosphere.SnapWeather(WeatherPresets.ClearAlpine);
            atmosphere.Environment.AmbientLightEnergy = 0.22f;
            atmosphere.Environment.TonemapExposure = 0.72f;
            atmosphere.Sun.LightEnergy = 0.45f;
            atmosphere.Sun.LightColor = new Color(0.58f, 0.66f, 0.90f);
        }
        else
        {
            atmosphere.Environment.TonemapExposure = 0.86f;
        }

        BuildFiringBayBackdrop(stage, spec);

        using var localInner = new LocalArenaSession(seed: 1337, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
        using var session = new ProbeArenaSession(localInner);

        // Reset contenders: 0 = Paladin shooter, 1 = Jackal target (or victim), others hidden.
        var state = session.ViewState;
        state.Tracers.Clear();
        ConfigureContender(state.Contenders[0], spec.ShooterChassis ?? Catalog.Paladin, spec.ShooterHardpointId, spec.ShooterWeapon);
        ConfigureContender(
            state.Contenders[1],
            spec.Id == "07_mech_destruction" ? Catalog.Paladin : Catalog.Jackal,
            spec.Id == "07_mech_destruction" ? "hp.weapon.arm_r" : "hp.weapon.roof",
            Catalog.Autocannon);

        for (int i = 0; i < state.Contenders.Count; i++)
        {
            var c = state.Contenders[i];
            float rideY = FloorY + MathF.Max(0.45f, c.Grid.Spec.HalfHeight);
            if (i == 0)
            {
                session.SetContenderPose(i, new Vector3(spec.ShooterPos.X, rideY, spec.ShooterPos.Z), spec.ShooterYawRad, spec.ShowShooter);
            }
            else if (i == 1)
            {
                session.SetContenderPose(i, new Vector3(spec.TargetPos.X, rideY, spec.TargetPos.Z), spec.TargetYawRad, spec.ShowTarget);
            }
            else
            {
                session.SetContenderPose(i, new Vector3(400f + i * 20f, rideY, 400f), 0f, visible: false);
            }
        }

        var arena = new ArenaRenderer { Name = "Arena" };
        stage.AddChild(arena);
        var highSettings = new GraphicsSettings();
        highSettings.Apply(
            VfxResolutionScale.Full,
            VolumetricSamples.High,
            borderlessFullscreen: false,
            volumetricCloudsEnabled: true,
            terrainQuality: TerrainQuality.High,
            persist: false);
        arena.ApplyGraphicsSettings(highSettings);
        atmosphere.ApplyGraphicsSettings(highSettings);
        atmosphere.BindEmitterPool(arena.Volumetrics);
        if (atmosphere.VolumetricEffect is not null)
        {
            atmosphere.VolumetricEffect.ProfilingEnabled = true;
            atmosphere.VolumetricEffect.ResetCloudHistory();
        }
        arena.SetAtmosphereLighting(spec.IsNightBackdrop ? 0.85f : 0.0f, atmosphere.CurrentVisualWeather);

        var cam = new Camera3D
        {
            Name = "LookDevCam",
            Fov = spec.FovDeg,
            Near = 0.25f,
            Far = 2000f,
            Current = true
        };
        stage.AddChild(cam);
        cam.LookAtFromPosition(spec.CamPos, spec.CamTarget, Vector3.Up);
        // Set particle SpeedScale = 1.0 because Engine.TimeScale already scales GpuParticles3D DELTA.
        arena.GpuSparks.ParticlesNode.SpeedScale = 1.0f;

        var rt = new ProbeRuntime
        {
            Session = session,
            Arena = arena,
            Camera = cam,
            Spec = spec,
            PlateNormal = spec.Id == "06_hit_impact"
                ? new Vector3(0f, 0.12f, -0.9928f).Normalized()
                : new Vector3(-0.42f, 0.14f, -0.896f).Normalized()
        };

        // Prewarm shaders & volumetric buffers so frame 0 has no pipeline-compile blank.
        arena.Sync(session, 0f, stepDt, 1f);
        arena.PrewarmVfxShaders(spec.CamTarget, (spec.CamTarget - spec.CamPos).Normalized());
        var emptyEvents = new List<ISimEvent>(8);
        var emptyFootsteps = new List<FootstepPulse>(0);
        for (int w = 0; w < 6; w++)
        {
            arena.Sync(session, 0f, stepDt, 1f);
            arena.ConsumeEvents(session, emptyEvents, emptyFootsteps, stepDt, (_, _) => GroundTint);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        }

        // Capture clean pre-shot reference image for frame-0 spark pixel-diff measurement.
        Image preShotImg = GetViewport().GetTexture().GetImage();
        Color[] preShotPixels = ReadRgbPixels(preShotImg);

        var gpuSamples = new List<double>(frameCount);
        var volGpuSamples = new List<double>(frameCount);
        float minLum = float.MaxValue;
        float maxLum = float.MinValue;
        int nanPixelCount = 0;
        int blankFrameCount = 0;
        int blackFrameCount = 0;
        int peakVolEmitters = 0;
        int peakTransientVfx = 0;
        float frame0DiffMaxDistM = 0f;
        bool frame0DiffMeasured = false;

        var frameEvents = new List<ISimEvent>(16);
        var newTracers = new List<TracerEvent>(8);

        for (int i = 0; i < frameCount; i++)
        {
            float simTime = i * stepDt;
            frameEvents.Clear();
            newTracers.Clear();

            // Age active tracers by exact stepDt.
            for (int ti = state.Tracers.Count - 1; ti >= 0; ti--)
            {
                var tr = state.Tracers[ti];
                float nextTtl = tr.Ttl - stepDt;
                if (nextTtl <= 0f) state.Tracers.RemoveAt(ti);
                else state.Tracers[ti] = tr with { Ttl = nextTtl };
            }

            spec.EmitEventsAtSimTime(rt, simTime, frameEvents, newTracers);
            for (int ti = 0; ti < newTracers.Count; ti++)
            {
                state.Tracers.Add(newTracers[ti]);
            }

            arena.Sync(session, simTime, stepDt, 1f);
            arena.ConsumeEvents(session, frameEvents, emptyFootsteps, stepDt, (_, _) => GroundTint);
            rt.ResolvePendingAnchors(i);

            if (arena.Volumetrics.ActiveEmitterCount > peakVolEmitters)
            {
                peakVolEmitters = arena.Volumetrics.ActiveEmitterCount;
            }
            if (arena.TransientVfxCount > peakTransientVfx)
            {
                peakTransientVfx = arena.TransientVfxCount;
            }

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);

            Image frameImg = GetViewport().GetTexture().GetImage();
            string framePath = Path.Combine(scenarioDir, $"frame_{i:D4}.png");
            frameImg.SavePng(framePath);

            // Pixel health & luminance bounds
            AnalyzeFrame(frameImg, out float fMinLum, out float fMaxLum, out int fNan, out bool fBlank, out bool fBlack);
            if (fMinLum < minLum) minLum = fMinLum;
            if (fMaxLum > maxLum) maxLum = fMaxLum;
            nanPixelCount += fNan;
            if (fBlank) blankFrameCount++;
            if (fBlack) blackFrameCount++;

            // Measure frame-0 spark travel from real rendered pixel delta right after first shot.
            if (!frame0DiffMeasured && rt.FirstShotFrameIdx >= 0 && i == rt.FirstShotFrameIdx)
            {
                frame0DiffMeasured = true;
                frame0DiffMaxDistM = MeasureFrame0MaxDistMeters(frameImg, preShotPixels, cam, rt.FirstShotVfxOrigin);
            }

            double gpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());
            if (gpuMs > 0.0 && double.IsFinite(gpuMs))
            {
                gpuSamples.Add(gpuMs);
            }
            if (atmosphere.VolumetricEffect is { LastTotalGpuMs: > 0.0 } volFx && double.IsFinite(volFx.LastTotalGpuMs))
            {
                volGpuSamples.Add(volFx.LastTotalGpuMs);
            }
        }

        // Cleanup stage before next scenario
        Engine.TimeScale = 1.0;
        stage.QueueFree();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        float errPxMax = rt.AnchorSamples.Count > 0 ? rt.AnchorSamples.Max(a => a.ErrorPx) : 0f;
        float errPxMean = rt.AnchorSamples.Count > 0 ? rt.AnchorSamples.Average(a => a.ErrorPx) : 0f;
        float errMMax = rt.AnchorSamples.Count > 0 ? rt.AnchorSamples.Max(a => a.ErrorM) : 0f;
        float dt0MaxJumpM = shaderDt0Const * rt.FirstShotSparkSpeed * (2.80f + 0.30f * 1.732f);

        return new TelemetryOutput
        {
            Scenario = spec.Id,
            Description = spec.Description,
            SlowMo = slowMo,
            Fps = fps,
            DurationSim = durationSim,
            StepDt = stepDt,
            FrameCount = frameCount,
            Width = DefaultWidth,
            Height = DefaultHeight,
            GitCommit = gitCommit,
            MuzzleChassisId = state.Contenders[0].Grid.Spec.Id,
            MuzzleHardpointId = spec.ShooterHardpointId,
            MuzzleWeaponId = spec.ShooterWeapon.Id,
            MuzzleAnchorErrorPxMax = MathF.Round(errPxMax, 3),
            MuzzleAnchorErrorPxMean = MathF.Round(errPxMean, 3),
            MuzzleAnchorErrorMMax = MathF.Round(errMMax, 4),
            FirstShotFrameIdx = rt.FirstShotFrameIdx,
            Frame0MaxSparkDistM = MathF.Round(MathF.Max(frame0DiffMaxDistM, dt0MaxJumpM), 3),
            Frame0DiffMaxDistM = MathF.Round(frame0DiffMaxDistM, 3),
            ShaderDt0ConstantSec = shaderDt0Const,
            ShaderDt0MaxJumpM = MathF.Round(dt0MaxJumpM, 3),
            PeakActiveFlashLights = arena.Particles.PeakFlashLightCount,
            FlashLightPoolSize = arena.Particles.FlashLightPoolSize,
            TotalSparksEmitted = arena.GpuSparks.TotalEmittedCount,
            PeakVolumetricEmitters = peakVolEmitters,
            PeakTransientVfx = peakTransientVfx,
            ShotCount = rt.ShotCount,
            ImpactCount = rt.ImpactCount,
            OrdnanceEventCount = rt.OrdnanceEventCount,
            GpuMsMedian = Math.Round(Median(gpuSamples), 3),
            VolumetricGpuMsMedian = Math.Round(Median(volGpuSamples), 3),
            MinLum = float.IsFinite(minLum) ? MathF.Round(minLum, 4) : 0f,
            MaxLum = float.IsFinite(maxLum) ? MathF.Round(maxLum, 4) : 0f,
            NanPixelCount = nanPixelCount,
            BlankFrameCount = blankFrameCount,
            BlackFrameCount = blackFrameCount,
            AnchorSamples = rt.AnchorSamples
        };
    }

    private static void ConfigureContender(ContenderState c, ChassisSpec chassis, string hardpointId, ModuleSpec weapon)
    {
        c.Lifecycle = ContenderLifecycle.Active;
        c.Grid = new ChassisGrid(chassis);
        // Try mounting the requested weapon on the requested hardpoint; fail loudly if the chassis cannot fit it.
        if (c.Grid.TryMount(weapon, hardpointId, grantNewArmorDelta: false))
        {
            return;
        }
        foreach (var hp in chassis.Hardpoints)
        {
            if (hp.Kind == HardpointKind.Weapon && c.Grid.TryMount(weapon, hp.Id, grantNewArmorDelta: false))
            {
                return;
            }
        }
        throw new InvalidOperationException(
            $"ConfigureContender: cannot mount weapon '{weapon.Id}' ({weapon.Width}x{weapon.Height}) on chassis '{chassis.Id}' (requested '{hardpointId}').");
    }

    private static void BuildFiringBayBackdrop(Node3D stage, ProbeScenarioSpec spec)
    {
        // Clean desert concrete/sand test pad with subtle 2m scale grid lines so slow-mo travel distances are instantly legible.
        var gridImg = Image.CreateEmpty(256, 256, false, Image.Format.Rgb8);
        Color baseSand = spec.IsNightBackdrop ? new Color(0.24f, 0.23f, 0.25f) : new Color(0.49f, 0.43f, 0.35f);
        Color gridLine = spec.IsNightBackdrop ? new Color(0.32f, 0.32f, 0.36f) : new Color(0.36f, 0.31f, 0.25f);
        for (int y = 0; y < 256; y++)
        {
            for (int x = 0; x < 256; x++)
            {
                bool line = (x < 3 || y < 3 || Math.Abs(x - 128) < 2 || Math.Abs(y - 128) < 2);
                gridImg.SetPixel(x, y, line ? gridLine : baseSand);
            }
        }
        gridImg.GenerateMipmaps();
        var padTex = ImageTexture.CreateFromImage(gridImg);
        var padMat = new StandardMaterial3D
        {
            AlbedoTexture = padTex,
            Uv1Scale = new Vector3(45f, 45f, 1f), // 180m / 45 = 4m per tile => 2m minor grid lines
            Roughness = 0.92f,
            Metallic = 0.02f
        };
        stage.AddChild(new MeshInstance3D
        {
            Name = "LookDevPad",
            Mesh = new PlaneMesh { Size = new Vector2(180f, 180f) },
            MaterialOverride = padMat,
            Position = new Vector3(0f, FloorY, 10f)
        });

        // Distance marker posts every 5m along firing lane (X = -3.8m) for visual scale in slow-mo videos.
        var postMat = new StandardMaterial3D { AlbedoColor = new Color(0.75f, 0.68f, 0.56f), Roughness = 0.85f };
        var capMat = new StandardMaterial3D { AlbedoColor = new Color(0.85f, 0.40f, 0.14f), Roughness = 0.55f };
        for (int z = 0; z <= 25; z += 5)
        {
            stage.AddChild(new MeshInstance3D
            {
                Name = $"ScalePost_{z}",
                Mesh = new BoxMesh { Size = new Vector3(0.14f, 1.0f, 0.14f) },
                MaterialOverride = postMat,
                Position = new Vector3(-3.8f, FloorY + 0.5f, z)
            });
            stage.AddChild(new MeshInstance3D
            {
                Name = $"ScaleCap_{z}",
                Mesh = new BoxMesh { Size = new Vector3(0.20f, 0.14f, 0.20f) },
                MaterialOverride = capMat,
                Position = new Vector3(-3.8f, FloorY + 1.05f, z)
            });
        }

        if (spec.ShowSteelPlate)
        {
            var steelMat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.26f, 0.28f, 0.30f),
                Metallic = 0.80f,
                Roughness = 0.42f
            };
            float yaw = spec.Id == "06_hit_impact" ? 0.0f : -0.44f;
            stage.AddChild(new MeshInstance3D
            {
                Name = "AngledArmorPlate",
                Mesh = new BoxMesh { Size = new Vector3(8.0f, 8.4f, 0.36f) },
                MaterialOverride = steelMat,
                Transform = new Transform3D(new Basis(Vector3.Up, yaw) * new Basis(Vector3.Right, 0.12f), new Vector3(0f, FloorY + 4.2f, 16.15f))
            });
        }
    }

    private static Color[] ReadRgbPixels(Image img)
    {
        int w = img.GetWidth();
        int h = img.GetHeight();
        var buf = new Color[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                buf[y * w + x] = img.GetPixel(x, y);
            }
        }
        return buf;
    }

    private static float MeasureFrame0MaxDistMeters(Image img, Color[] prePixels, Camera3D cam, Vector3 muzzleWorld)
    {
        if (cam.IsPositionBehind(muzzleWorld))
        {
            return 0f;
        }
        Vector2 muzzlePx = cam.UnprojectPosition(muzzleWorld);
        int w = img.GetWidth();
        int h = img.GetHeight();
        Vector3 camFwd = (-cam.GlobalTransform.Basis.Z).Normalized();
        float distToMuzzle = MathF.Max(0.5f, (muzzleWorld - cam.GlobalPosition).Dot(camFwd));
        float focalPx = (h * 0.5f) / MathF.Tan(Mathf.DegToRad(cam.Fov * 0.5f));
        float metersPerPx = distToMuzzle / focalPx;

        // Bound search within a 340 px radius around muzzle so distant tracer target hits don't pollute spark birth distance.
        int minX = Math.Clamp((int)(muzzlePx.X - 340f), 0, w - 1);
        int maxX = Math.Clamp((int)(muzzlePx.X + 340f), 0, w - 1);
        int minY = Math.Clamp((int)(muzzlePx.Y - 340f), 0, h - 1);
        int maxY = Math.Clamp((int)(muzzlePx.Y + 340f), 0, h - 1);

        float maxPxDist = 0f;
        for (int y = minY; y <= maxY; y += 2)
        {
            int row = y * w;
            for (int x = minX; x <= maxX; x += 2)
            {
                Color c = img.GetPixel(x, y);
                Color p = prePixels[row + x];
                float dLum = MathF.Abs((c.R - p.R) + (c.G - p.G) + (c.B - p.B));
                if (dLum > 0.35f)
                {
                    float d = MathF.Sqrt((x - muzzlePx.X) * (x - muzzlePx.X) + (y - muzzlePx.Y) * (y - muzzlePx.Y));
                    if (d <= 340f && d > maxPxDist)
                    {
                        maxPxDist = d;
                    }
                }
            }
        }
        return maxPxDist * metersPerPx;
    }

    private static void AnalyzeFrame(Image img, out float minLum, out float maxLum, out int nanCount, out bool isBlank, out bool isBlack)
    {
        int w = img.GetWidth();
        int h = img.GetHeight();
        minLum = float.MaxValue;
        maxLum = float.MinValue;
        nanCount = 0;
        double sum = 0.0;
        int samples = 0;
        for (int y = 0; y < h; y += 8)
        {
            for (int x = 0; x < w; x += 8)
            {
                Color c = img.GetPixel(x, y);
                if (!float.IsFinite(c.R) || !float.IsFinite(c.G) || !float.IsFinite(c.B))
                {
                    nanCount++;
                    continue;
                }
                float lum = 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B;
                if (lum < minLum) minLum = lum;
                if (lum > maxLum) maxLum = lum;
                sum += lum;
                samples++;
            }
        }
        float mean = samples > 0 ? (float)(sum / samples) : 0f;
        isBlack = maxLum < 0.015f;
        isBlank = (maxLum - minLum) < 0.004f || mean < 0.005f;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0.0;
        values.Sort();
        int mid = values.Count / 2;
        return (values.Count & 1) == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }

    private static float ReadSparkShaderDt0Constant()
    {
        try
        {
            string shaderPath = ProjectSettings.GlobalizePath("res://gpu_sparks_process.gdshader");
            if (!File.Exists(shaderPath)) return 0f;
            string src = File.ReadAllText(shaderPath);
            var m = Regex.Match(src, @"float\s+dt0\s*=\s*r3\s*\*\s*([0-9]*\.?[0-9]+)");
            if (m.Success && float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
            {
                return val;
            }
        }
        catch { }
        return 0f;
    }

    private static string ReadGitCommitShort()
    {
        try
        {
            string repoRoot = Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("res://"), ".."));
            string dotGit = Path.Combine(repoRoot, ".git");
            string gitDir = dotGit;
            if (File.Exists(dotGit))
            {
                string pointer = File.ReadAllText(dotGit).Trim();
                if (!pointer.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    return "unknown";
                }
                string rawDir = pointer["gitdir:".Length..].Trim();
                gitDir = Path.IsPathRooted(rawDir) ? rawDir : Path.GetFullPath(Path.Combine(repoRoot, rawDir));
            }
            string headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath))
            {
                return "unknown";
            }
            string head = File.ReadAllText(headPath).Trim();
            if (head.StartsWith("ref:", StringComparison.Ordinal))
            {
                string refRel = head["ref:".Length..].Trim();
                string commonDir = gitDir;
                string commonDirPath = Path.Combine(gitDir, "commondir");
                if (File.Exists(commonDirPath))
                {
                    string rawCommon = File.ReadAllText(commonDirPath).Trim();
                    commonDir = Path.IsPathRooted(rawCommon) ? rawCommon : Path.GetFullPath(Path.Combine(gitDir, rawCommon));
                }
                string looseRef = Path.Combine(gitDir, refRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(looseRef))
                {
                    looseRef = Path.Combine(commonDir, refRel.Replace('/', Path.DirectorySeparatorChar));
                }
                if (File.Exists(looseRef))
                {
                    string sha = File.ReadAllText(looseRef).Trim();
                    return sha.Length >= 7 ? sha[..7] : sha;
                }
                string packedRefs = Path.Combine(commonDir, "packed-refs");
                if (File.Exists(packedRefs))
                {
                    foreach (string line in File.ReadLines(packedRefs))
                    {
                        if (line.Length == 0 || line[0] == '#' || line[0] == '^') continue;
                        int sp = line.IndexOf(' ');
                        if (sp >= 7 && string.Equals(line[(sp + 1)..].Trim(), refRel, StringComparison.Ordinal))
                        {
                            return line[..7];
                        }
                    }
                }
                return "unknown";
            }
            return head.Length >= 7 ? head[..7] : head;
        }
        catch
        {
            return "unknown";
        }
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            string key = a[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                map[key] = args[i + 1];
                i++;
            }
            else
            {
                map[key] = "true";
            }
        }
        return map;
    }
}
