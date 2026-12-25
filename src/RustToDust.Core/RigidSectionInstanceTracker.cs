using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RustToDust.Core;

/// <summary>
/// GPU std430 instance record for <c>ClusterStreamId.RigidSections</c> (128 bytes, Pack=4).
/// Carries both current-frame and previous-frame row-major 3x4 affine transforms so compute culling
/// can write paired <c>(curr, prev)</c> MultiMesh slots in the same frame for exact TAA motion vectors.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuRigidSectionInstance
{
    public Vector4 CurrRow0;   // offset   0: (m00, m01, m02, tx)
    public Vector4 CurrRow1;   // offset  16: (m10, m11, m12, ty)
    public Vector4 CurrRow2;   // offset  32: (m20, m21, m22, tz)
    public Vector4 PrevRow0;   // offset  48: (pm00, pm01, pm02, ptx)
    public Vector4 PrevRow1;   // offset  64: (pm10, pm11, pm12, pty)
    public Vector4 PrevRow2;   // offset  80: (pm20, pm21, pm22, ptz)
    public Vector4 CustomData; // offset  96: (r, g, b, a) linear color tint / custom payload
    public uint ArchIdx;       // offset 112: archetype index into GpuRigidArchetype[]
    public uint SectionId;     // offset 116: stable caller-owned section identity
    public uint Flags;         // offset 120: caller-defined flags
    public uint Reserved;      // offset 124: reserved / padding to 128 B
}

/// <summary>
/// Per-frame rigid transform update for a single articulated CLOD section.
/// </summary>
public readonly struct RigidSectionTransformUpdate
{
    public readonly uint SectionId;
    public readonly uint ArchetypeIndex;
    public readonly Matrix4x4 Transform;
    public readonly Vector4 CustomData;
    public readonly uint Flags;
    public readonly bool Teleport;

    public RigidSectionTransformUpdate(
        uint sectionId,
        uint archetypeIndex,
        Matrix4x4 transform,
        Vector4? customData = null,
        uint flags = 0u,
        bool teleport = false)
    {
        SectionId = sectionId;
        ArchetypeIndex = archetypeIndex;
        Transform = transform;
        CustomData = customData ?? Vector4.One;
        Flags = flags;
        Teleport = teleport;
    }
}

/// <summary>
/// Pure-C# owner of stable <c>sectionId -&gt; (currTransform, prevTransform)</c> identity for
/// dynamic rigid CLOD sections. Enforces zero-velocity initialization on spawn and teleport,
/// previous-frame delta preservation on continuous motion, and stationary zero-velocity latching
/// via <see cref="CommitFrame"/>.
/// </summary>
public sealed class RigidSectionTransformTracker
{
    public const int DefaultMaxCapacity = 2_048;

    private readonly GpuRigidSectionInstance[] _instances;
    private readonly Dictionary<uint, int> _indexById;
    private readonly HashSet<uint> _seenScratch = new();
    private int _count;
    private bool _dirty;

