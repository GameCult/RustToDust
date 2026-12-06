using System;
using System.Numerics;

namespace RustToDust.Core
{
    public readonly struct WalkerLegSpec
    {
        public WalkerLegSpec(
            Vector3 hipInCom,
            Vector2 restFootXZ,
            float l1,
            float l2,
            float l3,
            float ankleH,
            float kneeBendSign,
            bool isArachnidUp)
        {
            HipInCom = hipInCom;
            RestFootXZ = restFootXZ;
            L1 = l1;
            L2 = l2;
            L3 = l3;
            AnkleH = ankleH;
            KneeBendSign = kneeBendSign;

            if (isArachnidUp)
            {
                Vector3 rad = new(restFootXZ.X - hipInCom.X, 0f, restFootXZ.Y - hipInCom.Z);
                LegFwd0 = rad.LengthSquared() > 1e-6f ? Vector3.Normalize(rad) : Vector3.UnitZ;
                LegRight0 = Vector3.Cross(Vector3.UnitY, LegFwd0);
            }
            else if (MathF.Abs(restFootXZ.X - hipInCom.X) > 0.05f || MathF.Abs(restFootXZ.Y - hipInCom.Z) > 0.05f)
            {
                Vector3 splay = new(
                    (restFootXZ.X - hipInCom.X) * kneeBendSign,
                    0f,
                    (restFootXZ.Y - hipInCom.Z) * kneeBendSign);
                LegFwd0 = splay.LengthSquared() > 1e-6f ? Vector3.Normalize(splay) : Vector3.UnitZ;
                LegRight0 = Vector3.Cross(Vector3.UnitY, LegFwd0);
            }
            else
            {
                LegRight0 = Vector3.UnitX;
                LegFwd0 = Vector3.UnitZ;
            }

            MaxLegReach = l3 > 0f ? (l1 + l2 + l3 - 0.08f) : (l1 + l2 - 0.02f);
            MinLegReach = l3 > 0f ? MathF.Max(0.45f, MathF.Abs(l1 - l2) + 0.15f) : (MathF.Abs(l1 - l2) + 0.06f);
            ReachAnnulusRatio = MaxLegReach > 1e-4f
                ? Math.Clamp((MaxLegReach - MinLegReach) / MaxLegReach, 0f, 1f)
                : 1f;
        }

        public Vector3 HipInCom { get; }
        public Vector2 RestFootXZ { get; }
        public float L1 { get; }
        public float L2 { get; }
        public float L3 { get; }
        public float AnkleH { get; }
        public float KneeBendSign { get; }
        public Vector3 LegRight0 { get; }
        public Vector3 LegFwd0 { get; }
        public float MaxLegReach { get; }
        public float MinLegReach { get; }
        public float ReachAnnulusRatio { get; }
    }

    public sealed class WalkerGeometrySpec
    {
        public string Id { get; }
        public int LegCount { get; }
        public bool IsDigitigrade { get; }
        public bool IsArachnidUp { get; }
        public float ModelHalfHeight { get; }
        public float ModelRideHeight { get; }
        public float FootHalfW { get; }
        public float FootHalfL { get; }
        public float SwingArcHeight { get; }
        public float MaxStepRadius { get; }
        public float MeanRestExtensionRatio { get; }
        public float MinReachHeadroom { get; }
        public float MeanHipSpan { get; }
        public float MeanHipClearanceRatio { get; }
        public readonly LegArray4<WalkerLegSpec> Legs;

