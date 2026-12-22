using System;
using System.Numerics;

namespace RustToDust.Core
{
    /// <summary>
    /// Authoritative geometry, physics tuning, and runtime state for the Stade de Tourbillon
    /// rigid-body football easter egg on Sion. Coordinates match
    /// <c>assets/kits/sion/landmarks/stade_tourbillon/stade_pitch_and_field.glb</c> 1:1.
    /// </summary>
    public static class SionStadiumFootball
    {
        public const float CenterX = 1014.924f;
        public const float CenterZ = -161.846f;
        public const float DatumY = 6.25f;
        public const float PitchTurfLocalY = 0.34f;
        public const float PitchSurfaceY = DatumY + PitchTurfLocalY; // 6.59 m

        public static readonly Vector3 UDir = Vector3.Normalize(new Vector3(0.83611f, 0f, 0.54856f));
        public static readonly Vector3 VDir = Vector3.Normalize(new Vector3(-UDir.Z, 0f, UDir.X));
        public static readonly Vector3 PitchCenter = new(CenterX, PitchSurfaceY, CenterZ);

        public const float PitchHalfLength = 52.5f;
        public const float PitchHalfWidth = 34.0f;
        public const float ApronHalfLength = 60.5f;
        public const float ApronHalfWidth = 41.5f;

        public const float BallRadius = 1.1f;
        public const float BallSpawnClearanceY = 0.04f;
        public const float BallDensity = 32.0f;
        public const float BallFriction = 0.55f;
        public const float BallRestitution = 0.72f;
        public const float BallRollingResistance = 0.18f;
        public const float MaxSpeedMps = 38.0f;
        public const float LinearDampingPerSec = 0.22f;
        public const float AngularDampingPerSec = 0.35f;

        // Mech-friendly goalmouth trigger volumes at +-PitchHalfLength along UDir
        public const float GoalMouthHalfWidth = 5.5f;  // 11.0 m total width
        public const float GoalMouthHeight = 5.5f;     // 5.5 m above pitch turf
        public const float GoalMouthDepth = 3.5f;      // 3.5 m deep behind goal line
        public const float RewardDropInsetM = 6.0f;

        public const float OutOfBoundsHalfLength = 68.0f;
        public const float OutOfBoundsHalfWidth = 48.0f;
        public const float OutOfBoundsMinY = 1.5f;
        public const float OutOfBoundsMaxY = 48.0f;

        public static Vector3 GetCenterSpotBallPosition() =>
            new(CenterX, PitchSurfaceY + BallRadius + BallSpawnClearanceY, CenterZ);

        public static Vector3 PitchLocalToWorld(float u, float yRelAboveTurf, float v) =>
            new(
                CenterX + u * UDir.X + v * VDir.X,
                PitchSurfaceY + yRelAboveTurf,
                CenterZ + u * UDir.Z + v * VDir.Z);

        public static void WorldToPitchLocal(Vector3 worldPos, out float u, out float yRel, out float v)
        {
            float dx = worldPos.X - CenterX;
            float dz = worldPos.Z - CenterZ;
            u = dx * UDir.X + dz * UDir.Z;
            v = dx * VDir.X + dz * VDir.Z;
            yRel = worldPos.Y - PitchSurfaceY;
        }

        public static bool IsInsidePitchFootprint(float worldX, float worldZ, float marginM = 2.0f)
        {
            float dx = worldX - CenterX;
            float dz = worldZ - CenterZ;
            float u = MathF.Abs(dx * UDir.X + dz * UDir.Z);
            float v = MathF.Abs(dx * VDir.X + dz * VDir.Z);
            return u <= ApronHalfLength + marginM && v <= ApronHalfWidth + marginM;
        }

        public static bool TryGetGoalHit(Vector3 ballCenter, out int goalSign)
        {
            WorldToPitchLocal(ballCenter, out float u, out float yRel, out float v);
            if (MathF.Abs(v) <= GoalMouthHalfWidth &&
                yRel >= -0.5f &&
                yRel <= GoalMouthHeight + BallRadius * 0.5f)
            {
                if (u >= PitchHalfLength && u <= PitchHalfLength + GoalMouthDepth + BallRadius)
                {
                    goalSign = 1;
                    return true;
                }
                if (u <= -PitchHalfLength && u >= -(PitchHalfLength + GoalMouthDepth + BallRadius))
                {
                    goalSign = -1;
                    return true;
                }
            }
            goalSign = 0;
            return false;
        }

        public static bool IsOutOfBounds(Vector3 ballCenter)
        {
            if (!float.IsFinite(ballCenter.X) || !float.IsFinite(ballCenter.Y) || !float.IsFinite(ballCenter.Z))
            {
                return true;
            }
            if (ballCenter.Y < OutOfBoundsMinY || ballCenter.Y > OutOfBoundsMaxY)
            {
                return true;
            }
            WorldToPitchLocal(ballCenter, out float u, out _, out float v);
            return MathF.Abs(u) > OutOfBoundsHalfLength || MathF.Abs(v) > OutOfBoundsHalfWidth;
        }

        public static Vector3 GetRewardDropPosition(int goalSign)
        {
            float s = goalSign >= 0 ? 1f : -1f;
            return PitchLocalToWorld(s * (PitchHalfLength - RewardDropInsetM), 0f, 0f);
        }

