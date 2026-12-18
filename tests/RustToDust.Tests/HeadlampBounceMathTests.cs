using System;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class HeadlampBounceMathTests
{
    [Fact]
    public void ComputeNightStrength_TurnsOffInDaylightAndRampsSmoothly()
    {
        Assert.Equal(0f, HeadlampBounceMath.ComputeNightStrength(0.0f));
        Assert.Equal(0f, HeadlampBounceMath.ComputeNightStrength(0.35f));
        Assert.Equal(0.5f, HeadlampBounceMath.ComputeNightStrength(0.60f), 4);
        Assert.Equal(1f, HeadlampBounceMath.ComputeNightStrength(0.85f));
        Assert.Equal(1f, HeadlampBounceMath.ComputeNightStrength(1.0f));
    }

    [Fact]
    public void ComputeTarget_DaylightProducesStrictZeroOutputEvenWhenFacingWall()
    {
        var cover = new[]
        {
            new ArenaBoxSpec(0f, 5f, 15f, 4f, 6f, 1f, IsBoundary: false)
        };
        var origin = new Vector3(0f, 3f, 0f);
        var dir = new Vector3(0f, 0f, 1f);

        foreach (float nf in new[] { 0.0f, 0.2f, 0.35f })
        {
            HeadlampBounceTarget target = HeadlampBounceMath.ComputeTarget(origin, dir, nf, null, null, cover);
            Assert.False(target.HasHit);
            Assert.Equal(0f, target.TargetEnergy);
        }
    }

    [Fact]
    public void ComputeTarget_PullsBack18TenthsAlongNegBeamAndRespectsGroundClearance()
    {
        // Wall face at Z = 20 - 1 = 19m from origin Z = 0
        var cover = new[]
        {
            new ArenaBoxSpec(0f, 5f, 20f, 6f, 8f, 1f, IsBoundary: false)
        };
        var origin = new Vector3(0f, 4f, 0f);
        var dir = Vector3.Normalize(new Vector3(0f, 0f, 1f));

        HeadlampBounceTarget wallHit = HeadlampBounceMath.ComputeTarget(origin, dir, 1.0f, null, null, cover);
        Assert.True(wallHit.HasHit);
        Assert.InRange(wallHit.HitDistance, 18.99f, 19.01f);
        Assert.InRange(wallHit.BouncePosition.Z, 19f - HeadlampBounceMath.PullbackMeters - 0.02f, 19f - HeadlampBounceMath.PullbackMeters + 0.02f);
        Assert.True(wallHit.TargetEnergy > 1.5f);
        Assert.InRange(wallHit.TargetRange, HeadlampBounceMath.MinBounceRangeM, HeadlampBounceMath.MaxBounceRangeM);

        // Aim downward at terrain so pullback position stays at least GroundClearanceMeters above terrain
        var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
        float groundY = terrain.SampleHeight(0f, 0f);
        var lowOrigin = new Vector3(0f, groundY + 2.5f, 0f);
        var downDir = Vector3.Normalize(new Vector3(0f, -0.25f, 1f));

        HeadlampBounceTarget groundHit = HeadlampBounceMath.ComputeTarget(lowOrigin, downDir, 1.0f, terrain, null, null);
        Assert.True(groundHit.HasHit);
        float terrainAtBounce = terrain.SampleHeight(groundHit.BouncePosition.X, groundHit.BouncePosition.Z);
        Assert.True(
            groundHit.BouncePosition.Y >= terrainAtBounce + HeadlampBounceMath.GroundClearanceMeters - 1e-4f,
            $"Expected bounce Y ({groundHit.BouncePosition.Y}) >= terrain ({terrainAtBounce}) + {HeadlampBounceMath.GroundClearanceMeters}");
    }

    [Fact]
    public void ComputeTarget_DistanceAttenuationMonotonicAndZeroAtMaxRange()
    {
        var origin = new Vector3(0f, 4f, 0f);
        var dir = Vector3.UnitZ;

        float prevEnergy = float.PositiveInfinity;
        foreach (float wallCenterZ in new[] { 8f, 22f, 45f, 65f })
        {
            var cover = new[] { new ArenaBoxSpec(0f, 4f, wallCenterZ, 4f, 6f, 0.5f, false) };
            HeadlampBounceTarget t = HeadlampBounceMath.ComputeTarget(origin, dir, 1.0f, null, null, cover);
            Assert.True(t.HasHit);
            Assert.True(t.TargetEnergy < prevEnergy, $"Expected energy at Z={wallCenterZ} ({t.TargetEnergy}) < previous ({prevEnergy})");
            prevEnergy = t.TargetEnergy;
        }

        Assert.Equal(0f, HeadlampBounceMath.ComputeDistanceFalloff(HeadlampBounceMath.MaxRaycastDistanceM), 5);
    }

    [Fact]
    public void ComputeTarget_SkyMissFadesDampedEnergySmoothlyToZero()
    {
        var terrain = TerrainField.Generate(42UL, Array.Empty<ArenaBoxSpec>());
        float groundY = terrain.SampleHeight(0f, 0f);
        var origin = new Vector3(0f, groundY + 4f, 0f);
        var skyDir = Vector3.Normalize(new Vector3(0f, 0.6f, 0.8f));

        HeadlampBounceTarget skyTarget = HeadlampBounceMath.ComputeTarget(origin, skyDir, 1.0f, terrain, null, null);
        Assert.False(skyTarget.HasHit);
        Assert.Equal(0f, skyTarget.TargetEnergy);

        Vector3 pos = new(10f, groundY + 2f, 10f);
        float energy = 2.4f;
        bool primed = true;
        float prev = energy;
        for (int i = 0; i < 60; i++)
        {
            HeadlampBounceMath.StepDamped(ref pos, ref energy, ref primed, in skyTarget, 1f / 60f);
            Assert.True(float.IsFinite(energy) && energy >= 0f && energy <= prev);
            prev = energy;
        }
        Assert.Equal(0f, energy);
    }

    [Fact]
    public void StepDamped_ConvergesMonotonicallyWithoutOvershoot()
    {
        var cover = new[] { new ArenaBoxSpec(0f, 4f, 20f, 5f, 6f, 1f, false) };
        var origin = new Vector3(0f, 4f, 0f);
        HeadlampBounceTarget target = HeadlampBounceMath.ComputeTarget(origin, Vector3.UnitZ, 1.0f, null, null, cover);
        Assert.True(target.HasHit);

        Vector3 pos = Vector3.Zero;
        float energy = 0f;
        bool primed = false;

        // First step snaps primed position and begins ramping energy without overshoot
        HeadlampBounceMath.StepDamped(ref pos, ref energy, ref primed, in target, 1f / 60f);
        Assert.True(primed);
        Assert.Equal(target.BouncePosition, pos);
        Assert.InRange(energy, 0.01f, target.TargetEnergy);

        // Move target laterally and verify monotonic distance + energy convergence across varying dt
        var shiftedCover = new[] { new ArenaBoxSpec(6f, 4f, 28f, 5f, 6f, 1f, false) };
        HeadlampBounceTarget shiftedTarget = HeadlampBounceMath.ComputeTarget(
            origin,
            Vector3.Normalize(new Vector3(6f, 0f, 28f)),
            1.0f,
            null,
            null,
            shiftedCover);

        float prevDist = Vector3.Distance(pos, shiftedTarget.BouncePosition);
        for (int i = 0; i < 45; i++)
        {
            HeadlampBounceMath.StepDamped(ref pos, ref energy, ref primed, in shiftedTarget, 1f / 60f);
            float d = Vector3.Distance(pos, shiftedTarget.BouncePosition);
            Assert.True(float.IsFinite(d) && d <= prevDist + 1e-5f);
            Assert.True(float.IsFinite(energy) && energy >= 0f && energy <= HeadlampBounceMath.PeakBounceEnergy);
            prevDist = d;
        }
        Assert.True(prevDist < 0.05f, $"Expected damped position to converge within 5cm, residual={prevDist}");
    }
}