        private WalkerGeometrySpec(
            string id,
            int legCount,
            bool isDigitigrade,
            bool isArachnidUp,
            float modelHalfHeight,
            float modelRideHeight,
            float footHalfW,
            float footHalfL,
            float swingArcHeight,
            float maxStepRadius,
            LegArray4<WalkerLegSpec> legs)
        {
            Id = id;
            LegCount = legCount;
            IsDigitigrade = isDigitigrade;
            IsArachnidUp = isArachnidUp;
            ModelHalfHeight = modelHalfHeight;
            ModelRideHeight = modelRideHeight;
            FootHalfW = footHalfW;
            FootHalfL = footHalfL;
            SwingArcHeight = swingArcHeight;
            MaxStepRadius = maxStepRadius;
            Legs = legs;

            float extSum = 0f;
            float minHeadroom = float.PositiveInfinity;
            float spanSum = 0f;
            float clearSum = 0f;
            for (int i = 0; i < legCount; i++)
            {
                var leg = legs[i];
                float dx = leg.RestFootXZ.X - leg.HipInCom.X;
                float dz = leg.RestFootXZ.Y - leg.HipInCom.Z;
                float hipYAboveGround = modelRideHeight + leg.HipInCom.Y;
                float dy = hipYAboveGround - leg.AnkleH;
                float restDist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                extSum += leg.MaxLegReach > 1e-4f ? restDist / leg.MaxLegReach : 0.85f;
                minHeadroom = MathF.Min(minHeadroom, MathF.Max(0.05f, leg.MaxLegReach - restDist));
                spanSum += MathF.Sqrt(leg.HipInCom.X * leg.HipInCom.X + leg.HipInCom.Z * leg.HipInCom.Z);
                clearSum += modelRideHeight > 1e-4f ? MathF.Max(0.1f, (hipYAboveGround - leg.AnkleH) / modelRideHeight) : 0.5f;
            }
            MeanRestExtensionRatio = legCount > 0 ? extSum / legCount : 0.85f;
            MinReachHeadroom = float.IsFinite(minHeadroom) ? minHeadroom : 0.25f;
            MeanHipSpan = legCount > 0 ? spanSum / legCount : 1.0f;
            MeanHipClearanceRatio = legCount > 0 ? clearSum / legCount : 0.7f;
        }

        public static readonly WalkerGeometrySpec Breaker = BuildBreaker();
        public static readonly WalkerGeometrySpec Paladin = BuildPaladin();
        public static readonly WalkerGeometrySpec Raptor = BuildRaptor();
        public static readonly WalkerGeometrySpec Spectre = BuildSpectre();
        public static readonly WalkerGeometrySpec Kestrel = BuildKestrel();
        public static readonly WalkerGeometrySpec Manticore = BuildManticore();
        public static readonly WalkerGeometrySpec Bastion = BuildBastion();

        public static bool TryGetForChassis(string? chassisId, out WalkerGeometrySpec spec)
        {
            switch (chassisId?.ToLowerInvariant())
            {
                case "breaker":
                    spec = Breaker;
                    return true;
                case "paladin":
                    spec = Paladin;
                    return true;
                case "raptor":
                case "exemplar_frame":
                    spec = Raptor;
                    return true;
                case "spectre":
                    spec = Spectre;
                    return true;
                case "kestrel":
                    spec = Kestrel;
                    return true;
                case "manticore":
                    spec = Manticore;
                    return true;
                case "bastion":
                    spec = Bastion;
                    return true;
                default:
                    spec = Raptor;
                    return false;
            }
        }

        public static WalkerGeometrySpec GetForChassis(string chassisId)
        {
            TryGetForChassis(chassisId, out var spec);
            return spec;
        }