        public static Vector3 GetGoalMouthCenter(int goalSign)
        {
            float s = goalSign >= 0 ? 1f : -1f;
            return PitchLocalToWorld(s * (PitchHalfLength + GoalMouthDepth * 0.4f), GoalMouthHeight * 0.45f, 0f);
        }

        public static string DescribeGoalEnd(int goalSign) =>
            goalSign >= 0 ? "East-End (Tribune Est)" : "West-End (Gradin Kop)";

        /// <summary>
        /// Builds a static CCW outward-wound beveled deck mesh matching the mowed turf
        /// at Y = 6.59 m (flat over [-56..56] x [-37..37], gently ramping down across the
        /// outer track apron [-60.5..60.5] x [-41.5..41.5] to Y = 6.10 m) so both the ball
        /// rolls flush on the visual turf and vehicles drive smoothly onto the pitch.
        /// </summary>
        public static void BuildPitchDeckCollisionMesh(out Vector3[] verts, out int[] indices)
        {
            const float innerHl = 56.0f;
            const float innerHw = 37.0f;
            const float outerHl = ApronHalfLength;
            const float outerHw = ApronHalfWidth;
            const float relOuterBot = 6.10f - PitchSurfaceY; // -0.49 m -> 6.10 m world

            verts = new[]
            {
                // Top flat turf rectangle (0..3) at Y = 6.59 m
                PitchLocalToWorld(-innerHl, 0f, -innerHw),       // 0
                PitchLocalToWorld(innerHl, 0f, -innerHw),        // 1
                PitchLocalToWorld(innerHl, 0f, innerHw),         // 2
                PitchLocalToWorld(-innerHl, 0f, innerHw),        // 3
                // Outer apron skirt base (4..7) at Y = 6.10 m
                PitchLocalToWorld(-outerHl, relOuterBot, -outerHw), // 4
                PitchLocalToWorld(outerHl, relOuterBot, -outerHw),  // 5
                PitchLocalToWorld(outerHl, relOuterBot, outerHw),   // 6
                PitchLocalToWorld(-outerHl, relOuterBot, outerHw),  // 7
            };

            indices = new[]
            {
                // Flat turf top (+Y)
                0, 3, 2, 0, 2, 1,
                // Bottom (-Y)
                4, 5, 6, 4, 6, 7,
                // 4 beveled ramp aprons (outward + upward normals)
                0, 1, 5, 0, 5, 4, // -V apron
                2, 3, 7, 2, 7, 6, // +V apron
                3, 0, 4, 3, 4, 7, // -U apron
                1, 2, 6, 1, 6, 5, // +U apron
            };
        }
    }

    public sealed class StadiumFootballState
    {
        public bool Enabled { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
        public float PrevPosX { get; set; }
        public float PrevPosY { get; set; }
        public float PrevPosZ { get; set; }
        public float RotX { get; set; }
        public float RotY { get; set; }
        public float RotZ { get; set; }
        public float RotW { get; set; } = 1f;
        public float PrevRotX { get; set; }
        public float PrevRotY { get; set; }
        public float PrevRotZ { get; set; }
        public float PrevRotW { get; set; } = 1f;
        public float VelX { get; set; }
        public float VelY { get; set; }
        public float VelZ { get; set; }
        public int LastTouchedByEntityId { get; set; } = -1;
        public float LastTouchTime { get; set; }
        public bool GoalScoredThisMatch { get; set; }
        public int LastScoringGoalSign { get; set; }
        public long PoseVersion { get; set; }

        public Vector3 Position => new(PosX, PosY, PosZ);
        public Quaternion Rotation => new(RotX, RotY, RotZ, RotW);
        public Vector3 Velocity => new(VelX, VelY, VelZ);

        public void ResetToCenter(bool clearGoalFlag = true)
        {
            Vector3 c = SionStadiumFootball.GetCenterSpotBallPosition();
            PosX = PrevPosX = c.X;
            PosY = PrevPosY = c.Y;
            PosZ = PrevPosZ = c.Z;
            RotX = PrevRotX = 0f;
            RotY = PrevRotY = 0f;
            RotZ = PrevRotZ = 0f;
            RotW = PrevRotW = 1f;
            VelX = 0f;
            VelY = 0f;
            VelZ = 0f;
            LastTouchedByEntityId = -1;
            LastTouchTime = 0f;
            if (clearGoalFlag)
            {
                GoalScoredThisMatch = false;
                LastScoringGoalSign = 0;
            }
            PoseVersion++;
        }

        public void ApplyPose(Vector3 pos, Quaternion rot, Vector3 vel, bool snapPrev = false)
        {
            if (snapPrev)
            {
                PrevPosX = pos.X;
                PrevPosY = pos.Y;
                PrevPosZ = pos.Z;
                PrevRotX = rot.X;
                PrevRotY = rot.Y;
                PrevRotZ = rot.Z;
                PrevRotW = rot.W;
            }
            else
            {
                PrevPosX = PosX;
                PrevPosY = PosY;
                PrevPosZ = PosZ;
                PrevRotX = RotX;
                PrevRotY = RotY;
                PrevRotZ = RotZ;
                PrevRotW = RotW;
            }
            PosX = pos.X;
            PosY = pos.Y;
            PosZ = pos.Z;
            RotX = rot.X;
            RotY = rot.Y;
            RotZ = rot.Z;
            RotW = rot.W;
            VelX = vel.X;
            VelY = vel.Y;
            VelZ = vel.Z;
            PoseVersion++;
        }
    }
}