    public RigidSectionTransformTracker(int maxCapacity = DefaultMaxCapacity)
    {
        if (maxCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCapacity), "Capacity must be positive.");
        }

        MaxCapacity = maxCapacity;
        _instances = new GpuRigidSectionInstance[maxCapacity];
        _indexById = new Dictionary<uint, int>(Math.Min(maxCapacity, 256));
    }

    public int MaxCapacity { get; }
    public int Count => _count;
    public bool IsDirty => _dirty;

    public ReadOnlySpan<GpuRigidSectionInstance> Instances => _instances.AsSpan(0, _count);

    /// <summary>
    /// Converts a <see cref="Matrix4x4"/> (System.Numerics row-vector convention: translation in M41..M43)
    /// into Godot MultiMesh row-major 3x4 affine rows <c>(row0, row1, row2)</c> where
    /// <c>p' = (dot(row0.xyz, p) + row0.w, dot(row1.xyz, p) + row1.w, dot(row2.xyz, p) + row2.w)</c>.
    /// </summary>
    public static void PackTransformRows(
        in Matrix4x4 m,
        out Vector4 row0,
        out Vector4 row1,
        out Vector4 row2)
    {
        row0 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        row1 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        row2 = new Vector4(m.M13, m.M23, m.M33, m.M43);
    }

    public bool TryGetInstance(uint sectionId, out GpuRigidSectionInstance instance)
    {
        if (_indexById.TryGetValue(sectionId, out int idx))
        {
            instance = _instances[idx];
            return true;
        }

        instance = default;
        return false;
    }

    /// <summary>
    /// Applies a batch of section transform updates.
    /// <list type="bullet">
    /// <item>Spawn (unseen <c>SectionId</c>): sets <c>prev = curr</c> (zero velocity).</item>
    /// <item>Teleport (<c>Teleport == true</c>): sets <c>prev = newCurr</c> (zero velocity).</item>
    /// <item>Continuous move: sets <c>prev = oldCurr</c>, <c>curr = newCurr</c>.</item>
    /// <item><paramref name="clearMissing"/>: removes any tracked section absent from <paramref name="updates"/>.</item>
    /// </list>
    /// </summary>
    public void ApplyUpdates(ReadOnlySpan<RigidSectionTransformUpdate> updates, bool clearMissing = false)
    {
        if (clearMissing)
        {
            _seenScratch.Clear();
        }

        for (int i = 0; i < updates.Length; i++)
        {
            ref readonly RigidSectionTransformUpdate u = ref updates[i];
            if (clearMissing)
            {
                _seenScratch.Add(u.SectionId);
            }

            PackTransformRows(in u.Transform, out Vector4 r0, out Vector4 r1, out Vector4 r2);

            if (_indexById.TryGetValue(u.SectionId, out int idx))
            {
                ref GpuRigidSectionInstance slot = ref _instances[idx];
                if (u.Teleport)
                {
                    slot.PrevRow0 = r0;
                    slot.PrevRow1 = r1;
                    slot.PrevRow2 = r2;
                }
                else
                {
                    slot.PrevRow0 = slot.CurrRow0;
                    slot.PrevRow1 = slot.CurrRow1;
                    slot.PrevRow2 = slot.CurrRow2;
                }

                slot.CurrRow0 = r0;
                slot.CurrRow1 = r1;
                slot.CurrRow2 = r2;
                slot.CustomData = u.CustomData;
                slot.ArchIdx = u.ArchetypeIndex;
                slot.SectionId = u.SectionId;
                slot.Flags = u.Flags;
                slot.Reserved = 0u;
                _dirty = true;
            }
            else if (_count < MaxCapacity)
            {
                int newIdx = _count++;
                _instances[newIdx] = new GpuRigidSectionInstance
                {
                    CurrRow0 = r0,
                    CurrRow1 = r1,
                    CurrRow2 = r2,
                    PrevRow0 = r0,
                    PrevRow1 = r1,
                    PrevRow2 = r2,
                    CustomData = u.CustomData,
                    ArchIdx = u.ArchetypeIndex,
                    SectionId = u.SectionId,
                    Flags = u.Flags,
                    Reserved = 0u
                };
                _indexById[u.SectionId] = newIdx;
                _dirty = true;
            }
        }

        if (clearMissing)
        {
            int i = 0;
            while (i < _count)
            {
                uint id = _instances[i].SectionId;
                if (!_seenScratch.Contains(id))
                {
                    _indexById.Remove(id);
                    int lastIdx = --_count;
                    if (i < lastIdx)
                    {
                        _instances[i] = _instances[lastIdx];
                        _indexById[_instances[i].SectionId] = i;
                    }
                    _instances[lastIdx] = default;
                    _dirty = true;
                }
                else
                {
                    i++;
                }
            }
        }
    }

    /// <summary>
    /// Snapshots the current dense instance buffer into a newly-sized byte array for GPU upload
    /// and latches <see cref="CommitFrame"/> when <see cref="IsDirty"/> is true.
    /// Returns <see langword="false"/> with <see cref="Array.Empty{T}"/> and zero heap allocation when not dirty.
    /// </summary>
    public bool TrySnapshotDirtyBytes(out byte[] bytes, out int count)
    {
        count = _count;
        if (!_dirty)
        {
            bytes = Array.Empty<byte>();
            return false;
        }

        int byteLen = Math.Max(16, count * Marshal.SizeOf<GpuRigidSectionInstance>());
        bytes = new byte[byteLen];
        if (count > 0)
        {
            MemoryMarshal.AsBytes(_instances.AsSpan(0, count)).CopyTo(bytes);
        }

        CommitFrame();
        return true;
    }

    /// <summary>
    /// Copies the current dense instance buffer into a newly-sized byte array for GPU upload when dirty,
    /// then latches <see cref="CommitFrame"/> so stationary sections emit zero velocity on the next frame.
    /// Performs zero heap allocation when <see cref="IsDirty"/> is false.
    /// </summary>
    public int SnapshotBytesAndCommit(out byte[] bytes, out bool hadChanges)
    {
        hadChanges = TrySnapshotDirtyBytes(out bytes, out int count);
        return count;
    }

    /// <summary>
    /// Latches <c>prev = curr</c> on all tracked sections after the current frame has been snapshotted.
    /// If any section had non-zero motion (<c>prev != curr</c>), marks <see cref="IsDirty"/> true so the
    /// next frame uploads the stationary zero-velocity state even if no new updates arrive.
    /// </summary>
    public void CommitFrame()
    {
        bool latchedMotion = false;
        for (int i = 0; i < _count; i++)
        {
            ref GpuRigidSectionInstance slot = ref _instances[i];
            if (slot.PrevRow0 != slot.CurrRow0 ||
                slot.PrevRow1 != slot.CurrRow1 ||
                slot.PrevRow2 != slot.CurrRow2)
            {
                slot.PrevRow0 = slot.CurrRow0;
                slot.PrevRow1 = slot.CurrRow1;
                slot.PrevRow2 = slot.CurrRow2;
                latchedMotion = true;
            }
        }

        _dirty = latchedMotion;
    }

    public void Clear()
    {
        if (_count > 0)
        {
            Array.Clear(_instances, 0, _count);
            _indexById.Clear();
            _count = 0;
            _dirty = true;
        }
    }
}