        private static WalkerGeometrySpec BuildBreaker()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.0809f, +0.2170f, 0f), new Vector2(+1.0809f, 0f), 1.3203f, 1.4396f, 0f, 0.6249f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.0809f, +0.2170f, 0f), new Vector2(-1.0809f, 0f), 1.3203f, 1.4396f, 0f, 0.6249f, +1f, false);
            return new WalkerGeometrySpec("breaker", 2, false, false, 3.1456f, 2.99f, 0.55f, 0.80f, 0.73f, 2.40f, legs);
        }

        private static WalkerGeometrySpec BuildPaladin()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4853f, -0.2004f, +0.05f), new Vector2(+1.4853f, +0.05f), 1.9600f, 2.7200f, 0f, 1.0903f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.5047f, -0.1983f, +0.05f), new Vector2(-1.5047f, +0.05f), 1.9600f, 2.7200f, 0f, 1.0903f, +1f, false);
            return new WalkerGeometrySpec("paladin", 2, false, false, 5.6581f, 5.52f, 0.82f, 1.20f, 1.08f, 3.60f, legs);
        }

        private static WalkerGeometrySpec BuildRaptor()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4000f, +1.1712f, 0f), new Vector2(+1.4000f, 0f), 1.9000f, 1.6000f, 1.7600f, 0.8173f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.4000f, +1.1712f, 0f), new Vector2(-1.4000f, 0f), 1.9000f, 1.6000f, 1.7600f, 0.8173f, +1f, false);
            return new WalkerGeometrySpec("raptor", 2, true, false, 3.4937f, 3.52f, 0.62f, 0.95f, 0.88f, 3.30f, legs);
        }

        private static WalkerGeometrySpec BuildSpectre()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.2500f, -0.0970f, +0.2227f), new Vector2(+1.2500f, +0.2227f), 1.7300f, 1.5340f, 1.8370f, 0.7385f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.2500f, -0.1199f, +0.1996f), new Vector2(-1.2500f, +0.1996f), 1.7300f, 1.5340f, 1.8370f, 0.7385f, +1f, false);
            return new WalkerGeometrySpec("spectre", 2, true, false, 4.4946f, 4.52f, 0.70f, 1.05f, 0.98f, 3.40f, legs);
        }

        private static WalkerGeometrySpec BuildKestrel()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.3000f, +1.3093f, 0f), new Vector2(+1.3000f, 0f), 2.5760f, 3.0621f, 0f, 0.8500f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.3000f, +1.3093f, 0f), new Vector2(-1.3000f, 0f), 2.6252f, 3.0551f, 0f, 0.8500f, +1f, false);
            return new WalkerGeometrySpec("kestrel", 2, false, false, 4.8907f, 4.94f, 0.68f, 1.00f, 0.98f, 3.60f, legs);
        }

        private static WalkerGeometrySpec BuildManticore()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4200f, -2.4075f, +1.95f), new Vector2(+2.259f, +3.319f), 1.4719f, 1.7205f, 0f, 0.4625f, +1f, true);
            legs[1] = new WalkerLegSpec(new Vector3(-1.4200f, -2.4075f, +1.95f), new Vector2(-2.259f, +3.319f), 1.4719f, 1.7205f, 0f, 0.4625f, +1f, true);
            legs[2] = new WalkerLegSpec(new Vector3(+1.4800f, -2.3875f, -1.90f), new Vector2(+2.483f, -3.479f), 1.5819f, 1.8711f, 0f, 0.4225f, +1f, true);
            legs[3] = new WalkerLegSpec(new Vector3(-1.4800f, -2.3875f, -1.90f), new Vector2(-2.483f, -3.479f), 1.5819f, 1.8711f, 0f, 0.4225f, +1f, true);
            return new WalkerGeometrySpec("manticore", 4, false, true, 3.2500f, 3.28f, 0.45f, 0.55f, 0.78f, 2.25f, legs);
        }

        private static WalkerGeometrySpec BuildBastion()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+4.2040f, -1.2643f, +4.2453f), new Vector2(+4.359f, +5.264f), 1.8041f, 1.2676f, 0f, 0.8855f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-4.2040f, -1.2643f, +4.2453f), new Vector2(-4.359f, +5.264f), 1.8041f, 1.2676f, 0f, 0.8855f, +1f, false);
            legs[2] = new WalkerLegSpec(new Vector3(+3.6871f, -0.1774f, -4.2453f), new Vector2(+5.033f, -6.736f), 4.4637f, 0.9009f, 0f, 0.7259f, -1f, false);
            legs[3] = new WalkerLegSpec(new Vector3(-3.6871f, -0.1774f, -4.2453f), new Vector2(-5.033f, -6.736f), 4.4637f, 0.9009f, 0f, 0.7259f, -1f, false);
            return new WalkerGeometrySpec("bastion", 4, false, false, 4.8125f, 4.84f, 0.85f, 1.10f, 0.94f, 2.95f, legs);
        }
    }
}
