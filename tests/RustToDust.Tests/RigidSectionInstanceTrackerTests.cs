using System;
using System.Numerics;
using System.Runtime.InteropServices;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class RigidSectionInstanceTrackerTests
{
    [Fact]
    public void GpuRigidSectionInstance_Is128Bytes_WithStd430Offsets()
    {
        Assert.Equal(128, Marshal.SizeOf<GpuRigidSectionInstance>());
        Assert.Equal(0, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.CurrRow0)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.CurrRow1)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.CurrRow2)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.PrevRow0)));
        Assert.Equal(64, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.PrevRow1)));
        Assert.Equal(80, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.PrevRow2)));
        Assert.Equal(96, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.CustomData)));
        Assert.Equal(112, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.ArchIdx)));
        Assert.Equal(116, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.SectionId)));
        Assert.Equal(120, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.Flags)));
        Assert.Equal(124, (int)Marshal.OffsetOf<GpuRigidSectionInstance>(nameof(GpuRigidSectionInstance.Reserved)));
    }

    [Fact]
    public void Spawn_InitializesPrevEqualToCurr_ForZeroFirstFrameVelocity()
    {
        var tracker = new RigidSectionTransformTracker(16);
        var xform = Matrix4x4.CreateTranslation(12f, 3.5f, -7f);

        tracker.ApplyUpdates(new[]
        {
            new RigidSectionTransformUpdate(sectionId: 42u, archetypeIndex: 3u, transform: xform, customData: new Vector4(0.8f, 0.4f, 0.2f, 1f), flags: 5u)
        });

        Assert.Equal(1, tracker.Count);
        Assert.True(tracker.IsDirty);
        Assert.True(tracker.TryGetInstance(42u, out GpuRigidSectionInstance inst));
        Assert.Equal(inst.CurrRow0, inst.PrevRow0);
        Assert.Equal(inst.CurrRow1, inst.PrevRow1);
        Assert.Equal(inst.CurrRow2, inst.PrevRow2);
        Assert.Equal(3u, inst.ArchIdx);
        Assert.Equal(42u, inst.SectionId);
        Assert.Equal(5u, inst.Flags);
        Assert.Equal(new Vector4(0.8f, 0.4f, 0.2f, 1f), inst.CustomData);
    }

    [Fact]
    public void ContinuousMove_PreservesOldCurrInPrev_AndTeleportResetsZeroVelocity()
    {
        var tracker = new RigidSectionTransformTracker(16);
        var posA = Matrix4x4.CreateTranslation(1f, 2f, 3f);
        var posB = Matrix4x4.CreateTranslation(5f, 6f, 7f);
        var posC = Matrix4x4.CreateTranslation(50f, 10f, -20f);

        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(1u, 0u, posA) });
        tracker.CommitFrame();

        // Continuous motion: prev == posA, curr == posB
        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(1u, 0u, posB) });
        Assert.True(tracker.TryGetInstance(1u, out GpuRigidSectionInstance moved));
        Assert.Equal(new Vector4(1f, 0f, 0f, 5f), moved.CurrRow0);
        Assert.Equal(new Vector4(0f, 1f, 0f, 6f), moved.CurrRow1);
        Assert.Equal(new Vector4(0f, 0f, 1f, 7f), moved.CurrRow2);
        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), moved.PrevRow0);
        Assert.Equal(new Vector4(0f, 1f, 0f, 2f), moved.PrevRow1);
        Assert.Equal(new Vector4(0f, 0f, 1f, 3f), moved.PrevRow2);

        // Teleport: prev == posC == curr
        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(1u, 0u, posC, teleport: true) });
        Assert.True(tracker.TryGetInstance(1u, out GpuRigidSectionInstance jumped));
        Assert.Equal(jumped.CurrRow0, jumped.PrevRow0);
        Assert.Equal(jumped.CurrRow1, jumped.PrevRow1);
        Assert.Equal(jumped.CurrRow2, jumped.PrevRow2);
        Assert.Equal(50f, jumped.CurrRow0.W);
        Assert.Equal(10f, jumped.CurrRow1.W);
        Assert.Equal(-20f, jumped.CurrRow2.W);
    }

    [Fact]
    public void CommitFrame_LatchesPrevToCurr_SoStationarySectionEmitsZeroVelocityNextFrame()
    {
        var tracker = new RigidSectionTransformTracker(16);
        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(7u, 2u, Matrix4x4.CreateTranslation(0f, 0f, 0f)) });
        tracker.CommitFrame();
        Assert.False(tracker.IsDirty);

        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(7u, 2u, Matrix4x4.CreateTranslation(4f, 0f, 0f)) });
        Assert.True(tracker.IsDirty);

        // Snapshot frame N (moving): bytes contain prev=(0,0,0), curr=(4,0,0); CommitFrame latches prev=(4,0,0) and stays dirty for next frame's zero-velocity upload
        int count = tracker.SnapshotBytesAndCommit(out byte[] frameNBytes, out bool frameNDirty);
        Assert.Equal(1, count);
        Assert.True(frameNDirty);
        GpuRigidSectionInstance uploadedFrameN = MemoryMarshal.Read<GpuRigidSectionInstance>(frameNBytes);
        Assert.Equal(4f, uploadedFrameN.CurrRow0.W);
        Assert.Equal(0f, uploadedFrameN.PrevRow0.W);

        // After CommitFrame(), CPU tracker has prev == curr == 4 and is dirty once so GPU receives stationary state
        Assert.True(tracker.IsDirty);
        Assert.True(tracker.TryGetInstance(7u, out GpuRigidSectionInstance afterCommit));
        Assert.Equal(afterCommit.CurrRow0, afterCommit.PrevRow0);

        // Next frame with no updates uploads prev == curr == 4, then clears dirty
        int count2 = tracker.SnapshotBytesAndCommit(out byte[] frameN1Bytes, out bool frameN1Dirty);
        Assert.Equal(1, count2);
        Assert.True(frameN1Dirty);
        GpuRigidSectionInstance uploadedFrameN1 = MemoryMarshal.Read<GpuRigidSectionInstance>(frameN1Bytes);
        Assert.Equal(4f, uploadedFrameN1.CurrRow0.W);
        Assert.Equal(4f, uploadedFrameN1.PrevRow0.W);
        Assert.False(tracker.IsDirty);
    }

    [Fact]
    public void TrySnapshotDirtyBytes_WhenNotDirtyAfterCommit_ReturnsFalseWithZeroHeapAllocation()
    {
        var tracker = new RigidSectionTransformTracker(16);
        tracker.ApplyUpdates(new[] { new RigidSectionTransformUpdate(9u, 1u, Matrix4x4.CreateTranslation(2f, 3f, 4f)) });
        tracker.CommitFrame();
        Assert.False(tracker.IsDirty);

        // Warm JIT before measuring per-thread allocations
        _ = tracker.TrySnapshotDirtyBytes(out _, out _);
        _ = tracker.SnapshotBytesAndCommit(out _, out _);

        long beforeTry = GC.GetAllocatedBytesForCurrentThread();
        bool dirtyTry = tracker.TrySnapshotDirtyBytes(out byte[] bytesTry, out int countTry);
        long afterTry = GC.GetAllocatedBytesForCurrentThread();

        Assert.False(dirtyTry);
        Assert.Equal(1, countTry);
        Assert.Same(Array.Empty<byte>(), bytesTry);
        Assert.Equal(0L, afterTry - beforeTry);

        long beforeSnap = GC.GetAllocatedBytesForCurrentThread();
        int countSnap = tracker.SnapshotBytesAndCommit(out byte[] bytesSnap, out bool hadChangesSnap);
        long afterSnap = GC.GetAllocatedBytesForCurrentThread();

        Assert.False(hadChangesSnap);
        Assert.Equal(1, countSnap);
        Assert.Same(Array.Empty<byte>(), bytesSnap);
        Assert.Equal(0L, afterSnap - beforeSnap);
    }

    [Fact]
    public void ClearMissing_RemovesAbsentSections_AndPreservesRemaining()
    {
        var tracker = new RigidSectionTransformTracker(16);
        tracker.ApplyUpdates(new[]
        {
            new RigidSectionTransformUpdate(10u, 0u, Matrix4x4.CreateTranslation(1f, 0f, 0f)),
            new RigidSectionTransformUpdate(20u, 1u, Matrix4x4.CreateTranslation(2f, 0f, 0f)),
            new RigidSectionTransformUpdate(30u, 2u, Matrix4x4.CreateTranslation(3f, 0f, 0f))
        });
        tracker.CommitFrame();
        Assert.Equal(3, tracker.Count);

        tracker.ApplyUpdates(
            new[]
            {
                new RigidSectionTransformUpdate(10u, 0u, Matrix4x4.CreateTranslation(1.5f, 0f, 0f)),
                new RigidSectionTransformUpdate(30u, 2u, Matrix4x4.CreateTranslation(3.5f, 0f, 0f))
            },
            clearMissing: true);

        Assert.Equal(2, tracker.Count);
        Assert.False(tracker.TryGetInstance(20u, out _));
        Assert.True(tracker.TryGetInstance(10u, out GpuRigidSectionInstance s10));
        Assert.True(tracker.TryGetInstance(30u, out GpuRigidSectionInstance s30));
        Assert.Equal(1.5f, s10.CurrRow0.W);
        Assert.Equal(1.0f, s10.PrevRow0.W);
        Assert.Equal(3.5f, s30.CurrRow0.W);
        Assert.Equal(3.0f, s30.PrevRow0.W);
    }

    [Fact]
    public void PackTransformRows_MatchesRotationNonUniformScaleAndTranslation()
    {
        var scale = Matrix4x4.CreateScale(2.5f, 0.75f, 1.5f);
        var rot = Matrix4x4.CreateFromYawPitchRoll(0.65f, -0.3f, 0.4f);
        var trans = Matrix4x4.CreateTranslation(14.25f, -8.5f, 33.75f);
        var combined = scale * rot * trans;

        RigidSectionTransformTracker.PackTransformRows(in combined, out Vector4 r0, out Vector4 r1, out Vector4 r2);

        Vector3 localPt = new(1.2f, -3.4f, 5.6f);
        Vector3 expected = Vector3.Transform(localPt, combined);

        // Same dot(row.xyz, lp) + row.w evaluation as Godot MultiMesh & clod_rigid_cull_*.glsl
        Vector3 actual = new(
            Vector3.Dot(new Vector3(r0.X, r0.Y, r0.Z), localPt) + r0.W,
            Vector3.Dot(new Vector3(r1.X, r1.Y, r1.Z), localPt) + r1.W,
            Vector3.Dot(new Vector3(r2.X, r2.Y, r2.Z), localPt) + r2.W);

        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, 1e-4f);

        // Verify basis column lengths recover the exact non-uniform axis scales
        float sx = new Vector3(r0.X, r1.X, r2.X).Length();
        float sy = new Vector3(r0.Y, r1.Y, r2.Y).Length();
        float sz = new Vector3(r0.Z, r1.Z, r2.Z).Length();
        Assert.InRange(MathF.Abs(sx - 2.5f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(sy - 0.75f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(sz - 1.5f), 0f, 1e-4f);
    }
}
