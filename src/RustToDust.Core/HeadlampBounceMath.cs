using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core;

/// <summary>
/// Resolved analytic headlamp bounce placement before exponential damping.
/// </summary>
public readonly record struct HeadlampBounceTarget(
    bool HasHit,
    float HitDistance,
    Vector3 BouncePosition,
    float TargetEnergy,
    float TargetRange);

/// <summary>
/// Pure zero-GC math and analytical scene raycast for the local player mech's
/// fake-bounce headlamp OmniLight3D and local-rig spill fill.
/// </summary>
public static class HeadlampBounceMath
{
    public const float MaxRaycastDistanceM = 72f;
    public const float PullbackMeters = 1.8f;
    public const float GroundClearanceMeters = 0.6f;
    public const float PeakBounceEnergy = 3.2f;
    public const float MinBounceRangeM = 18f;
    public const float MaxBounceRangeM = 26f;
    public const float SpillAheadMeters = 2.2f;
    public const float SpillEnergy = 1.35f;
    public const float PositionDampRate = 18f;
    public const float EnergyDampRate = 12f;

    public static float ComputeNightStrength(float nightFactor)
    {
        float t = Math.Clamp((nightFactor - 0.35f) / (0.85f - 0.35f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static float ComputeDistanceFalloff(float hitDistanceM)
    {
        if (hitDistanceM <= 0f)
        {
            return 1f;
        }
        float norm = Math.Clamp(hitDistanceM / MaxRaycastDistanceM, 0f, 1f);
        return MathF.Pow(1f - norm, 1.25f);
    }

    public static float ComputeBounceRange(float hitDistanceM)
    {
        return Math.Clamp(MinBounceRangeM + MathF.Max(0f, hitDistanceM) * 0.14f, MinBounceRangeM, MaxBounceRangeM);
    }

    public static bool TryRaycastScene(
        Vector3 origin,
        Vector3 beamDir,
        TerrainField? terrain,
        SionCityDestructionState? sionCity,
        IReadOnlyList<ArenaBoxSpec>? coverBoxes,
        out float hitDistance)
    {
        hitDistance = MaxRaycastDistanceM;
        float lenSq = beamDir.LengthSquared();
        if (lenSq < 1e-8f)
        {
            return false;
        }

        Vector3 dir = beamDir / MathF.Sqrt(lenSq);
        bool hitAny = false;
        float bestDist = MaxRaycastDistanceM;

        if (terrain is not null &&
            terrain.Raycast(
                origin.X, origin.Y, origin.Z,
                dir.X, dir.Y, dir.Z,
                bestDist,
                out _, out _, out _, out float tTerrain) &&
            tTerrain >= 0f &&
            tTerrain < bestDist)
        {
            bestDist = tTerrain;
            hitAny = true;
        }

        if (sionCity is not null &&
            sionCity.TryRaycastBuildings(
                origin.X, origin.Y, origin.Z,
                dir.X, dir.Y, dir.Z,
                bestDist,
                out float tBuilding,
                decodeColdTiles: false) &&
            tBuilding >= 0f &&
            tBuilding < bestDist)
        {
            bestDist = tBuilding;
            hitAny = true;
        }

        if (coverBoxes is not null && coverBoxes.Count > 0)
        {
            for (int i = 0; i < coverBoxes.Count; i++)
            {
                ArenaBoxSpec box = coverBoxes[i];
                var min = new Vector3(box.X - box.HalfX, box.Y - box.HalfY, box.Z - box.HalfZ);
                var max = new Vector3(box.X + box.HalfX, box.Y + box.HalfY, box.Z + box.HalfZ);
                if (SionCityDestructionState.TryRaycastAabb(
                        origin.X, origin.Y, origin.Z,
                        dir.X, dir.Y, dir.Z,
                        bestDist,
                        min, max,
                        out float tBox, out _) &&
                    tBox >= 0f &&
                    tBox < bestDist)
                {
                    bestDist = tBox;
                    hitAny = true;
                }
            }
        }

        hitDistance = bestDist;
        return hitAny;
    }

    public static HeadlampBounceTarget ComputeTarget(
        Vector3 origin,
        Vector3 beamDir,
        float nightFactor,
        TerrainField? terrain,
        SionCityDestructionState? sionCity,
        IReadOnlyList<ArenaBoxSpec>? coverBoxes)
    {
        float nightStrength = ComputeNightStrength(nightFactor);
        if (nightStrength <= 0.001f)
        {
            return new HeadlampBounceTarget(false, 0f, origin, 0f, MinBounceRangeM);
        }

        if (!TryRaycastScene(origin, beamDir, terrain, sionCity, coverBoxes, out float hitDist))
        {
            return new HeadlampBounceTarget(false, MaxRaycastDistanceM, origin, 0f, MinBounceRangeM);
        }

        Vector3 dir = Vector3.Normalize(beamDir);
        float placedDist = MathF.Max(0f, hitDist - PullbackMeters);
        Vector3 bouncePos = origin + dir * placedDist;

        if (terrain is not null)
        {
            float minY = terrain.SampleHeight(bouncePos.X, bouncePos.Z) + GroundClearanceMeters;
            if (bouncePos.Y < minY)
            {
                bouncePos.Y = minY;
            }
        }
        else
        {
            float hitY = origin.Y + dir.Y * hitDist;
            if (bouncePos.Y < hitY + GroundClearanceMeters)
            {
                bouncePos.Y = hitY + GroundClearanceMeters;
            }
        }

        float falloff = ComputeDistanceFalloff(hitDist);
        float energy = PeakBounceEnergy * nightStrength * falloff;
        float range = ComputeBounceRange(hitDist);
        return new HeadlampBounceTarget(true, hitDist, bouncePos, energy, range);
    }

    public static void StepDamped(
        ref Vector3 currentPos,
        ref float currentEnergy,
        ref bool primed,
        in HeadlampBounceTarget target,
        float dt)
    {
        float clampedDt = float.IsFinite(dt) ? Math.Clamp(dt, 0f, 0.25f) : 0f;
        float posAlpha = 1f - MathF.Exp(-PositionDampRate * clampedDt);
        float energyAlpha = 1f - MathF.Exp(-EnergyDampRate * clampedDt);

        if (target.HasHit)
        {
            if (!primed)
            {
                currentPos = target.BouncePosition;
                primed = true;
            }
            else
            {
                currentPos = Vector3.Lerp(currentPos, target.BouncePosition, posAlpha);
            }
            currentEnergy += (target.TargetEnergy - currentEnergy) * energyAlpha;
        }
        else
        {
            currentEnergy += (0f - currentEnergy) * energyAlpha;
            if (currentEnergy < 0.005f)
            {
                currentEnergy = 0f;
            }
        }
    }
}
