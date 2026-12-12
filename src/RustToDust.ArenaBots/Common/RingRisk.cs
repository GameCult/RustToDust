using System;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public readonly record struct RingTripEstimate(
        bool LeavesSafeDisk,
        float OutboundSec,
        float ReturnSec,
        float PeakOutsideDepthM,
        float ExpectedAggroGain,
        float ProjectedAggro);

    /// <summary>
    /// Single ArenaBots owner for ring-excursion aggro cost, future safe-disk tracking,
    /// non-loot drift clamping, and clearance-aggro escape urgency.
    /// </summary>
    public static class RingRisk
    {
        public const float DefaultSafeBufferM = 12f;
        private const float TightRingMarginM = 30f;

        public static (float Cx, float Cz, float Radius) FutureSafeDisk(in BotObservation obs, float etaSec)
        {
            float dt = MathF.Max(0f, etaSec);
            float shrinkTime = MathF.Max(0f, dt - MathF.Max(0f, obs.Match.GraceRemainingSec));
            float futureR = obs.Match.SafeRingShrinkRateMps > 0f && shrinkTime > 0f
                ? MathF.Max(obs.Match.SafeRingEndRadius, obs.Match.SafeRingRadius - obs.Match.SafeRingShrinkRateMps * shrinkTime)
                : obs.Match.SafeRingRadius;

            if (obs.Match.SafeRingStartRadius <= obs.Match.SafeRingEndRadius + 1e-4f ||
                futureR >= obs.Match.SafeRingRadius - 1e-4f)
            {
                return (obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, futureR);
            }

            var (cx, cz) = SpectatorRing.InterpolateCenter(
                futureR,
                obs.Match.SafeRingStartRadius,
                obs.Match.SafeRingEndRadius,
                obs.Match.SafeRingFinalCenterX,
                obs.Match.SafeRingFinalCenterZ);
            return (cx, cz, futureR);
        }

        public static RingTripEstimate EstimateTripAggroCost(in BotObservation obs, float goalX, float goalZ)
        {
            float speed = MathF.Max(14f, obs.Self.Chassis.MaxSpeed);
            float dx = goalX - obs.Self.Position.X;
            float dz = goalZ - obs.Self.Position.Z;
            float outboundDist = MathF.Sqrt(dx * dx + dz * dz);
            float outboundSec = outboundDist / speed;

            var (cxOut, czOut, rOut) = FutureSafeDisk(in obs, outboundSec);
            float goalDistFromCenter = MathF.Sqrt((goalX - cxOut) * (goalX - cxOut) + (goalZ - czOut) * (goalZ - czOut));
            float goalOutsideAtArrival = MathF.Max(0f, goalDistFromCenter - rOut);

            float selfDx = obs.Self.Position.X - obs.Match.SafeRingCenterX;
            float selfDz = obs.Self.Position.Z - obs.Match.SafeRingCenterZ;
            float selfDistFromNow = MathF.Sqrt(selfDx * selfDx + selfDz * selfDz);
            float selfOutsideNow = MathF.Max(0f, selfDistFromNow - obs.Match.SafeRingRadius);

            float peakOutsideDepthM = MathF.Max(selfOutsideNow, goalOutsideAtArrival);
            if (peakOutsideDepthM <= 0f)
            {
                return new RingTripEstimate(
                    LeavesSafeDisk: false,
                    OutboundSec: outboundSec,
                    ReturnSec: 0f,
                    PeakOutsideDepthM: 0f,
                    ExpectedAggroGain: 0f,
                    ProjectedAggro: obs.Self.RingClearanceAggro);
            }

            float returnRate = MathF.Max(speed * 0.5f, speed - MathF.Max(0f, obs.Match.SafeRingShrinkRateMps));
            float returnSec = goalOutsideAtArrival > 0f ? goalOutsideAtArrival / returnRate : 0f;

            float outboundOutsideSec;
            float avgOutboundDepth;
            if (selfOutsideNow > 0f && goalOutsideAtArrival > 0f)
            {
                outboundOutsideSec = outboundSec;
                avgOutboundDepth = 0.5f * (selfOutsideNow + goalOutsideAtArrival);
            }
            else if (goalOutsideAtArrival > 0f)
            {
                float selfInside = MathF.Max(0f, obs.Match.SafeRingRadius - selfDistFromNow);
                float frac = goalOutsideAtArrival / MathF.Max(1f, goalOutsideAtArrival + selfInside);
                outboundOutsideSec = outboundSec * Math.Clamp(frac, 0f, 1f);
                avgOutboundDepth = 0.5f * goalOutsideAtArrival;
            }
            else
            {
                float goalInside = MathF.Max(0f, rOut - goalDistFromCenter);
                float frac = selfOutsideNow / MathF.Max(1f, selfOutsideNow + goalInside);
                outboundOutsideSec = outboundSec * Math.Clamp(frac, 0f, 1f);
                avgOutboundDepth = 0.5f * selfOutsideNow;
            }

            float outGain = outboundOutsideSec *
                (SpectatorRing.BoundaryAggroGainPerSec + avgOutboundDepth * SpectatorRing.BoundaryAggroDistGainPerSec);
            float retGain = returnSec *
                (SpectatorRing.BoundaryAggroGainPerSec + 0.5f * goalOutsideAtArrival * SpectatorRing.BoundaryAggroDistGainPerSec);
            float expectedAggroGain = outGain + retGain;
            float projectedAggro = MathF.Min(SpectatorRing.MaxClearanceAggro, obs.Self.RingClearanceAggro + expectedAggroGain);

            return new RingTripEstimate(
                LeavesSafeDisk: true,
                OutboundSec: outboundSec,
                ReturnSec: returnSec,
                PeakOutsideDepthM: peakOutsideDepthM,
                ExpectedAggroGain: expectedAggroGain,
                ProjectedAggro: projectedAggro);
        }

        public static float DiscountDropUtility(
            in BotObservation obs,
            float dropX,
            float dropZ,
            float rawUtility,
            bool isChassisUpgrade,
            bool isCriticalRepair)
        {
            if (rawUtility <= 0f)
            {
                return 0f;
            }
            if (obs.Spectator.HasValue)
            {
                return rawUtility;
            }

            RingTripEstimate est = EstimateTripAggroCost(in obs, dropX, dropZ);
            if (!est.LeavesSafeDisk)
            {
                return rawUtility;
            }

            if (!isChassisUpgrade && !isCriticalRepair)
            {
                return 0f;
            }

            if (obs.Match.SafeRingRadius <= obs.Match.SafeRingEndRadius + TightRingMarginM)
            {
                return 0f;
            }

            float aggroBudget = SpectatorRing.ClearanceAggroThreshold * 1.5f;
            if (obs.Self.RingClearanceAggro >= aggroBudget || est.ProjectedAggro >= aggroBudget)
            {
                return 0f;
            }

            float aggroCost = 0.35f +
                              (est.ProjectedAggro / aggroBudget) * 0.90f +
                              (est.ExpectedAggroGain / SpectatorRing.ClearanceAggroThreshold) * 0.45f;
            return MathF.Max(0f, rawUtility - aggroCost);
        }

        public static bool LeavesFutureSafeDisk(
            in BotObservation obs,
            float x,
            float z,
            float bufferM = DefaultSafeBufferM)
        {
            if (obs.Spectator.HasValue)
            {
                return false;
            }

            float speed = MathF.Max(14f, obs.Self.Chassis.MaxSpeed);
            float dx = x - obs.Self.Position.X;
            float dz = z - obs.Self.Position.Z;
            float etaSec = MathF.Sqrt(dx * dx + dz * dz) / speed;

            var (cx, cz, r) = FutureSafeDisk(in obs, etaSec);
            float safeR = MathF.Max(0f, r - MathF.Max(0f, bufferM));
            float rdx = x - cx;
            float rdz = z - cz;
            return rdx * rdx + rdz * rdz > safeR * safeR;
        }

        public static void ClampDriftGoal(in BotObservation obs, ref float x, ref float z)
        {
            if (obs.Spectator.HasValue)
            {
                return;
            }

            float speed = MathF.Max(14f, obs.Self.Chassis.MaxSpeed);
            float dx = x - obs.Self.Position.X;
            float dz = z - obs.Self.Position.Z;
            float etaSec = MathF.Sqrt(dx * dx + dz * dz) / speed;

            var (cx, cz, r) = FutureSafeDisk(in obs, etaSec);
            float maxR = MathF.Max(MathF.Min(r, 10f), r - DefaultSafeBufferM);
            float ox = x - cx;
            float oz = z - cz;
            float dSq = ox * ox + oz * oz;
            if (dSq > maxR * maxR && dSq > 1e-6f)
            {
                float d = MathF.Sqrt(dSq);
                x = cx + (ox / d) * maxR;
                z = cz + (oz / d) * maxR;
            }
        }

        public static float ComputeEscapeUrgency(in BotObservation obs, float ringMargin, float ringBufferM = 36f)
        {
            if (obs.Spectator.HasValue)
            {
                return 0f;
            }

            float aggroRatio = MathF.Max(0f, obs.Self.RingClearanceAggro / SpectatorRing.ClearanceAggroThreshold);
            if (ringMargin >= ringBufferM)
            {
                return aggroRatio >= 0.35f ? Math.Clamp(aggroRatio * 0.45f, 0f, 0.85f) : 0f;
            }

            float deficit = (ringBufferM - ringMargin) / MathF.Max(10f, ringBufferM);
            return Math.Clamp(0.35f + deficit * 0.25f + aggroRatio * 0.75f, 0f, 1.80f);
        }
    }
}
