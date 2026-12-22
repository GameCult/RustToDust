using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public enum ContenderLifecycle : byte
    {
        Deploying = 0,
        Active = 1,
        WaitingForRespawnWave = 2,
        Eliminated = 3
    }

    public enum OrbitalPodKind : byte
    {
        Contender = 0,
        Chassis = 1,
        Module = 2
    }

    public enum OrbitalPodPhase : byte
    {
        Freefall = 0,
        RetroBurn = 1,
        Popped = 2
    }

    public readonly record struct DropSurfaceSample(
        float SurfaceY,
        Vector3 Normal,
        bool IsBuildingRoof,
        bool IsFlatRoofValid,
        bool IsInsideBuildingFootprint,
        bool IsInsideSolidBuilding = false,
        float BuildingTopY = float.NegativeInfinity);

    public delegate DropSurfaceSample DropSurfaceQuery(float x, float z, float footRadius, float referenceMaxY);

    public delegate (float X, float Z) DropClearPointQuery(float x, float z, float pad);

    public readonly record struct DropPodLifecycleEvent(
        long EventId,
        DropPodEventKind Kind,
        int WaveIndex,
        int PodId,
        OrbitalPodKind PodKind,
        int ContenderId,
        float X,
        float Y,
        float Z,
        float VelX,
        float VelY,
        float VelZ,
        Vector3 SurfaceNormal,
        string? ChassisId,
        string? ModuleId,
        int DropId,
        bool RespawnsClosed,
        int GearCount,
        int RespawnCount,
        FieldRepairKind RepairKind = FieldRepairKind.None,
        bool IsContested = false);

    public readonly record struct DropWaveState(
        int CurrentWaveIndex,
        int NextWaveIndex,
        float? NextWaveAtSec,
        bool RespawnCutoffReached,
        int ActivePodCount,
        int WaitingRespawnCount);

    public static class DropWaveConfig
    {
        public static readonly float[] WaveTimes = { 0f, 85f, 165f, 245f };
        public const int MaxRespawnWave = 2;
        public const float SionCutoffRadius = 580f;
        public const float DesertCutoffRadius = 260f;
        public const float Gravity = 20.0f;

        public static float GetCutoffRadius(ArenaMapKind mapKind) =>
            mapKind == ArenaMapKind.Sion ? SionCutoffRadius : DesertCutoffRadius;
    }

    public readonly record struct OrbitalPodPreset(
        float StartAltAgl,
        float InitialVelY,
        float TerminalSpeed,
        float NominalRetroAccel,
        float TargetTouchdownSpeed,
        float SteerAccel,
        float FreefallHorizDrag,
        float BurnHorizDrag,
        float PodFootRadius,
        float SafetyMarginM)
    {
        public static OrbitalPodPreset GetContender(ArenaMapKind mapKind) => new(
            StartAltAgl: mapKind == ArenaMapKind.Sion ? 1080.0f : 560.0f,
            InitialVelY: -36.0f,
            TerminalSpeed: 82.0f,
            NominalRetroAccel: 160.0f,
            TargetTouchdownSpeed: 2.1f,
            SteerAccel: 135.0f,
            FreefallHorizDrag: 3.0f,
            BurnHorizDrag: 4.5f,
            PodFootRadius: 1.65f,
            SafetyMarginM: 4.0f);

        public static OrbitalPodPreset GetGear(ArenaMapKind mapKind) => new(
            StartAltAgl: mapKind == ArenaMapKind.Sion ? 910.0f : 380.0f,
            InitialVelY: -54.0f,
            TerminalSpeed: 90.0f,
            NominalRetroAccel: 175.0f,
            TargetTouchdownSpeed: 2.1f,
            SteerAccel: 0.0f,
            FreefallHorizDrag: 0.95f,
            BurnHorizDrag: 4.5f,
            PodFootRadius: 1.1f,
            SafetyMarginM: 3.5f);

        public static float GetStartAltAgl(OrbitalPodKind kind, ArenaMapKind mapKind) =>
            kind == OrbitalPodKind.Contender ? GetContender(mapKind).StartAltAgl : GetGear(mapKind).StartAltAgl;
    }

    public sealed class OrbitalPod
    {
        public int PodId { get; set; }
        public OrbitalPodKind PodKind { get; set; }
        public ArenaMapKind MapKind { get; set; } = ArenaMapKind.Desert;
        public OrbitalPodPhase Phase { get; set; } = OrbitalPodPhase.Freefall;
        public int WaveIndex { get; set; }
        public int ContenderId { get; set; } = -1;
        public ChassisSpec? Chassis { get; set; }
        public ModuleSpec? Module { get; set; }
        public FieldRepairKind RepairKind { get; set; }
        public bool IsContested { get; set; }
        public bool IsSalvagedWreck { get; set; }
        public bool AllowFlatRoofLanding { get; set; }

        public float TargetX { get; set; }
        public float TargetZ { get; set; }

        // Y is the pod base (bottom) world Y (minY == 0 in GLB).
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float PrevX { get; set; }
        public float PrevY { get; set; }
        public float PrevZ { get; set; }

        public float VelX { get; set; }
        public float VelY { get; set; }
        public float VelZ { get; set; }
        public float Yaw { get; set; }

        public float CurrRotX { get; set; }
        public float CurrRotY { get; set; }
        public float CurrRotZ { get; set; }
        public float CurrRotW { get; set; } = 1f;
        public float PrevRotX { get; set; }
        public float PrevRotY { get; set; }
        public float PrevRotZ { get; set; }
        public float PrevRotW { get; set; } = 1f;

        public float SteerForwardCmd { get; set; }
        public float SteerRightCmd { get; set; }
        public float LookForwardX { get; set; }
        public float LookForwardZ { get; set; } = 1f;

        public float LaunchTime { get; set; }
        public float FlightTime { get; set; }
        public float BurnElapsed { get; set; }
        public float HeatGlow { get; set; }
        public float Scorch { get; set; }
        public float LastAgl { get; set; }

        public Vector3 TouchdownNormal { get; set; } = Vector3.UnitY;
        public float TouchdownSpeed { get; set; }
        public bool TouchdownOnRoof { get; set; }
        public int GroundDropId { get; set; }

        public void SnapPreviousPose()
        {
            PrevX = X;
            PrevY = Y;
            PrevZ = Z;
            PrevRotX = CurrRotX;
            PrevRotY = CurrRotY;
            PrevRotZ = CurrRotZ;
            PrevRotW = CurrRotW;
        }
    }

    public static class OrbitalDropKinematics
    {
        public const float MaxContenderHorizontalSpeedMps = 45.0f;
        private const float MaxRetroAccel = 380f;
        private const float HighAltitudeOpenAirAglM = 140.0f;
        private const float WallObstacleClearanceM = 1.5f;

        private static float GetBuildingObstacleTopY(in DropSurfaceSample sample) =>
            MathF.Max(sample.BuildingTopY, sample.SurfaceY);

        private static bool IsWithinBuildingObstacleBand(
            float minStepY,
            in DropSurfaceSample sample,
            float clearance = WallObstacleClearanceM)
        {
            float obstacleTopY = GetBuildingObstacleTopY(in sample);
            return !float.IsFinite(obstacleTopY) || minStepY <= obstacleTopY + clearance;
        }

        public static OrbitalPodPreset GetPreset(OrbitalPodKind kind, ArenaMapKind mapKind) =>
            kind == OrbitalPodKind.Contender ? OrbitalPodPreset.GetContender(mapKind) : OrbitalPodPreset.GetGear(mapKind);

        private static (float VxNext, float VzNext) ComputeFreefallSteerVelocity(
            OrbitalPod pod,
            in OrbitalPodPreset preset,
            float dt)
        {
            if (preset.SteerAccel <= 0f)
            {
                return (pod.VelX, pod.VelZ);
            }

            Vector2 fwd = new(pod.LookForwardX, pod.LookForwardZ);
            if (fwd.LengthSquared() < 1e-4f)
            {
                fwd = new Vector2(MathF.Sin(pod.Yaw), MathF.Cos(pod.Yaw));
            }
            else
            {
                fwd = Vector2.Normalize(fwd);
            }
            Vector2 right = new(-fwd.Y, fwd.X);
            Vector2 wish = fwd * pod.SteerForwardCmd + right * pod.SteerRightCmd;
            float wishLen = wish.Length();
            if (wishLen > 1f)
            {
                wish /= wishLen;
            }

            float vxNext = pod.VelX + (wish.X * preset.SteerAccel - pod.VelX * preset.FreefallHorizDrag) * dt;
            float vzNext = pod.VelZ + (wish.Y * preset.SteerAccel - pod.VelZ * preset.FreefallHorizDrag) * dt;
            if (pod.PodKind == OrbitalPodKind.Contender)
            {
                (vxNext, vzNext) = ClampHorizontalSpeed(vxNext, vzNext, MaxContenderHorizontalSpeedMps);
            }
            return (vxNext, vzNext);
        }

        internal static (float Vx, float Vz) ClampHorizontalSpeed(float vx, float vz, float maxSpeed)
        {
            float speedSq = vx * vx + vz * vz;
            if (speedSq <= maxSpeed * maxSpeed || speedSq <= 1e-8f)
            {
                return (vx, vz);
            }
            float scale = maxSpeed / MathF.Sqrt(speedSq);
            return (vx * scale, vz * scale);
        }

        public static bool StepPod(
            OrbitalPod pod,
            float dt,
            TerrainField terrain,
            DropSurfaceQuery surfaceQuery,
            DropClearPointQuery findClearPoint,
            out bool retroBurnStarted,
            out DropSurfaceSample touchdownSample)
        {
            retroBurnStarted = false;
            touchdownSample = default;

            if (pod.Phase == OrbitalPodPhase.Popped)
            {
                return false;
            }

            var preset = GetPreset(pod.PodKind, pod.MapKind);
            float maxBound = MathF.Max(16f, terrain.MapHalfExtent - 10f);
            float g = DropWaveConfig.Gravity;
            float aNetNom = MathF.Max(10f, preset.NominalRetroAccel - g);
            float aMax = MathF.Max(aNetNom, MaxRetroAccel - g);
            float vTouch = preset.TargetTouchdownSpeed;

            pod.FlightTime += dt;

            float terrainNow = terrain.SampleHeight(pod.X, pod.Z);
            float kAirFreefall = g / (preset.TerminalSpeed * preset.TerminalSpeed);
            float ayFreefall = -g - kAirFreefall * pod.VelY * MathF.Abs(pod.VelY);
            float vyFreefall = pod.VelY + ayFreefall * dt;
            float minStepYFreefall = MathF.Min(pod.Y, pod.Y + vyFreefall * dt);

            // High-altitude open-air fast-path: > 140m AGL clears all Sion buildings/valleys (~85m max roof delta)
            // with zero Box3D tile residency loads, zero roof raycasts, and zero phantom lateral walls.
            // Restricted to dt <= 0.1f and post-step altitude > 140m AGL so oversized test steps cannot tunnel past.
            if (pod.Phase == OrbitalPodPhase.Freefall &&
                dt <= 0.1f &&
                (minStepYFreefall - terrainNow) > HighAltitudeOpenAirAglM)
            {
                var (vxHigh, vzHigh) = ComputeFreefallSteerVelocity(pod, preset, dt);
                float xHigh = Math.Clamp(pod.X + vxHigh * dt, -maxBound, maxBound);
                float zHigh = Math.Clamp(pod.Z + vzHigh * dt, -maxBound, maxBound);
                float vyHigh = vyFreefall;
                float speedFracHigh = Math.Clamp(MathF.Abs(vyHigh) / preset.TerminalSpeed, 0f, 1f);
                pod.HeatGlow = MathF.Max(pod.HeatGlow * 0.96f, speedFracHigh * 0.85f);
                pod.Scorch = MathF.Min(0.45f, pod.Scorch + speedFracHigh * 0.08f * dt);

                float yHigh = pod.Y + vyHigh * dt;
                float tiltXHigh = Math.Clamp(vzHigh * 0.008f, -0.22f, 0.22f);
                float tiltZHigh = Math.Clamp(-vxHigh * 0.008f, -0.22f, 0.22f);
                Quaternion qHigh = Quaternion.CreateFromYawPitchRoll(pod.Yaw, tiltXHigh, tiltZHigh);
                pod.CurrRotX = qHigh.X;
                pod.CurrRotY = qHigh.Y;
                pod.CurrRotZ = qHigh.Z;
                pod.CurrRotW = qHigh.W;

                pod.X = xHigh;
                pod.Z = zHigh;
                pod.Y = yHigh;
                pod.VelX = vxHigh;
                pod.VelZ = vzHigh;
                pod.VelY = vyHigh;
                pod.LastAgl = MathF.Max(0f, pod.Y - terrain.SampleHeight(xHigh, zHigh));
                return false;
            }

            // 1. Surface & slope query
            DropSurfaceSample sampleNow = surfaceQuery(pod.X, pod.Z, preset.PodFootRadius, pod.Y + 1.0f);
            float surfaceNow = sampleNow.IsBuildingRoof
                ? MathF.Max(terrainNow, sampleNow.SurfaceY)
                : terrainNow;

            float hAgl = pod.Y - surfaceNow;
            pod.LastAgl = MathF.Max(0f, hAgl);

            float vyDown = MathF.Max(0f, -pod.VelY);
            float hStop = vyDown > vTouch ? (vyDown * vyDown - vTouch * vTouch) / (2f * aMax) : 0f;
            float wallClearance = WallObstacleClearanceM + MathF.Min(5.5f, hStop);
            float vyLowerBound = pod.Phase == OrbitalPodPhase.Freefall ? vyFreefall : pod.VelY - g * dt;
            float minStepY = MathF.Min(pod.Y, pod.Y + vyLowerBound * dt);

            // 2. Horizontal steering & building wall/roof safety (computed first so surfaceRiseRate sees horizontal motion)
            float vxNext = pod.VelX;
            float vzNext = pod.VelZ;

            if (pod.Phase == OrbitalPodPhase.Freefall && preset.SteerAccel > 0f)
            {
                (vxNext, vzNext) = ComputeFreefallSteerVelocity(pod, preset, dt);
            }
            else
            {
                vxNext += (-pod.VelX * preset.BurnHorizDrag) * dt;
                vzNext += (-pod.VelZ * preset.BurnHorizDrag) * dt;
            }

            // Roof / building deflection:
            // - Over an invalid roof: start early (< 55m AGL / < 85m terrain) so gear/pods clear roofs before retro-burn.
            // - Inside a non-roof wall collar: ONLY push out when pod's vertical span [minStepY, pod.Y] enters the
            //   building obstacle band (<= obstacleTopY + WallObstacleClearanceM) so flying 10m above a collar never rebounds.
            bool overInvalidRoof =
                sampleNow.IsBuildingRoof &&
                !(pod.AllowFlatRoofLanding && sampleNow.IsFlatRoofValid);
            bool insideWallCollarInBand =
                sampleNow.IsInsideBuildingFootprint &&
                !sampleNow.IsBuildingRoof &&
                (sampleNow.IsInsideSolidBuilding || IsWithinBuildingObstacleBand(minStepY, in sampleNow, wallClearance));
            if (insideWallCollarInBand ||
                ((hAgl < 55f || (pod.Y - terrainNow) < 85f) && overInvalidRoof))
            {
                var (clearX, clearZ) = findClearPoint(pod.X, pod.Z, preset.PodFootRadius + 1.5f);
                float dx = clearX - pod.X;
                float dz = clearZ - pod.Z;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist > 0.1f)
                {
                    float maxPull = hAgl < 4f ? 14f : 28f;
                    float pullSpeed = Math.Clamp(dist * 3.5f, 10f, maxPull);
                    vxNext = (dx / dist) * pullSpeed;
                    vzNext = (dz / dist) * pullSpeed;
                }
            }

            if (pod.PodKind == OrbitalPodKind.Contender)
            {
                (vxNext, vzNext) = ClampHorizontalSpeed(vxNext, vzNext, MaxContenderHorizontalSpeedMps);
            }

            float targetX = Math.Clamp(pod.X + vxNext * dt, -maxBound, maxBound);
            float targetZ = Math.Clamp(pod.Z + vzNext * dt, -maxBound, maxBound);
            float candDx = targetX - pod.X;
            float candDz = targetZ - pod.Z;
            float candDist = MathF.Sqrt(candDx * candDx + candDz * candDz);
            int subSteps = Math.Clamp((int)MathF.Ceiling(candDist / 0.75f), 1, 4);

            // Lateral Building Wall & Stepped-Roof Guard: swept <= 0.75m horizontal sub-steps reject/slide before wall entry
            float curX = pod.X;
            float curZ = pod.Z;
            DropSurfaceSample curSample = sampleNow;
            float curSurfaceY = surfaceNow;
            float subDt = dt / subSteps;

            for (int s = 0; s < subSteps; s++)
            {
                float stepX = Math.Clamp(curX + vxNext * subDt, -maxBound, maxBound);
                float stepZ = Math.Clamp(curZ + vzNext * subDt, -maxBound, maxBound);
                DropSurfaceSample stepSample = surfaceQuery(stepX, stepZ, preset.PodFootRadius, pod.Y + 1.0f);
                if (IsBlockedHorizontalMove(pod, curSample, stepSample, curSurfaceY, minStepY, wallClearance, hStop))
                {
                    DropSurfaceSample slideX = surfaceQuery(stepX, curZ, preset.PodFootRadius, pod.Y + 1.0f);
                    DropSurfaceSample slideZ = surfaceQuery(curX, stepZ, preset.PodFootRadius, pod.Y + 1.0f);
                    if (!IsBlockedHorizontalMove(pod, curSample, slideX, curSurfaceY, minStepY, wallClearance, hStop))
                    {
                        curX = stepX;
                        vzNext = 0f;
                        curSample = slideX;
                    }
                    else if (!IsBlockedHorizontalMove(pod, curSample, slideZ, curSurfaceY, minStepY, wallClearance, hStop))
                    {
                        curZ = stepZ;
                        vxNext = 0f;
                        curSample = slideZ;
                    }
                    else
                    {
                        vxNext = 0f;
                        vzNext = 0f;
                        break;
                    }
                }
                else
                {
                    curX = stepX;
                    curZ = stepZ;
                    curSample = stepSample;
                }

                float subTerrain = terrain.SampleHeight(curX, curZ);
                curSurfaceY = curSample.IsBuildingRoof
                    ? MathF.Max(subTerrain, curSample.SurfaceY)
                    : subTerrain;
            }

            float xCand = curX;
            float zCand = curZ;
            DropSurfaceSample sampleNext = curSample;

            float terrainNext = terrain.SampleHeight(xCand, zCand);
            float surfaceNext = sampleNext.IsBuildingRoof
                ? MathF.Max(terrainNext, sampleNext.SurfaceY)
                : terrainNext;

            float terrainAhead = MathF.Max(
                terrainNext,
                terrain.SampleHeight(xCand + vxNext * 0.28f, zCand + vzNext * 0.28f));
            float surfaceAhead = terrainAhead;
            if (pod.AllowFlatRoofLanding && (vxNext * vxNext + vzNext * vzNext) > 0.25f)
            {
                DropSurfaceSample aheadSample = surfaceQuery(
                    xCand + vxNext * 0.28f,
                    zCand + vzNext * 0.28f,
                    preset.PodFootRadius,
                    pod.Y + 1.0f);
                if (aheadSample.IsBuildingRoof && aheadSample.IsFlatRoofValid && aheadSample.SurfaceY <= pod.Y - (hStop + 1.5f))
                {
                    surfaceAhead = MathF.Max(surfaceAhead, aheadSample.SurfaceY);
                }
            }
            float hEff = pod.Y - MathF.Max(surfaceNext, surfaceAhead);

            // 3. Closing speed & burn trigger (continuous terrain/same-roof slope so vertical building edges never spike vClose)
            float vDown = MathF.Max(0f, -pod.VelY);
            float surfSlopeRise = (sampleNow.IsBuildingRoof && sampleNext.IsBuildingRoof && MathF.Abs(surfaceNext - surfaceNow) <= 1.0f)
                ? MathF.Max(0f, (surfaceNext - surfaceNow) / dt)
                : 0f;
            float horizSpeed = MathF.Sqrt(pod.VelX * pod.VelX + pod.VelZ * pod.VelZ);
            float maxPhysicalRise = MathF.Min(32f, MathF.Max(4.0f, horizSpeed * 1.15f));
            float slopeRiseRate = MathF.Min(maxPhysicalRise, MathF.Max(MathF.Max(0f, (terrainNext - terrainNow) / dt), surfSlopeRise));
            float vClose = vDown + slopeRiseRate;
            float hBurn = MathF.Max(
                8.0f,
                MathF.Max(0f, vClose * vClose - vTouch * vTouch) / (2f * aNetNom) + preset.SafetyMarginM);

            if (pod.Phase == OrbitalPodPhase.Freefall && hEff <= hBurn)
            {
                pod.Phase = OrbitalPodPhase.RetroBurn;
                retroBurnStarted = true;
            }

            // 4. Vertical dynamics (exact closed-form hover-slam)
            float vyNext;
            if (pod.Phase == OrbitalPodPhase.Freefall)
            {
                float kAir = g / (preset.TerminalSpeed * preset.TerminalSpeed);
                // VelY < 0 while falling, so -kAir * VelY * |VelY| > 0 (upward drag resisting fall)
                float ay = -g - kAir * pod.VelY * MathF.Abs(pod.VelY);
                vyNext = pod.VelY + ay * dt;
                float speedFrac = Math.Clamp(MathF.Abs(vyNext) / preset.TerminalSpeed, 0f, 1f);
                pod.HeatGlow = MathF.Max(pod.HeatGlow * 0.96f, speedFrac * 0.85f);
                pod.Scorch = MathF.Min(0.45f, pod.Scorch + speedFrac * 0.08f * dt);
            }
            else
            {
                pod.BurnElapsed += dt;
                float dRem = MathF.Max(0.05f, pod.Y - surfaceNext);
                float aNetReq = (vClose * vClose - vTouch * vTouch) / (2f * dRem);

                float aNet;
                if (vClose <= vTouch)
                {
                    aNet = dRem > 3.5f ? -g * 0.6f : 0f;
                }
                else
                {
                    aNet = Math.Clamp(aNetReq, 0f, 380f);
                }

                vyNext = pod.VelY + aNet * dt;
                if (dRem < 12f && vyNext > -vTouch)
                {
                    vyNext = -vTouch;
                }

                pod.HeatGlow = 1.0f;
                pod.Scorch = MathF.Min(0.75f, pod.Scorch + 0.45f * dt);
            }

            float yCand = pod.Y + vyNext * dt;

            // Tilt pod subtly into horizontal motion during freefall, snap upright in retro-burn
            float tiltX = pod.Phase == OrbitalPodPhase.Freefall ? Math.Clamp(vzNext * 0.008f, -0.22f, 0.22f) : 0f;
            float tiltZ = pod.Phase == OrbitalPodPhase.Freefall ? Math.Clamp(-vxNext * 0.008f, -0.22f, 0.22f) : 0f;
            Quaternion qPod = Quaternion.CreateFromYawPitchRoll(pod.Yaw, tiltX, tiltZ);
            pod.CurrRotX = qPod.X;
            pod.CurrRotY = qPod.Y;
            pod.CurrRotZ = qPod.Z;
            pod.CurrRotW = qPod.W;

            pod.X = xCand;
            pod.Z = zCand;
            pod.VelX = vxNext;
            pod.VelZ = vzNext;

            if (yCand <= surfaceNext)
            {
                // Guarantee 0 building-interior / invalid-roof touchdowns
                bool touchInvalidBuilding =
                    sampleNext.IsInsideSolidBuilding ||
                    (sampleNext.IsBuildingRoof && !(pod.AllowFlatRoofLanding && sampleNext.IsFlatRoofValid));
                if (touchInvalidBuilding)
                {
                    var (clearX, clearZ) = findClearPoint(pod.X, pod.Z, preset.PodFootRadius + 1.5f);
                    pod.X = Math.Clamp(clearX, -maxBound, maxBound);
                    pod.Z = Math.Clamp(clearZ, -maxBound, maxBound);
                    sampleNext = surfaceQuery(pod.X, pod.Z, preset.PodFootRadius, pod.Y + 60f);
                    terrainNext = terrain.SampleHeight(pod.X, pod.Z);
                    if (!sampleNext.IsBuildingRoof && !sampleNext.IsInsideSolidBuilding)
                    {
                        surfaceNext = terrainNext;
                    }
                    else if (pod.AllowFlatRoofLanding && sampleNext.IsFlatRoofValid)
                    {
                        surfaceNext = MathF.Max(terrainNext, sampleNext.SurfaceY);
                    }
                    else
                    {
                        surfaceNext = terrainNext;
                        sampleNext = new DropSurfaceSample(
                            terrainNext,
                            ToNormalVec(terrain.SampleNormal(pod.X, pod.Z)),
                            IsBuildingRoof: false,
                            IsFlatRoofValid: false,
                            IsInsideBuildingFootprint: false,
                            IsInsideSolidBuilding: false);
                    }
                }

                pod.Y = surfaceNext;
                pod.VelY = vyNext;
                pod.TouchdownSpeed = MathF.Abs(vyNext);
                pod.TouchdownNormal = sampleNext.Normal.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(sampleNext.Normal)
                    : Vector3.UnitY;
                pod.TouchdownOnRoof = sampleNext.IsBuildingRoof && pod.AllowFlatRoofLanding && sampleNext.IsFlatRoofValid;
                pod.Phase = OrbitalPodPhase.Popped;
                pod.LastAgl = 0f;

                Quaternion qTouch = Quaternion.CreateFromYawPitchRoll(pod.Yaw, 0f, 0f);
                pod.CurrRotX = qTouch.X;
                pod.CurrRotY = qTouch.Y;
                pod.CurrRotZ = qTouch.Z;
                pod.CurrRotW = qTouch.W;

                touchdownSample = sampleNext with { SurfaceY = surfaceNext };
                return true;
            }

            pod.Y = yCand;
            pod.VelY = vyNext;
            pod.LastAgl = MathF.Max(0f, pod.Y - surfaceNext);
            return false;
        }

        private static bool IsBlockedHorizontalMove(
            OrbitalPod pod,
            in DropSurfaceSample sampleNow,
            in DropSurfaceSample sampleNext,
            float surfaceNow,
            float minStepY,
            float wallClearance,
            float hStop)
        {
            if (sampleNext.SurfaceY > minStepY - (hStop + 1.5f) &&
                (sampleNext.SurfaceY > surfaceNow + 0.25f || sampleNext.SurfaceY > minStepY - 0.5f))
            {
                return true;
            }

            bool nextBelowRoofTop = IsWithinBuildingObstacleBand(minStepY, in sampleNext, wallClearance);

            if (nextBelowRoofTop && !sampleNow.IsInsideSolidBuilding && sampleNext.IsInsideSolidBuilding)
            {
                return true;
            }

            if (nextBelowRoofTop &&
                !sampleNow.IsInsideBuildingFootprint &&
                sampleNext.IsInsideBuildingFootprint &&
                !sampleNext.IsBuildingRoof)
            {
                return true;
            }

            bool lowOverNextRoof = pod.Phase == OrbitalPodPhase.RetroBurn || minStepY - sampleNext.SurfaceY < hStop + 6.0f;

            if (lowOverNextRoof &&
                !pod.AllowFlatRoofLanding &&
                sampleNext.IsBuildingRoof &&
                !sampleNow.IsBuildingRoof)
            {
                return true;
            }

            if (pod.AllowFlatRoofLanding &&
                sampleNext.IsBuildingRoof &&
                !sampleNext.IsFlatRoofValid &&
                !sampleNow.IsBuildingRoof &&
                (pod.Phase == OrbitalPodPhase.RetroBurn || minStepY - sampleNext.SurfaceY < 8f))
            {
                return true;
            }

            return false;
        }

        private static Vector3 ToNormalVec((float Nx, float Ny, float Nz) n)
        {
            var v = new Vector3(n.Nx, n.Ny, n.Nz);
            return v.LengthSquared() > 1e-4f ? Vector3.Normalize(v) : Vector3.UnitY;
        }
    }

    public sealed class OrbitalDropSystem
    {
        private readonly MatchState _state;
        private readonly List<OrbitalPod> _activePods = new();
        private readonly List<OrbitalPod> _replicatedPods = new();
        private int _nextPodId = 1;
        private long _nextPodEventId = 1;
        private int _currentWaveIndex;
        private int _nextWaveIndex;
        private bool _respawnCutoffReached;
        private bool _wave0Started;

        public OrbitalDropSystem(MatchState state)
        {
            _state = state;
        }

        public IReadOnlyList<OrbitalPod> ActivePods => _activePods;
        public int CurrentWaveIndex => _currentWaveIndex;
        public int NextWaveIndex => _nextWaveIndex;
        public bool RespawnCutoffReached => _respawnCutoffReached;
        public float? NextWaveAtSec =>
            _nextWaveIndex < DropWaveConfig.WaveTimes.Length
                ? DropWaveConfig.WaveTimes[_nextWaveIndex]
                : null;

        public DropWaveState WaveState
        {
            get
            {
                int waiting = 0;
                for (int i = 0; i < _state.Contenders.Count; i++)
                {
                    if (_state.Contenders[i].WaitingForRespawn) waiting++;
                }
                return new DropWaveState(
                    _currentWaveIndex,
                    _nextWaveIndex,
                    NextWaveAtSec,
                    _respawnCutoffReached,
                    _activePods.Count,
                    waiting);
            }
        }

        public long AllocatePodEventId() => _nextPodEventId++;

        public void MarkWave0CompletedImmediately()
        {
            _wave0Started = true;
            _currentWaveIndex = 0;
            _nextWaveIndex = 1;
            _respawnCutoffReached = false;
            _activePods.Clear();
        }

        public void BeginWave0(
            IReadOnlyList<(int ContenderId, float X, float Z, float Yaw)> contenderTargets,
            IReadOnlyList<GearDropTarget> gearTargets,
            DropSurfaceQuery? surfaceQuery = null)
        {
            _wave0Started = true;
            _currentWaveIndex = 0;
            _nextWaveIndex = 1;
            _respawnCutoffReached = false;
            _activePods.Clear();

            surfaceQuery ??= _state.DefaultDropSurfaceQuery;

            EmitLifecycleEvent(
                DropPodEventKind.WaveAnnounced,
                waveIndex: 0,
                podId: 0,
                podKind: OrbitalPodKind.Contender,
                contenderId: -1,
                x: 0f, y: 0f, z: 0f,
                velX: 0f, velY: 0f, velZ: 0f,
                normal: Vector3.UnitY,
                chassisId: null,
                moduleId: null,
                dropId: 0,
                respawnsClosed: false,
                gearCount: gearTargets.Count,
                respawnCount: contenderTargets.Count);

            _state.Broadcast.EmitDropWave(_state.Time, 0, gearTargets.Count, contenderTargets.Count, false);

            for (int i = 0; i < gearTargets.Count; i++)
            {
                var g = gearTargets[i];
                LaunchGearPod(waveIndex: 0, g.X, g.Z, g.Chassis, g.Module, surfaceQuery, g.RepairKind, g.IsContested, g.IsSalvagedWreck);
            }

            for (int i = 0; i < contenderTargets.Count; i++)
            {
                var t = contenderTargets[i];
                if (t.ContenderId < 0 || t.ContenderId >= _state.Contenders.Count) continue;
                var c = _state.Contenders[t.ContenderId];
                LaunchContenderPod(c, waveIndex: 0, t.X, t.Z, t.Yaw, surfaceQuery, isRespawn: false);
            }
        }

        public OrbitalPod LaunchContenderPod(
            ContenderState c,
            int waveIndex,
            float targetX,
            float targetZ,
            float yaw,
            DropSurfaceQuery surfaceQuery,
            bool isRespawn)
        {
            CancelContenderPod(c.Id);

            var preset = OrbitalPodPreset.GetContender(_state.MapKind);
            float groundY = ResolveGroundSurfaceY(targetX, targetZ, preset.PodFootRadius, surfaceQuery);
            float stagger;
            if (_state.SquadSize > 1)
            {
                (_, _, stagger) = MatchState.GetSquadFormationOffset(_state.GetSquadMemberRank(c.Id));
            }
            else
            {
                stagger = ((c.Id % 3) - 1) * 6f;
            }
            float startY = groundY + preset.StartAltAgl + stagger;

            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            var pod = new OrbitalPod
            {
                PodId = _nextPodId++,
                PodKind = OrbitalPodKind.Contender,
                MapKind = _state.MapKind,
                Phase = OrbitalPodPhase.Freefall,
                WaveIndex = waveIndex,
                ContenderId = c.Id,
                Chassis = c.Grid.Spec,
                AllowFlatRoofLanding = c.IsHuman && _state.MapKind == ArenaMapKind.Sion,
                TargetX = targetX,
                TargetZ = targetZ,
                X = targetX,
                Y = startY,
                Z = targetZ,
                VelX = 0f,
                VelY = preset.InitialVelY,
                VelZ = 0f,
                Yaw = yaw,
                CurrRotX = q.X,
                CurrRotY = q.Y,
                CurrRotZ = q.Z,
                CurrRotW = q.W,
                LookForwardX = MathF.Sin(yaw),
                LookForwardZ = MathF.Cos(yaw),
                LaunchTime = _state.Time,
                LastAgl = startY - groundY
            };
            pod.SnapPreviousPose();
            _activePods.Add(pod);

            c.Lifecycle = ContenderLifecycle.Deploying;
            c.ActivePodId = pod.PodId;
            c.HasTouchdownPose = false;
            c.TouchdownOnRoof = false;
            c.X = pod.X;
            c.Y = pod.Y + c.Grid.Spec.HalfHeight;
            c.Z = pod.Z;
            c.Yaw = yaw;
            c.CurrRotX = q.X;
            c.CurrRotY = q.Y;
            c.CurrRotZ = q.Z;
            c.CurrRotW = q.W;
            c.VelX = pod.VelX;
            c.VelY = pod.VelY;
            c.VelZ = pod.VelZ;
            c.Speed = 0f;
            c.FireCmd = false;
            c.ThrottleCmd = 0f;
            c.SteerCmd = 0f;
            c.SnapPreviousPose();
            c.ResetAimTracker(yaw);

            EmitLifecycleEvent(
                DropPodEventKind.PodLaunched,
                waveIndex,
                pod.PodId,
                OrbitalPodKind.Contender,
                c.Id,
                pod.X, pod.Y, pod.Z,
                pod.VelX, pod.VelY, pod.VelZ,
                Vector3.UnitY,
                c.Grid.Spec.Id,
                null,
                dropId: 0,
                _respawnCutoffReached,
                gearCount: 0,
                respawnCount: isRespawn ? 1 : 0);

            return pod;
        }

        public OrbitalPod LaunchGearPod(
            int waveIndex,
            float targetX,
            float targetZ,
            ChassisSpec? chassis,
            ModuleSpec? module,
            DropSurfaceQuery surfaceQuery,
            FieldRepairKind repairKind = FieldRepairKind.None,
            bool isContested = false,
            bool isSalvagedWreck = false)
        {
            var preset = OrbitalPodPreset.GetGear(_state.MapKind);
            float groundY = ResolveGroundSurfaceY(targetX, targetZ, preset.PodFootRadius, surfaceQuery);
            float startAltAgl = preset.StartAltAgl;
            if (waveIndex == 0)
            {
                var contenderPreset = OrbitalPodPreset.GetContender(_state.MapKind);
                float baseGap = MathF.Max(60f, contenderPreset.StartAltAgl - preset.StartAltAgl);
                float minAltAgl = MathF.Max(160f, preset.StartAltAgl - baseGap);
                float maxAltAgl = MathF.Max(minAltAgl, preset.StartAltAgl);
                // Deterministic golden-ratio Weyl stratification across [minAltAgl, maxAltAgl]
                // so hulls, weapons, and repairs each span the full [1x..2x] gap band evenly.
                double rawPhase = ((uint)_state.Seed * 0.3819660112501051) + (_nextPodId * 0.6180339887498949);
                float t = (float)(rawPhase - Math.Floor(rawPhase));
                startAltAgl = minAltAgl + (maxAltAgl - minAltAgl) * t;
            }
            float startY = groundY + startAltAgl;
            float yaw = (float)((_nextPodId * 1.17f) % MathF.Tau);
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

            var pod = new OrbitalPod
            {
                PodId = _nextPodId++,
                PodKind = chassis is not null ? OrbitalPodKind.Chassis : OrbitalPodKind.Module,
                MapKind = _state.MapKind,
                Phase = OrbitalPodPhase.Freefall,
                WaveIndex = waveIndex,
                ContenderId = -1,
                Chassis = chassis,
                Module = module,
                RepairKind = repairKind,
                IsContested = isContested,
                IsSalvagedWreck = isSalvagedWreck,
                AllowFlatRoofLanding = false,
                TargetX = targetX,
                TargetZ = targetZ,
                X = targetX,
                Y = startY,
                Z = targetZ,
                VelX = 0f,
                VelY = preset.InitialVelY,
                VelZ = 0f,
                Yaw = yaw,
                CurrRotX = q.X,
                CurrRotY = q.Y,
                CurrRotZ = q.Z,
                CurrRotW = q.W,
                LaunchTime = _state.Time,
                LastAgl = startY - groundY
            };
            pod.SnapPreviousPose();
            _activePods.Add(pod);

            EmitLifecycleEvent(
                DropPodEventKind.PodLaunched,
                waveIndex,
                pod.PodId,
                pod.PodKind,
                contenderId: -1,
                pod.X, pod.Y, pod.Z,
                pod.VelX, pod.VelY, pod.VelZ,
                Vector3.UnitY,
                chassis?.Id,
                module?.Id,
                dropId: 0,
                _respawnCutoffReached,
                gearCount: 0,
                respawnCount: 0,
                repairKind: repairKind,
                isContested: isContested);

            return pod;
        }

        public void CancelContenderPod(int contenderId, bool emitEvent = true)
        {
            for (int i = _activePods.Count - 1; i >= 0; i--)
            {
                var pod = _activePods[i];
                if (pod.PodKind == OrbitalPodKind.Contender && pod.ContenderId == contenderId)
                {
                    _activePods.RemoveAt(i);
                    if (emitEvent)
                    {
                        EmitLifecycleEvent(
                            DropPodEventKind.PodCancelled,
                            pod.WaveIndex,
                            pod.PodId,
                            pod.PodKind,
                            pod.ContenderId,
                            pod.X, pod.Y, pod.Z,
                            0f, 0f, 0f,
                            Vector3.UnitY,
                            pod.Chassis?.Id,
                            pod.Module?.Id,
                            dropId: 0,
                            _respawnCutoffReached,
                            gearCount: 0,
                            respawnCount: 0);
                    }
                }
            }
            if (contenderId >= 0 && contenderId < _state.Contenders.Count)
            {
                _state.Contenders[contenderId].ActivePodId = null;
            }
        }

        public void RemoveActivePodAt(int index)
        {
            if (index >= 0 && index < _activePods.Count)
            {
                _activePods.RemoveAt(index);
            }
        }

        public void DeployAllPodsImmediately(DropSurfaceQuery? surfaceQuery = null)
        {
            surfaceQuery ??= _state.DefaultDropSurfaceQuery;
            for (int i = _activePods.Count - 1; i >= 0; i--)
            {
                var pod = _activePods[i];
                pod.MapKind = _state.MapKind;
                var preset = OrbitalDropKinematics.GetPreset(pod.PodKind, pod.MapKind);
                float groundY = _state.Terrain.SampleHeight(pod.TargetX, pod.TargetZ);
                var sample = surfaceQuery(pod.TargetX, pod.TargetZ, preset.PodFootRadius, groundY + 120f);
                pod.X = pod.TargetX;
                pod.Z = pod.TargetZ;
                pod.Y = sample.SurfaceY;
                pod.VelX = 0f;
                pod.VelY = -preset.TargetTouchdownSpeed;
                pod.VelZ = 0f;
                pod.TouchdownSpeed = preset.TargetTouchdownSpeed;
                pod.TouchdownNormal = sample.Normal;
                pod.TouchdownOnRoof = false;
                pod.Phase = OrbitalPodPhase.Popped;
                HandlePodTouchdown(pod, sample, surfaceQuery, null, emitEvents: false);
                _activePods.RemoveAt(i);
            }
        }

        public void SnapshotPreviousPoses()
        {
            for (int i = 0; i < _activePods.Count; i++)
            {
                _activePods[i].SnapPreviousPose();
            }
        }

        private (float X, float Z) FindClearDropPointAvoidingSquadmates(
            ContenderState self,
            float targetX,
            float targetZ,
            float pad,
            float minSepM,
            DropSurfaceQuery surfaceQuery,
            bool allowFlatRoofLanding)
        {
            float footRadius = OrbitalPodPreset.GetContender(_state.MapKind).PodFootRadius;
            var (cx, cz) = _state.FindClearDropPoint(targetX, targetZ, pad);
            if (!IsTooCloseToSquadmate(self, cx, cz, minSepM, out _, out _))
            {
                var surf0 = surfaceQuery(cx, cz, footRadius, _state.Terrain.SampleHeight(cx, cz) + 250f);
                if (!surf0.IsInsideBuildingFootprint && !(surf0.IsBuildingRoof && !allowFlatRoofLanding))
                {
                    return (cx, cz);
                }
            }

            float baseAngle = self.Id * 2.1f;
            float[] radii = { 16f, 24f, 34f, 46f, 60f };
            for (int rIdx = 0; rIdx < radii.Length; rIdx++)
            {
                float radius = radii[rIdx];
                for (int k = 0; k < 12; k++)
                {
                    float ang = baseAngle + k * (MathF.Tau / 12f);
                    float rawX = targetX + MathF.Cos(ang) * radius;
                    float rawZ = targetZ + MathF.Sin(ang) * radius;
                    var (candX, candZ) = _state.FindClearDropPoint(rawX, rawZ, pad);
                    if (IsTooCloseToSquadmate(self, candX, candZ, minSepM, out _, out _))
                    {
                        continue;
                    }
                    var surf = surfaceQuery(candX, candZ, footRadius, _state.Terrain.SampleHeight(candX, candZ) + 250f);
                    if (surf.IsInsideBuildingFootprint || (surf.IsBuildingRoof && !allowFlatRoofLanding))
                    {
                        continue;
                    }
                    return (candX, candZ);
                }
            }

            return (cx, cz);
        }

        private bool IsTooCloseToSquadmate(
            ContenderState self,
            float x,
            float z,
            float minSepM,
            out float escapeX,
            out float escapeZ,
            float lookaheadSec = 0f)
        {
            escapeX = x;
            escapeZ = z;
            float minSepSq = minSepM * minSepM;
            bool any = false;
            int closeCount = 0;
            float sumRx = 0f;
            float sumRz = 0f;
            float singleOtherX = x;
            float singleOtherZ = z;

            void Accumulate(int otherId, float ox, float oz)
            {
                float dx = x - ox;
                float dz = z - oz;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSepSq)
                {
                    float dist = MathF.Sqrt(d2);
                    float nx = dist > 0.1f ? dx / dist : MathF.Cos((self.Id + otherId + 1) * 2.1f);
                    float nz = dist > 0.1f ? dz / dist : MathF.Sin((self.Id + otherId + 1) * 2.1f);
                    float weight = MathF.Max(1f, minSepM - dist + 2f);
                    sumRx += nx * weight;
                    sumRz += nz * weight;
                    singleOtherX = ox;
                    singleOtherZ = oz;
                    closeCount++;
                    any = true;
                }
            }

            for (int i = 0; i < _activePods.Count; i++)
            {
                var otherPod = _activePods[i];
                if (otherPod.PodKind != OrbitalPodKind.Contender || otherPod.ContenderId == self.Id) continue;
                if (!_state.AreAllies(self.Id, otherPod.ContenderId)) continue;
                Accumulate(otherPod.ContenderId, otherPod.X + otherPod.VelX * lookaheadSec, otherPod.Z + otherPod.VelZ * lookaheadSec);
            }

            for (int i = 0; i < _state.Contenders.Count; i++)
            {
                var c = _state.Contenders[i];
                if (c.Id == self.Id || !c.Alive || c.IsInDropPod) continue;
                if (!_state.AreAllies(self.Id, c.Id)) continue;
                Accumulate(c.Id, c.X, c.Z);
            }

            if (any)
            {
                float rLen = MathF.Sqrt(sumRx * sumRx + sumRz * sumRz);
                float rx = rLen > 1e-4f ? sumRx / rLen : MathF.Cos(self.Id * 2.1f);
                float rz = rLen > 1e-4f ? sumRz / rLen : MathF.Sin(self.Id * 2.1f);
                float anchorX = closeCount == 1 ? singleOtherX : x;
                float anchorZ = closeCount == 1 ? singleOtherZ : z;
                escapeX = anchorX + rx * (minSepM + 4.5f);
                escapeZ = anchorZ + rz * (minSepM + 4.5f);
            }
            return any;
        }

        public void ApplyPlayerSteerInput(ContenderState human, DropSurfaceQuery? surfaceQuery = null)
        {
            if (!human.IsInDropPod || !human.ActivePodId.HasValue)
            {
                return;
            }
            var pod = FindPodById(human.ActivePodId.Value);
            if (pod is null)
            {
                return;
            }
            pod.AllowFlatRoofLanding = human.IsHuman && _state.MapKind == ArenaMapKind.Sion;
            pod.SteerForwardCmd = MatchRules.SanitizeFiniteClamp(human.ThrottleCmd, -1f, 1f);
            pod.SteerRightCmd = MatchRules.SanitizeFiniteClamp(human.SteerCmd, -1f, 1f);

            double dx = (double)human.AimX - pod.X;
            double dz = (double)human.AimZ - pod.Z;
            double d2 = dx * dx + dz * dz;
            if (double.IsFinite(d2) && d2 > 0.25)
            {
                double inv = 1.0 / Math.Sqrt(d2);
                pod.LookForwardX = (float)(dx * inv);
                pod.LookForwardZ = (float)(dz * inv);
                pod.Yaw = MathF.Atan2(pod.LookForwardX, pod.LookForwardZ);
            }
        }

        public void Step(
            float dt,
            DropSurfaceQuery? surfaceQuery = null,
            Action<OrbitalPod, DropSurfaceSample>? onPodTouchedDown = null)
        {
            surfaceQuery ??= _state.DefaultDropSurfaceQuery;

            // 1. Check Final-Ring Cutoff against current ring radius
            CheckFinalRingCutoff();

            // 2. Launch scheduled Patron Drop Waves (1..3)
            if (_wave0Started)
            {
                while (_nextWaveIndex < DropWaveConfig.WaveTimes.Length &&
                       _state.Time >= DropWaveConfig.WaveTimes[_nextWaveIndex])
                {
                    LaunchScheduledWave(_nextWaveIndex, surfaceQuery);
                    _nextWaveIndex++;
                    if (_nextWaveIndex > DropWaveConfig.MaxRespawnWave)
                    {
                        TriggerRespawnCutoff();
                    }
                }
            }

            // 3. Step all airborne pods
            for (int i = _activePods.Count - 1; i >= 0; i--)
            {
                var pod = _activePods[i];
                DropClearPointQuery clearQuery = _state.FindClearDropPoint;
                if (pod.PodKind == OrbitalPodKind.Contender &&
                    pod.ContenderId >= 0 &&
                    pod.ContenderId < _state.Contenders.Count)
                {
                    var c = _state.Contenders[pod.ContenderId];
                    pod.AllowFlatRoofLanding = c.IsHuman && _state.MapKind == ArenaMapKind.Sion;
                    if (_state.SquadSize > 1)
                    {
                        clearQuery = (qx, qz, qpad) => FindClearDropPointAvoidingSquadmates(
                            c,
                            qx,
                            qz,
                            qpad,
                            14.5f,
                            surfaceQuery,
                            pod.AllowFlatRoofLanding);
                    }
                }

                bool touched = OrbitalDropKinematics.StepPod(
                    pod,
                    dt,
                    _state.Terrain,
                    surfaceQuery,
                    clearQuery,
                    out bool retroBurnStarted,
                    out DropSurfaceSample touchSample);

                if (retroBurnStarted)
                {
                    EmitLifecycleEvent(
                        DropPodEventKind.PodRetroBurnStart,
                        pod.WaveIndex,
                        pod.PodId,
                        pod.PodKind,
                        pod.ContenderId,
                        pod.X, pod.Y, pod.Z,
                        pod.VelX, pod.VelY, pod.VelZ,
                        Vector3.UnitY,
                        pod.Chassis?.Id,
                        pod.Module?.Id,
                        dropId: 0,
                        _respawnCutoffReached,
                        gearCount: 0,
                        respawnCount: 0,
                        repairKind: pod.RepairKind,
                        isContested: pod.IsContested);
                }

                if (pod.PodKind == OrbitalPodKind.Contender &&
                    pod.ContenderId >= 0 &&
                    pod.ContenderId < _state.Contenders.Count &&
                    !touched)
                {
                    var c = _state.Contenders[pod.ContenderId];
                    c.X = pod.X;
                    c.Y = pod.Y + c.Grid.Spec.HalfHeight;
                    c.Z = pod.Z;
                    c.Yaw = pod.Yaw;
                    c.CurrRotX = pod.CurrRotX;
                    c.CurrRotY = pod.CurrRotY;
                    c.CurrRotZ = pod.CurrRotZ;
                    c.CurrRotW = pod.CurrRotW;
                    c.VelX = pod.VelX;
                    c.VelY = pod.VelY;
                    c.VelZ = pod.VelZ;
                    c.Speed = MathF.Sqrt(pod.VelX * pod.VelX + pod.VelZ * pod.VelZ);
                }

                if (touched)
                {
                    HandlePodTouchdown(pod, touchSample, surfaceQuery, onPodTouchedDown, emitEvents: true);
                    _activePods.RemoveAt(i);
                }
            }
        }

        public bool CanAnyWaitingContenderRespawn()
        {
            if (_respawnCutoffReached || _nextWaveIndex > DropWaveConfig.MaxRespawnWave)
            {
                return false;
            }
            float cutoff = DropWaveConfig.GetCutoffRadius(_state.MapKind);
            return _state.Spectators.SafeRadius > cutoff;
        }

        public void OnContenderEliminated(ContenderState victim)
        {
            CancelContenderPod(victim.Id);
            CheckFinalRingCutoff();

            if (victim.RespawnsRemaining > 0 && CanAnyWaitingContenderRespawn())
            {
                victim.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
                _state.RecordContenderDowned(victim);
            }
            else
            {
                victim.Lifecycle = ContenderLifecycle.Eliminated;
                _state.RecordContenderEliminated(victim);
            }
        }

        public void CheckFinalRingCutoff()
        {
            if (_respawnCutoffReached)
            {
                EvictWaitingContenders();
                return;
            }

            float cutoff = DropWaveConfig.GetCutoffRadius(_state.MapKind);
            if (_state.Spectators.SafeRadius <= cutoff || _nextWaveIndex > DropWaveConfig.MaxRespawnWave)
            {
                TriggerRespawnCutoff();
            }
        }

        private void TriggerRespawnCutoff()
        {
            _respawnCutoffReached = true;
            EvictWaitingContenders();
        }

        private void EvictWaitingContenders()
        {
            List<ContenderState>? waiting = null;
            for (int i = 0; i < _state.Contenders.Count; i++)
            {
                var c = _state.Contenders[i];
                if (c.Lifecycle == ContenderLifecycle.WaitingForRespawnWave)
                {
                    waiting ??= new List<ContenderState>(_state.Contenders.Count);
                    waiting.Add(c);
                }
            }

            if (waiting is null)
            {
                return;
            }

            // Evict earliest-downed contenders first so simultaneous cutoff never rewards higher SlotId
            waiting.Sort(static (a, b) =>
            {
                int tCmp = a.LastDownedAtTime.CompareTo(b.LastDownedAtTime);
                if (tCmp != 0) return tCmp;
                int oCmp = a.LastDownedOrder.CompareTo(b.LastDownedOrder);
                return oCmp != 0 ? oCmp : a.Id.CompareTo(b.Id);
            });

            for (int i = 0; i < waiting.Count; i++)
            {
                var c = waiting[i];
                c.Lifecycle = ContenderLifecycle.Eliminated;
                _state.RecordContenderEliminated(c);
                _state.PromoteDeathRecapToFinalElimination(c);
            }
        }

        private void LaunchScheduledWave(int waveIndex, DropSurfaceQuery surfaceQuery)
        {
            _currentWaveIndex = waveIndex;
            var gearSpecs = BuildEscalatingWaveGear(waveIndex, _state.Seed);
            var gearTargets = new List<GearDropTarget>(gearSpecs.Count);
            float ringCenterX = _state.Spectators.SafeCenterX;
            float ringCenterZ = _state.Spectators.SafeCenterZ;
            float ringRadius = MathF.Max(65f, _state.Spectators.SafeRadius);
            (float minFrac, float maxFrac) = waveIndex switch
            {
                1 => (0.12f, 0.42f),
                2 => (0.10f, 0.38f),
                _ => (0.08f, 0.32f)
            };

            int repairCount = 0;
            float basePhase = (float)_state.Rng.NextDouble() * MathF.Tau;
            float slotArc = MathF.Tau / Math.Max(1, gearSpecs.Count);
            for (int i = 0; i < gearSpecs.Count; i++)
            {
                if (gearSpecs[i].RepairKind != FieldRepairKind.None)
                {
                    repairCount++;
                }
                float jitter = ((float)_state.Rng.NextDouble() - 0.5f) * slotArc * 0.85f;
                float ang = basePhase + i * slotArc + jitter;
                float r = (minFrac + (maxFrac - minFrac) * (float)_state.Rng.NextDouble()) * ringRadius;
                float rawX = ringCenterX + MathF.Cos(ang) * r;
                float rawZ = ringCenterZ + MathF.Sin(ang) * r;
                var (cx, cz) = _state.FindClearDropPoint(rawX, rawZ, 3.5f);
                gearTargets.Add(new GearDropTarget(
                    cx,
                    cz,
                    gearSpecs[i].Chassis,
                    gearSpecs[i].Module,
                    gearSpecs[i].RepairKind,
                    IsContested: true,
                    IsSalvagedWreck: false));
            }

            bool allowRespawnsThisWave = waveIndex <= DropWaveConfig.MaxRespawnWave &&
                                         !_respawnCutoffReached &&
                                         _state.Spectators.SafeRadius > DropWaveConfig.GetCutoffRadius(_state.MapKind);

            var respawnQueue = new List<ContenderState>();
            if (allowRespawnsThisWave)
            {
                for (int i = 0; i < _state.Contenders.Count; i++)
                {
                    var c = _state.Contenders[i];
                    if (c.Lifecycle == ContenderLifecycle.WaitingForRespawnWave && c.RespawnsRemaining > 0)
                    {
                        respawnQueue.Add(c);
                    }
                }
            }

            bool respawnsClosed = !allowRespawnsThisWave || waveIndex >= DropWaveConfig.MaxRespawnWave;

            EmitLifecycleEvent(
                DropPodEventKind.WaveAnnounced,
                waveIndex,
                podId: 0,
                podKind: OrbitalPodKind.Contender,
                contenderId: -1,
                0f, 0f, 0f,
                0f, 0f, 0f,
                Vector3.UnitY,
                chassisId: null,
                moduleId: null,
                dropId: 0,
                respawnsClosed: respawnsClosed,
                gearCount: gearTargets.Count,
                respawnCount: respawnQueue.Count,
                repairKind: FieldRepairKind.None,
                isContested: true);

            _state.Broadcast.EmitDropWave(_state.Time, waveIndex, gearTargets.Count, respawnQueue.Count, respawnsClosed, repairCount);

            for (int i = 0; i < gearTargets.Count; i++)
            {
                var g = gearTargets[i];
                LaunchGearPod(waveIndex, g.X, g.Z, g.Chassis, g.Module, surfaceQuery, g.RepairKind, g.IsContested, g.IsSalvagedWreck);
            }

            float safeR = MathF.Max(65f, _state.Spectators.SafeRadius * 0.68f);
            for (int i = 0; i < respawnQueue.Count; i++)
            {
                var c = respawnQueue[i];
                c.RespawnsRemaining = Math.Max(0, c.RespawnsRemaining - 1);
                float ang = (i / (float)Math.Max(1, respawnQueue.Count)) * MathF.Tau + waveIndex * 0.9f;
                float r = MathF.Min(safeR * 0.72f, MathF.Max(80f, safeR * 0.48f));
                var (rx, rz) = _state.FindClearDropPoint(ringCenterX + MathF.Cos(ang) * r, ringCenterZ + MathF.Sin(ang) * r, 4.0f);
                float yaw = MathF.Atan2(ringCenterX - rx, ringCenterZ - rz);
                c.ResetForRedrop(Catalog.CreateStarterBuggy(), rx, 0f, rz, yaw, _state.Time);
                LaunchContenderPod(c, waveIndex, rx, rz, yaw, surfaceQuery, isRespawn: true);
                _state.NotifyContenderRespawned(c);
            }
        }

        public static List<(ChassisSpec? Chassis, ModuleSpec? Module, FieldRepairKind RepairKind)> BuildEscalatingWaveGear(int waveIndex, int matchSeed)
        {
            var list = new List<(ChassisSpec?, ModuleSpec?, FieldRepairKind)>(10);
            ulong seed = (ulong)(uint)matchSeed;
            switch (waveIndex)
            {
                case 1:
                    // Contested Wave 1 (85s): 3 Heavy/Cruiser hulls + 5 Mk-II/Recoilless/Imperial + 1 InstantCoreKit + 1 SlowPatch (10 pods)
                    list.Add((Catalog.Condor, null, FieldRepairKind.None));
                    list.Add((Catalog.Manticore, null, FieldRepairKind.None));
                    list.Add((Catalog.Ironclad, null, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(1, seed, 10).Module, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(1, seed, 11).Module, FieldRepairKind.None));
                    list.Add((null, Catalog.Recoilless, FieldRepairKind.None));
                    list.Add((null, Catalog.TurboCore, FieldRepairKind.None));
                    list.Add((null, Catalog.TouringPlasma, FieldRepairKind.None));
                    list.Add((null, null, FieldRepairKind.InstantCoreKit));
                    list.Add((null, null, FieldRepairKind.SlowPatch));
                    break;
                case 2:
                    // Contested Wave 2 (165s): 3 Heavy Assault hulls + 5 Mk-III/Imperial + 2 InstantCoreKit (10 pods)
                    list.Add((Catalog.Breaker, null, FieldRepairKind.None));
                    list.Add((Catalog.Mammoth, null, FieldRepairKind.None));
                    list.Add((Catalog.Paladin, null, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(2, seed, 20).Module, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(2, seed, 21).Module, FieldRepairKind.None));
                    list.Add((null, Catalog.ImperialAegisPd, FieldRepairKind.None));
                    list.Add((null, Catalog.GoldRadiator, FieldRepairKind.None));
                    list.Add((null, Catalog.NobleCore, FieldRepairKind.None));
                    list.Add((null, null, FieldRepairKind.InstantCoreKit));
                    list.Add((null, null, FieldRepairKind.InstantCoreKit));
                    break;
                default:
                    // Contested Wave 3 (245s): 2 Siege hulls + 4 Apex/Gilded + 2 InstantCoreKit (8 pods)
                    list.Add((Catalog.Bastion, null, FieldRepairKind.None));
                    list.Add((Catalog.Anvil, null, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(3, seed, 30).Module, FieldRepairKind.None));
                    list.Add((null, ProceduralWeaponGenerator.RollForWave(3, seed, 31).Module, FieldRepairKind.None));
                    list.Add((null, Catalog.GildedLance, FieldRepairKind.None));
                    list.Add((null, Catalog.GildedPlate, FieldRepairKind.None));
                    list.Add((null, null, FieldRepairKind.InstantCoreKit));
                    list.Add((null, null, FieldRepairKind.InstantCoreKit));
                    break;
            }
            MatchState.ShuffleInPlace(list, MatchState.CreateLootRng(matchSeed, 0x57415600L | (uint)waveIndex));
            return list;
        }

        private void HandlePodTouchdown(
            OrbitalPod pod,
            DropSurfaceSample touchSample,
            DropSurfaceQuery surfaceQuery,
            Action<OrbitalPod, DropSurfaceSample>? onPodTouchedDown,
            bool emitEvents)
        {
            if (emitEvents && !touchSample.IsBuildingRoof)
            {
                _state.ApplyTerrainStamp(new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = pod.X,
                    Z = pod.Z,
                    Radius = pod.PodKind == OrbitalPodKind.Contender ? 3.4f : 2.1f,
                    Depth = 0.32f
                });
                _state.ApplyTerrainStamp(new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Scorch,
                    X = pod.X,
                    Z = pod.Z,
                    Radius = pod.PodKind == OrbitalPodKind.Contender ? 4.2f : 2.6f
                });
            }

            // Re-sample ground height after crater stamp
            float postCraterSurfaceY = touchSample.IsBuildingRoof
                ? touchSample.SurfaceY
                : _state.Terrain.SampleHeight(pod.X, pod.Z);
            var postSample = touchSample with { SurfaceY = postCraterSurfaceY };

            if (pod.PodKind == OrbitalPodKind.Contender &&
                pod.ContenderId >= 0 &&
                pod.ContenderId < _state.Contenders.Count)
            {
                var c = _state.Contenders[pod.ContenderId];
                c.ActivePodId = null;
                c.Lifecycle = ContenderLifecycle.Active;
                c.X = pod.X;
                c.Z = pod.Z;
                c.Yaw = pod.Yaw;

                // Orient chassis up-vector toward surface normal (blended 0.85f, clamped <= 38 deg) for non-walkers;
                // upright walkers land upright on unified GetRideHeight(spec).
                var spec = c.Grid.Spec;
                float physHalfH = MatchRules.GetPhysicsHalfHeight(spec);
                Quaternion yawQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, c.Yaw);
                Quaternion rot;
                if (spec.IsWalker)
                {
                    rot = yawQ;
                }
                else
                {
                    Vector3 upNorm = postSample.Normal.LengthSquared() > 1e-4f ? Vector3.Normalize(postSample.Normal) : Vector3.UnitY;
                    Vector3 desiredUp = Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, upNorm, 0.85f));
                    const float maxTiltRad = MathF.PI * 38f / 180f;
                    float tiltAngle = MathF.Acos(Math.Clamp(desiredUp.Y, -1f, 1f));
                    if (tiltAngle > maxTiltRad)
                    {
                        Vector3 horiz = new(desiredUp.X, 0f, desiredUp.Z);
                        float hLen = horiz.Length();
                        desiredUp = hLen > 1e-4f
                            ? Vector3.UnitY * MathF.Cos(maxTiltRad) + (horiz / hLen) * MathF.Sin(maxTiltRad)
                            : Vector3.UnitY;
                    }

                    rot = AlignUp(yawQ, desiredUp);
                }

                // Exact zero-penetration corner clearance
                float maxReqCenterY = postCraterSurfaceY + physHalfH;
                Span<Vector3> localCorners = stackalloc Vector3[4]
                {
                    new Vector3(-spec.HalfWidth, -physHalfH, -spec.HalfLength),
                    new Vector3( spec.HalfWidth, -physHalfH, -spec.HalfLength),
                    new Vector3(-spec.HalfWidth, -physHalfH,  spec.HalfLength),
                    new Vector3( spec.HalfWidth, -physHalfH,  spec.HalfLength)
                };
                for (int k = 0; k < 4; k++)
                {
                    Vector3 r = Vector3.Transform(localCorners[k], rot);
                    float cornerSurfY;
                    if (postSample.IsBuildingRoof)
                    {
                        var cs = surfaceQuery(pod.X + r.X, pod.Z + r.Z, 0.25f, pod.Y + 6f);
                        cornerSurfY = cs.IsBuildingRoof ? cs.SurfaceY : _state.Terrain.SampleHeight(pod.X + r.X, pod.Z + r.Z);
                    }
                    else
                    {
                        cornerSurfY = _state.Terrain.SampleHeight(pod.X + r.X, pod.Z + r.Z);
                    }
                    float reqCenter = cornerSurfY - r.Y;
                    if (reqCenter > maxReqCenterY)
                    {
                        maxReqCenterY = reqCenter;
                    }
                }

                float spawnY = maxReqCenterY + 0.04f;
                if (spec.IsVtol)
                {
                    c.TargetHoverAltY = (spawnY - spec.HalfHeight) + MatchRules.VtolDefaultHoverAgl;
                    spawnY = c.TargetHoverAltY + spec.HalfHeight;
                }
                else
                {
                    c.TargetHoverAltY = 0f;
                }

                c.Y = spawnY;
                c.CurrRotX = rot.X;
                c.CurrRotY = rot.Y;
                c.CurrRotZ = rot.Z;
                c.CurrRotW = rot.W;
                c.VelX = 0f;
                c.VelY = -MathF.Min(pod.TouchdownSpeed, 2.6f);
                c.VelZ = 0f;
                c.Speed = 0f;
                c.HasTouchdownPose = true;
                c.TouchdownOnRoof = pod.TouchdownOnRoof;
                c.SnapPreviousPose();
                c.ResetAimTracker(c.Yaw);

                _state.NotifyContenderPodTouchedDown(c);
            }
            else
            {
                GroundDrop drop = pod.Chassis is not null
                    ? _state.SpawnChassisDrop(pod.X, pod.Z, pod.Chassis, pod.IsContested, pod.IsSalvagedWreck)
                    : pod.Module is not null
                        ? _state.SpawnModuleDrop(pod.X, pod.Z, pod.Module, pod.IsContested)
                        : _state.SpawnRepairDrop(pod.X, pod.Z, pod.RepairKind, pod.IsContested);
                pod.GroundDropId = drop.Id;
            }

            onPodTouchedDown?.Invoke(pod, postSample);

            if (emitEvents)
            {
                EmitLifecycleEvent(
                    DropPodEventKind.PodTouchdownBlowPetals,
                    pod.WaveIndex,
                    pod.PodId,
                    pod.PodKind,
                    pod.ContenderId,
                    pod.X, postCraterSurfaceY, pod.Z,
                    pod.VelX, pod.VelY, pod.VelZ,
                    postSample.Normal,
                    pod.Chassis?.Id,
                    pod.Module?.Id,
                    pod.GroundDropId,
                    _respawnCutoffReached,
                    gearCount: 0,
                    respawnCount: 0,
                    repairKind: pod.RepairKind,
                    isContested: pod.IsContested);
            }
        }

        private float ResolveGroundSurfaceY(float x, float z, float radius, DropSurfaceQuery surfaceQuery)
        {
            float terrainY = _state.Terrain.SampleHeight(x, z);
            var sample = surfaceQuery(x, z, radius, terrainY + 250f);
            return sample.IsBuildingRoof ? MathF.Max(terrainY, sample.SurfaceY) : terrainY;
        }

        private OrbitalPod? FindPodById(int podId)
        {
            for (int i = 0; i < _activePods.Count; i++)
            {
                if (_activePods[i].PodId == podId)
                {
                    return _activePods[i];
                }
            }
            return null;
        }

        private OrbitalPod? FindContenderPod(int contenderId)
        {
            for (int i = 0; i < _activePods.Count; i++)
            {
                if (_activePods[i].PodKind == OrbitalPodKind.Contender && _activePods[i].ContenderId == contenderId)
                {
                    return _activePods[i];
                }
            }
            return null;
        }

        public OrbitalPod SynthesizeReplicatedContenderPod(
            int contenderId,
            float x,
            float y,
            float z,
            float velX,
            float velY,
            float velZ,
            Quaternion rot,
            float yaw,
            OrbitalPodPhase phase,
            float lastAgl)
        {
            var existing = FindContenderPod(contenderId);
            if (existing is not null)
            {
                existing.MapKind = _state.MapKind;
                return existing;
            }

            // Negative provisional PodId (-1 - contenderId) never collides with server-assigned positive PodIds
            int podId = -1 - Math.Max(0, contenderId);
            bool allowFlatRoof = contenderId >= 0 &&
                                 contenderId < _state.Contenders.Count &&
                                 _state.Contenders[contenderId].IsHuman &&
                                 _state.MapKind == ArenaMapKind.Sion;
            ChassisSpec? chassis = contenderId >= 0 && contenderId < _state.Contenders.Count
                ? _state.Contenders[contenderId].Grid.Spec
                : null;
            var pod = new OrbitalPod
            {
                PodId = podId,
                PodKind = OrbitalPodKind.Contender,
                MapKind = _state.MapKind,
                Phase = phase,
                WaveIndex = _currentWaveIndex,
                ContenderId = contenderId,
                Chassis = chassis,
                AllowFlatRoofLanding = allowFlatRoof,
                TargetX = x,
                TargetZ = z,
                X = x,
                Y = y,
                Z = z,
                VelX = velX,
                VelY = velY,
                VelZ = velZ,
                Yaw = yaw,
                CurrRotX = rot.X,
                CurrRotY = rot.Y,
                CurrRotZ = rot.Z,
                CurrRotW = rot.W,
                LookForwardX = MathF.Sin(yaw),
                LookForwardZ = MathF.Cos(yaw),
                LastAgl = lastAgl
            };
            pod.SnapPreviousPose();
            _activePods.Add(pod);
            if (contenderId >= 0 && contenderId < _state.Contenders.Count)
            {
                _state.Contenders[contenderId].ActivePodId = podId;
            }
            return pod;
        }

        private void EmitLifecycleEvent(
            DropPodEventKind kind,
            int waveIndex,
            int podId,
            OrbitalPodKind podKind,
            int contenderId,
            float x,
            float y,
            float z,
            float velX,
            float velY,
            float velZ,
            Vector3 normal,
            string? chassisId,
            string? moduleId,
            int dropId,
            bool respawnsClosed,
            int gearCount,
            int respawnCount,
            FieldRepairKind repairKind = FieldRepairKind.None,
            bool isContested = false)
        {
            var ev = new DropPodLifecycleEvent(
                AllocatePodEventId(),
                kind,
                waveIndex,
                podId,
                podKind,
                contenderId,
                x, y, z,
                velX, velY, velZ,
                normal,
                chassisId,
                moduleId,
                dropId,
                respawnsClosed,
                gearCount,
                respawnCount,
                repairKind,
                isContested);
            _state.PodEvents.Add(ev);
            if (_state.PodEvents.Count > 2048)
            {
                _state.PodEvents.RemoveRange(0, _state.PodEvents.Count - 2048);
            }
        }

        public void ApplyReplicatedWaveState(int currentWaveIndex, int nextWaveIndex, bool respawnCutoffReached)
        {
            _currentWaveIndex = currentWaveIndex;
            _nextWaveIndex = nextWaveIndex;
            _respawnCutoffReached = respawnCutoffReached;
        }

        public void ApplyReplicatedActivePods(IEnumerable<OrbitalPodDto> pods, DropSurfaceQuery? surfaceQuery = null)
        {
            surfaceQuery ??= _state.DefaultDropSurfaceQuery;
            _activePods.Clear();
            foreach (var dto in pods)
            {
                var podKind = (OrbitalPodKind)dto.PodKind;
                var preset = OrbitalDropKinematics.GetPreset(podKind, _state.MapKind);
                float surfY = ResolveSurfaceUnderPod(dto.X, dto.Y, dto.Z, preset.PodFootRadius, surfaceQuery);
                var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, dto.Yaw);
                bool allowFlatRoof = false;
                if (podKind == OrbitalPodKind.Contender && dto.ContenderId >= 0 && dto.ContenderId < _state.Contenders.Count)
                {
                    var c = _state.Contenders[dto.ContenderId];
                    c.ActivePodId = dto.PodId;
                    allowFlatRoof = c.IsHuman && _state.MapKind == ArenaMapKind.Sion;
                }
                var pod = new OrbitalPod
                {
                    PodId = dto.PodId,
                    PodKind = podKind,
                    MapKind = _state.MapKind,
                    Phase = (OrbitalPodPhase)dto.Phase,
                    WaveIndex = dto.WaveIndex,
                    ContenderId = dto.ContenderId,
                    Chassis = dto.ChassisId is not null && Catalog.ChassisById.TryGetValue(dto.ChassisId, out var cs) ? cs : null,
                    Module = Catalog.TryGetModule(dto.ModuleId, out var ms) ? ms : null,
                    RepairKind = (FieldRepairKind)dto.RepairKind,
                    IsContested = dto.IsContested,
                    AllowFlatRoofLanding = allowFlatRoof,
                    TargetX = dto.X,
                    TargetZ = dto.Z,
                    X = dto.X,
                    Y = dto.Y,
                    Z = dto.Z,
                    VelX = dto.VelX,
                    VelY = dto.VelY,
                    VelZ = dto.VelZ,
                    Yaw = dto.Yaw,
                    CurrRotX = q.X,
                    CurrRotY = q.Y,
                    CurrRotZ = q.Z,
                    CurrRotW = q.W,
                    LookForwardX = MathF.Sin(dto.Yaw),
                    LookForwardZ = MathF.Cos(dto.Yaw),
                    LastAgl = MathF.Max(0f, dto.Y - surfY)
                };
                pod.SnapPreviousPose();
                _activePods.Add(pod);
                if (dto.PodId >= _nextPodId) _nextPodId = dto.PodId + 1;
            }
        }

        public void ApplyReplicatedDropPodEvent(DropPodEvent ev, DropSurfaceQuery? surfaceQuery = null)
        {
            surfaceQuery ??= _state.DefaultDropSurfaceQuery;
            var kind = (DropPodEventKind)ev.Kind;
            switch (kind)
            {
                case DropPodEventKind.WaveAnnounced:
                    _currentWaveIndex = ev.WaveIndex;
                    _nextWaveIndex = Math.Min(DropWaveConfig.WaveTimes.Length, ev.WaveIndex + 1);
                    _respawnCutoffReached = ev.RespawnsClosed;
                    break;
                case DropPodEventKind.PodLaunched:
                {
                    var podKind = (OrbitalPodKind)ev.PodKind;
                    var preset = OrbitalDropKinematics.GetPreset(podKind, _state.MapKind);
                    float surfY = ResolveSurfaceUnderPod(ev.X, ev.Y, ev.Z, preset.PodFootRadius, surfaceQuery);
                    float yaw = 0f;
                    bool allowFlatRoof = false;
                    if (ev.ContenderId >= 0 && ev.ContenderId < _state.Contenders.Count)
                    {
                        var c = _state.Contenders[ev.ContenderId];
                        c.Lifecycle = ContenderLifecycle.Deploying;
                        c.ActivePodId = ev.PodId;
                        yaw = c.Yaw;
                        allowFlatRoof = c.IsHuman && _state.MapKind == ArenaMapKind.Sion;
                    }
                    else
                    {
                        yaw = (float)((ev.PodId * 1.17f) % MathF.Tau);
                    }
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

                    OrbitalPod? existing = (podKind == OrbitalPodKind.Contender && ev.ContenderId >= 0)
                        ? FindContenderPod(ev.ContenderId)
                        : FindPodById(ev.PodId);
                    if (existing is not null && podKind == OrbitalPodKind.Contender)
                    {
                        existing.PodId = ev.PodId;
                        if (ev.PodId >= _nextPodId) _nextPodId = ev.PodId + 1;
                        if (ev.ContenderId >= 0 && ev.ContenderId < _state.Contenders.Count)
                        {
                            _state.Contenders[ev.ContenderId].ActivePodId = ev.PodId;
                        }
                    }
                    if (existing is null)
                    {
                        var pod = new OrbitalPod
                        {
                            PodId = ev.PodId,
                            PodKind = podKind,
                            MapKind = _state.MapKind,
                            Phase = OrbitalPodPhase.Freefall,
                            WaveIndex = ev.WaveIndex,
                            ContenderId = ev.ContenderId,
                            Chassis = ev.ChassisId is not null && Catalog.ChassisById.TryGetValue(ev.ChassisId, out var cs) ? cs : null,
                            Module = Catalog.TryGetModule(ev.ModuleId, out var ms) ? ms : null,
                            RepairKind = (FieldRepairKind)ev.RepairKind,
                            IsContested = ev.IsContested,
                            AllowFlatRoofLanding = allowFlatRoof,
                            TargetX = ev.X,
                            TargetZ = ev.Z,
                            X = ev.X,
                            Y = ev.Y,
                            Z = ev.Z,
                            VelX = ev.VelX,
                            VelY = ev.VelY,
                            VelZ = ev.VelZ,
                            Yaw = yaw,
                            CurrRotX = q.X,
                            CurrRotY = q.Y,
                            CurrRotZ = q.Z,
                            CurrRotW = q.W,
                            LookForwardX = MathF.Sin(yaw),
                            LookForwardZ = MathF.Cos(yaw),
                            LastAgl = MathF.Max(0f, ev.Y - surfY)
                        };
                        pod.SnapPreviousPose();
                        _activePods.Add(pod);
                    }
                    else
                    {
                        existing.MapKind = _state.MapKind;
                        existing.WaveIndex = ev.WaveIndex;
                        existing.AllowFlatRoofLanding = allowFlatRoof;
                        if (ev.ChassisId is not null && Catalog.ChassisById.TryGetValue(ev.ChassisId, out var csExisting))
                        {
                            existing.Chassis = csExisting;
                        }
                        if (Catalog.TryGetModule(ev.ModuleId, out var msExisting))
                        {
                            existing.Module = msExisting;
                        }
                        if ((FieldRepairKind)ev.RepairKind != FieldRepairKind.None)
                        {
                            existing.RepairKind = (FieldRepairKind)ev.RepairKind;
                        }
                        existing.IsContested = ev.IsContested;
                        existing.X = ev.X;
                        existing.Y = ev.Y;
                        existing.Z = ev.Z;
                        existing.VelX = ev.VelX;
                        existing.VelY = ev.VelY;
                        existing.VelZ = ev.VelZ;
                        existing.LastAgl = MathF.Max(0f, ev.Y - surfY);
                    }
                    break;
                }
                case DropPodEventKind.PodRetroBurnStart:
                {
                    var podKind = (OrbitalPodKind)ev.PodKind;
                    OrbitalPod? pod = (podKind == OrbitalPodKind.Contender && ev.ContenderId >= 0)
                        ? FindContenderPod(ev.ContenderId)
                        : FindPodById(ev.PodId);
                    if (pod is not null && podKind == OrbitalPodKind.Contender)
                    {
                        pod.PodId = ev.PodId;
                        if (ev.PodId >= _nextPodId) _nextPodId = ev.PodId + 1;
                        if (ev.ContenderId >= 0 && ev.ContenderId < _state.Contenders.Count)
                        {
                            var c = _state.Contenders[ev.ContenderId];
                            c.ActivePodId = ev.PodId;
                            pod.AllowFlatRoofLanding = c.IsHuman && _state.MapKind == ArenaMapKind.Sion;
                        }
                        pod.WaveIndex = ev.WaveIndex;
                        if (ev.ChassisId is not null && Catalog.ChassisById.TryGetValue(ev.ChassisId, out var csBurn))
                        {
                            pod.Chassis = csBurn;
                        }
                    }
                    if (pod is null && podKind != OrbitalPodKind.Contender)
                    {
                        var preset = OrbitalDropKinematics.GetPreset(podKind, _state.MapKind);
                        float surfY = ResolveSurfaceUnderPod(ev.X, ev.Y, ev.Z, preset.PodFootRadius, surfaceQuery);
                        float yaw = (float)((ev.PodId * 1.17f) % MathF.Tau);
                        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
                        pod = new OrbitalPod
                        {
                            PodId = ev.PodId,
                            PodKind = podKind,
                            MapKind = _state.MapKind,
                            Phase = OrbitalPodPhase.RetroBurn,
                            WaveIndex = ev.WaveIndex,
                            ContenderId = ev.ContenderId,
                            Chassis = ev.ChassisId is not null && Catalog.ChassisById.TryGetValue(ev.ChassisId, out var csLate) ? csLate : null,
                            Module = Catalog.TryGetModule(ev.ModuleId, out var msLate) ? msLate : null,
                            RepairKind = (FieldRepairKind)ev.RepairKind,
                            IsContested = ev.IsContested,
                            AllowFlatRoofLanding = false,
                            TargetX = ev.X,
                            TargetZ = ev.Z,
                            X = ev.X,
                            Y = ev.Y,
                            Z = ev.Z,
                            VelX = ev.VelX,
                            VelY = ev.VelY,
                            VelZ = ev.VelZ,
                            Yaw = yaw,
                            CurrRotX = q.X,
                            CurrRotY = q.Y,
                            CurrRotZ = q.Z,
                            CurrRotW = q.W,
                            LookForwardX = MathF.Sin(yaw),
                            LookForwardZ = MathF.Cos(yaw),
                            LastAgl = MathF.Max(0f, ev.Y - surfY)
                        };
                        pod.SnapPreviousPose();
                        _activePods.Add(pod);
                        if (ev.PodId >= _nextPodId) _nextPodId = ev.PodId + 1;
                    }
                    else if (pod is not null)
                    {
                        pod.MapKind = _state.MapKind;
                        var preset = OrbitalDropKinematics.GetPreset(pod.PodKind, pod.MapKind);
                        float surfY = ResolveSurfaceUnderPod(ev.X, ev.Y, ev.Z, preset.PodFootRadius, surfaceQuery);
                        pod.Phase = OrbitalPodPhase.RetroBurn;
                        if (ev.ChassisId is not null && Catalog.ChassisById.TryGetValue(ev.ChassisId, out var csPodBurn))
                        {
                            pod.Chassis = csPodBurn;
                        }
                        if (Catalog.TryGetModule(ev.ModuleId, out var msPodBurn))
                        {
                            pod.Module = msPodBurn;
                        }
                        if ((FieldRepairKind)ev.RepairKind != FieldRepairKind.None)
                        {
                            pod.RepairKind = (FieldRepairKind)ev.RepairKind;
                        }
                        pod.IsContested = ev.IsContested;
                        pod.X = ev.X;
                        pod.Y = ev.Y;
                        pod.Z = ev.Z;
                        pod.VelX = ev.VelX;
                        pod.VelY = ev.VelY;
                        pod.VelZ = ev.VelZ;
                        pod.LastAgl = MathF.Max(0f, ev.Y - surfY);
                    }
                    break;
                }
                case DropPodEventKind.PodTouchdownBlowPetals:
                {
                    var podKind = (OrbitalPodKind)ev.PodKind;
                    for (int i = _activePods.Count - 1; i >= 0; i--)
                    {
                        var p = _activePods[i];
                        if (p.PodId == ev.PodId ||
                            (podKind == OrbitalPodKind.Contender && ev.ContenderId >= 0 && p.PodKind == OrbitalPodKind.Contender && p.ContenderId == ev.ContenderId))
                        {
                            _activePods.RemoveAt(i);
                        }
                    }
                    if (ev.ContenderId >= 0 && ev.ContenderId < _state.Contenders.Count)
                    {
                        var c = _state.Contenders[ev.ContenderId];
                        c.Lifecycle = ContenderLifecycle.Active;
                        c.ActivePodId = null;
                        if (c.Grid.Spec.IsVtol)
                        {
                            c.TargetHoverAltY = ev.Y + MatchRules.VtolDefaultHoverAgl;
                        }
                        else
                        {
                            c.TargetHoverAltY = 0f;
                        }
                    }
                    break;
                }
                case DropPodEventKind.PodCancelled:
                {
                    for (int i = _activePods.Count - 1; i >= 0; i--)
                    {
                        if (_activePods[i].PodId == ev.PodId)
                        {
                            _activePods.RemoveAt(i);
                        }
                    }
                    if (ev.ContenderId >= 0 && ev.ContenderId < _state.Contenders.Count)
                    {
                        var c = _state.Contenders[ev.ContenderId];
                        if (c.ActivePodId == ev.PodId)
                        {
                            c.ActivePodId = null;
                        }
                    }
                    break;
                }
            }

            _state.PodEvents.Add(new DropPodLifecycleEvent(
                ev.EventId > 0 ? ev.EventId : AllocatePodEventId(),
                kind,
                ev.WaveIndex,
                ev.PodId,
                (OrbitalPodKind)ev.PodKind,
                ev.ContenderId,
                ev.X, ev.Y, ev.Z,
                ev.VelX, ev.VelY, ev.VelZ,
                new Vector3(ev.NormalX, ev.NormalY, ev.NormalZ),
                ev.ChassisId,
                ev.ModuleId,
                ev.DropId,
                ev.RespawnsClosed,
                ev.GearCount,
                ev.RespawnCount,
                (FieldRepairKind)ev.RepairKind,
                ev.IsContested));
            if (_state.PodEvents.Count > 2048)
            {
                _state.PodEvents.RemoveRange(0, _state.PodEvents.Count - 2048);
            }
        }

        private float ResolveSurfaceUnderPod(float x, float y, float z, float radius, DropSurfaceQuery surfaceQuery)
        {
            float terrainY = _state.Terrain.SampleHeight(x, z);
            var sample = surfaceQuery(x, z, radius, y + 1.0f);
            return sample.IsBuildingRoof ? MathF.Max(terrainY, sample.SurfaceY) : terrainY;
        }

        private static Quaternion AlignUp(Quaternion baseYawQ, Vector3 targetUp)
        {
            Vector3 currentUp = Vector3.Transform(Vector3.UnitY, baseYawQ);
            float dot = Math.Clamp(Vector3.Dot(currentUp, targetUp), -1f, 1f);
            if (dot > 0.9999f) return baseYawQ;
            if (dot < -0.9999f)
            {
                Vector3 ortho = MathF.Abs(currentUp.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
                return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(currentUp, ortho)), MathF.PI) * baseYawQ);
            }
            Vector3 axis = Vector3.Normalize(Vector3.Cross(currentUp, targetUp));
            float angle = MathF.Acos(dot);
            return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, angle) * baseYawQ);
        }
    }
}
