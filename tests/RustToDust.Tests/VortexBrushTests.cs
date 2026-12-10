using System;
using System.Numerics;
using System.Runtime.InteropServices;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class VortexBrushTests
{
    [Fact]
    public void GpuVortexBrush_MatchesStd430Layout64Bytes()
    {
        Assert.Equal(64, VortexBrushPool.VortexStrideBytes);
        Assert.Equal(64, Marshal.SizeOf<GpuVortexBrush>());
        Assert.Equal(0, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.PosAX)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.BoundRadius)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.EndOrAxisX)).ToInt32());
        Assert.Equal(28, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.RingMajorR)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.Gamma)).ToInt32());
        Assert.Equal(44, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.AxialOrRadialVel)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.TypeBits)).ToInt32());
        Assert.Equal(60, Marshal.OffsetOf<GpuVortexBrush>(nameof(GpuVortexBrush.Weight)).ToInt32());
    }

    [Fact]
    public void VortexBrushPool_AnalyticalRingDriftAndZeroDecayLimit_AreExact()
    {
        var pool = new VortexBrushPool();

        Assert.True(pool.SpawnRing(
            center0: new Vector3(10f, 2f, -4f),
            axis: new Vector3(0f, 3f, 0f), // unnormalized on input
            majorRadius0: 2.0f,
            radialVel: 4.0f,
            driftVel: 2.5f,
            gamma: 42f,
            coreEpsilon: 1.5f,
            decayRate: 0.5f,
            lifetime: 4.0f,
            priority: 10));

        // Zero-decay Ring (k = 0 -> tauInt == tau)
        Assert.True(pool.SpawnRing(
            center0: Vector3.Zero,
            axis: Vector3.UnitY,
            majorRadius0: 1.5f,
            radialVel: 1.0f,
            driftVel: 2.0f,
            gamma: 20f,
            coreEpsilon: 1.0f,
            decayRate: 0f,
            lifetime: 4.0f,
            priority: 8));

        for (int i = 0; i < 60; i++)
        {
            pool.Step(1f / 60f);
        }

        Span<GpuVortexBrush> brushes = stackalloc GpuVortexBrush[VortexBrushPool.MaxVortexBrushes];
        int count = pool.CopyBrushes(brushes);
        Assert.Equal(2, count);

        float expectedTauInt = (1f - MathF.Exp(-0.5f * 1.0f)) / 0.5f;
        ref readonly GpuVortexBrush decayed = ref brushes[0];
        Assert.Equal(VortexBrushPool.TypeRing, decayed.TypeBits);
        Assert.Equal(0f, decayed.EndOrAxisX, 1e-5f);
        Assert.Equal(1f, decayed.EndOrAxisY, 1e-5f);
        Assert.Equal(0f, decayed.EndOrAxisZ, 1e-5f);
        Assert.Equal(expectedTauInt, decayed.TauInt, 1e-3f);
        Assert.Equal(2f + 2.5f * expectedTauInt, decayed.PosAY, 1e-2f);
        Assert.Equal(2.0f + 4.0f * expectedTauInt, decayed.RingMajorR, 1e-2f);
        Assert.True(decayed.BoundRadius >= decayed.RingMajorR + 4.5f);

        ref readonly GpuVortexBrush linear = ref brushes[1];
        Assert.Equal(1.0f, linear.TauInt, 1e-3f);
        Assert.Equal(2.0f, linear.PosAY, 1e-2f);
        Assert.Equal(2.5f, linear.RingMajorR, 1e-2f);
    }

    [Fact]
    public void VortexBrushPool_DeterministicEvictionAnd500TickSweep_ZeroNaNOrInf()
    {
        var pool = new VortexBrushPool();
        byte[] snapshotBytes = new byte[VortexBrushPool.MaxVortexBrushes * VortexBrushPool.VortexStrideBytes];
        Span<GpuVortexBrush> brushes = stackalloc GpuVortexBrush[VortexBrushPool.MaxVortexBrushes];

        // Fill all 48 slots with low-priority Tubes
        for (int i = 0; i < VortexBrushPool.MaxVortexBrushes; i++)
        {
            bool spawned = pool.SpawnTube(
                posA: new Vector3(i * 4f, 5f, 0f),
                posB: new Vector3(i * 4f, 5f, -3f),
                gamma: 14f,
                coreEpsilon: 0.75f,
                axialVel: -6f,
                decayRate: 0.4f,
                lifetime: 1.5f,
                priority: 4);
            Assert.True(spawned);
        }
        Assert.Equal(VortexBrushPool.MaxVortexBrushes, pool.ActiveCount);

        // Lower-priority brush must NOT evict priority-4 slots
        Assert.False(pool.SpawnTube(
            posA: Vector3.Zero,
            posB: new Vector3(0f, 0f, -2f),
            gamma: 10f,
            coreEpsilon: 0.5f,
            axialVel: -3f,
            decayRate: 0.5f,
            lifetime: 1f,
            priority: 2));

        // High-priority Ring MUST evict cleanly without exceeding 48 slots
        Assert.True(pool.SpawnRing(
            center0: new Vector3(0f, 1f, 0f),
            axis: Vector3.UnitY,
            majorRadius0: 2.0f,
            radialVel: 4.2f,
            driftVel: 2.4f,
            gamma: 42f,
            coreEpsilon: 1.6f,
            decayRate: 0.55f,
            lifetime: 3.6f,
            priority: 10));
        Assert.Equal(VortexBrushPool.MaxVortexBrushes, pool.ActiveCount);

        // Reject degenerate/non-finite inputs cleanly
        Assert.False(pool.SpawnTube(Vector3.Zero, Vector3.Zero, 14f, 0.75f, -6f, 0.4f, 1f));
        Assert.False(pool.SpawnRing(new Vector3(float.NaN, 0f, 0f), Vector3.UnitY, 2f, 1f, 1f, 10f, 1f, 0.5f, 1f));

        // Step 500 ticks (~8.33s) while periodically spawning brushes and verifying zero NaN/Inf + byte parity
        for (int tick = 0; tick < 500; tick++)
        {
            if (tick % 20 == 0 && tick < 300)
            {
                pool.SpawnTube(
                    posA: new Vector3(tick, 3f, 0f),
                    posB: new Vector3(tick, 3f, -2.5f),
                    gamma: 14f,
                    coreEpsilon: 0.75f,
                    axialVel: -6f,
                    decayRate: 0.4f,
                    lifetime: 0.95f,
                    priority: 4);
            }

            pool.Step(1f / 60f);

            int packedCount = pool.CopySnapshot(snapshotBytes);
            int typedCount = pool.CopyBrushes(brushes);
            Assert.Equal(packedCount, typedCount);
            Assert.InRange(packedCount, 0, VortexBrushPool.MaxVortexBrushes);

            var byteBrushes = MemoryMarshal.Cast<byte, GpuVortexBrush>(snapshotBytes.AsSpan(0, packedCount * VortexBrushPool.VortexStrideBytes));
            for (int k = 0; k < packedCount; k++)
            {
                AssertFiniteBrush(in brushes[k]);
                Assert.Equal(brushes[k].PosAX, byteBrushes[k].PosAX);
                Assert.Equal(brushes[k].TauInt, byteBrushes[k].TauInt);
                Assert.Equal(brushes[k].TypeBits, byteBrushes[k].TypeBits);
                Assert.Equal(brushes[k].Weight, byteBrushes[k].Weight);
            }
        }

        // All brushes must have expired after 8.33s (max lifetime 3.6s, last spawn at tick 280 = 4.67s + 0.95s)
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.CopySnapshot(snapshotBytes));
    }

    [Fact]
    public void VortexBrushPool_CopySnapshot_RejectsUndersizedBuffer_AndTracksRecentTubes()
    {
        var pool = new VortexBrushPool();
        Assert.True(pool.SpawnTube(new Vector3(1f, 2f, 3f), new Vector3(1f, 2f, 1f), 14f, 0.75f, -6f, 0.4f, 0.95f));
        Assert.True(pool.HasRecentTubeNear(new Vector3(2f, 2f, 3f), maxDistance: 2.5f, maxAgeSec: 0.12f));
        Assert.False(pool.HasRecentTubeNear(new Vector3(10f, 2f, 3f), maxDistance: 2.5f, maxAgeSec: 0.12f));

        byte[] tiny = new byte[32];
        Assert.Throws<ArgumentException>(() => pool.CopySnapshot(tiny));

        pool.ClearAll();
        Assert.Equal(0, pool.ActiveCount);
        Assert.False(pool.HasRecentTubeNear(new Vector3(1f, 2f, 3f), maxDistance: 5f, maxAgeSec: 1f));
    }

    [Fact]
    public void VortexBrushPool_PacksPriorityAndFreshestFirst_PreservesSlotDeterminism()
    {
        var pool = new VortexBrushPool();

        // Spawn low-priority brush first (slot 0)
        Assert.True(pool.SpawnRing(
            center0: new Vector3(10f, 1f, 0f),
            axis: Vector3.UnitY,
            majorRadius0: 1.5f,
            radialVel: 0f,
            driftVel: 0f,
            gamma: 10f,
            coreEpsilon: 0.5f,
            decayRate: 0f,
            lifetime: 4.0f,
            priority: 2));

        // Spawn equal-priority older brush (slot 1)
        Assert.True(pool.SpawnRing(
            center0: new Vector3(20f, 1f, 0f),
            axis: Vector3.UnitY,
            majorRadius0: 1.5f,
            radialVel: 0f,
            driftVel: 0f,
            gamma: 20f,
            coreEpsilon: 0.5f,
            decayRate: 0f,
            lifetime: 4.0f,
            priority: 8));

        // Age both so slot 1 is older than the upcoming equal-priority brush
        pool.Step(0.5f);

        // Spawn equal-priority fresher brush (slot 2)
        Assert.True(pool.SpawnRing(
            center0: new Vector3(30f, 1f, 0f),
            axis: Vector3.UnitY,
            majorRadius0: 1.5f,
            radialVel: 0f,
            driftVel: 0f,
            gamma: 30f,
            coreEpsilon: 0.5f,
            decayRate: 0f,
            lifetime: 4.0f,
            priority: 8));

        // Spawn highest-priority brush last (slot 3)
        Assert.True(pool.SpawnRing(
            center0: new Vector3(40f, 1f, 0f),
            axis: Vector3.UnitY,
            majorRadius0: 1.5f,
            radialVel: 0f,
            driftVel: 0f,
            gamma: 40f,
            coreEpsilon: 0.5f,
            decayRate: 0f,
            lifetime: 4.0f,
            priority: 10));

        pool.Step(0f);

        Span<GpuVortexBrush> brushes = stackalloc GpuVortexBrush[VortexBrushPool.MaxVortexBrushes];
        int count = pool.CopyBrushes(brushes);
        Assert.Equal(4, count);
        Assert.Equal(40f, brushes[0].Gamma, 1e-4f); // priority 10 first
        Assert.Equal(30f, brushes[1].Gamma, 1e-4f); // priority 8, freshest second
        Assert.Equal(20f, brushes[2].Gamma, 1e-4f); // priority 8, older third
        Assert.Equal(10f, brushes[3].Gamma, 1e-4f); // priority 2 last
    }

    private static void AssertFiniteBrush(in GpuVortexBrush b)
    {
        Assert.True(float.IsFinite(b.PosAX) && float.IsFinite(b.PosAY) && float.IsFinite(b.PosAZ));
        Assert.True(float.IsFinite(b.BoundRadius) && b.BoundRadius > 0f);
        Assert.True(float.IsFinite(b.EndOrAxisX) && float.IsFinite(b.EndOrAxisY) && float.IsFinite(b.EndOrAxisZ));
        Assert.True(float.IsFinite(b.RingMajorR) && b.RingMajorR >= 0f);
        Assert.True(float.IsFinite(b.Gamma) && float.IsFinite(b.CoreEpsilon) && b.CoreEpsilon > 0f);
        Assert.True(float.IsFinite(b.TauInt) && b.TauInt >= 0f);
        Assert.True(float.IsFinite(b.AxialOrRadialVel));
        Assert.True(b.TypeBits is VortexBrushPool.TypeRing or VortexBrushPool.TypeTube);
        Assert.True(float.IsFinite(b.AgeNorm) && b.AgeNorm >= 0f && b.AgeNorm <= 1f);
        Assert.True(float.IsFinite(b.Weight) && b.Weight > 0f);
    }
}
