using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RustToDust.Core
{
    [InlineArray(4)]
    public struct LegArray4<T>
    {
        private T _element0;
    }

    public struct WalkerLegAngles
    {
        public float HipPitch;
        public float HipRoll;
        public float KneeFlex;
        public float HockFlex;
        public float AnklePitch;

        public static float WrapAnglePi(float rad)
        {
            if (!float.IsFinite(rad))
            {
                return 0f;
            }
            while (rad > MathF.PI) rad -= MathF.Tau;
            while (rad <= -MathF.PI) rad += MathF.Tau;
            return rad;
        }

        public static WalkerLegAngles Lerp(in WalkerLegAngles a, in WalkerLegAngles b, float t) => new()
        {
            HipPitch = a.HipPitch + (b.HipPitch - a.HipPitch) * t,
            HipRoll = WrapAnglePi(a.HipRoll + WrapAnglePi(b.HipRoll - a.HipRoll) * t),
            KneeFlex = a.KneeFlex + (b.KneeFlex - a.KneeFlex) * t,
            HockFlex = a.HockFlex + (b.HockFlex - a.HockFlex) * t,
            AnklePitch = a.AnklePitch + (b.AnklePitch - a.AnklePitch) * t
        };
    }

    public struct WalkerVisualSnapshot
    {
        public int LegCount;
        public float GeomScale;
        public bool IsDigitigrade;
        public bool IsArachnidUp;
        public Vector3 ComPos;
        public Quaternion ComRot;
        public Vector3 PelvisOffset;
        public float LeanPitch;
        public float LeanRoll;
        public LegArray4<WalkerLegAngles> LegAngles;
        public LegArray4<Vector3> FootNormal;
        public LegArray4<float> LoadG;

        public static WalkerVisualSnapshot Interpolate(in WalkerVisualSnapshot prev, in WalkerVisualSnapshot curr, float alpha)
        {
            if (prev.LegCount != curr.LegCount ||
                prev.IsArachnidUp != curr.IsArachnidUp ||
                prev.IsDigitigrade != curr.IsDigitigrade ||
                !float.IsFinite(prev.ComPos.X) || !float.IsFinite(prev.ComPos.Y) || !float.IsFinite(prev.ComPos.Z) ||
                Vector3.DistanceSquared(prev.ComPos, curr.ComPos) > 16f)
            {
                return curr;
            }

            float t = Math.Clamp(alpha, 0f, 1f);
            Quaternion q0 = prev.ComRot.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(prev.ComRot);
            Quaternion q1 = curr.ComRot.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(curr.ComRot);
            if (Quaternion.Dot(q0, q1) < 0f)
            {
                q1 = -q1;
            }

            WalkerVisualSnapshot res = new()
            {
                LegCount = curr.LegCount,
                GeomScale = curr.GeomScale,
                IsDigitigrade = curr.IsDigitigrade,
                IsArachnidUp = curr.IsArachnidUp,
                ComPos = Vector3.Lerp(prev.ComPos, curr.ComPos, t),
                ComRot = Quaternion.Slerp(q0, q1, t),
                PelvisOffset = Vector3.Lerp(prev.PelvisOffset, curr.PelvisOffset, t),
                LeanPitch = prev.LeanPitch + (curr.LeanPitch - prev.LeanPitch) * t,
                LeanRoll = prev.LeanRoll + (curr.LeanRoll - prev.LeanRoll) * t
            };

            for (int i = 0; i < curr.LegCount; i++)
            {
                res.LegAngles[i] = WalkerLegAngles.Lerp(prev.LegAngles[i], curr.LegAngles[i], t);
                Vector3 n = Vector3.Lerp(prev.FootNormal[i], curr.FootNormal[i], t);
                res.FootNormal[i] = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitY;
                res.LoadG[i] = prev.LoadG[i] + (curr.LoadG[i] - prev.LoadG[i]) * t;
            }
            return res;
        }
    }
}
