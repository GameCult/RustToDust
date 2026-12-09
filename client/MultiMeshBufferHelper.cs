using System;
using System.Runtime.CompilerServices;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Bulk GPU staging/upload helper for Godot 4.7+ <see cref="MultiMesh"/> instances configured with
/// <c>TransformFormat = Transform3D</c>, <c>UseCustomData = true</c>, and <c>UseColors = false</c>.
/// Packs each instance into 16 floats (3x4 row-major transform + 4-float RGBA custom data) and commits
/// via a single <see cref="RenderingServer.MultimeshSetBuffer"/> call per active bucket.
/// </summary>
public static class MultiMeshBufferHelper
{
    public const int Stride16 = 16;

    /// <summary>
    /// Ensures <paramref name="staging"/> has exact length <c>mm.InstanceCount * 16</c> as required
    /// by <see cref="RenderingServer.MultimeshSetBuffer"/>. Call after any <see cref="MultiMesh.InstanceCount"/>
    /// growth and before writing instances.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float[] EnsureStagingBuffer16(MultiMesh mm, ref float[]? staging)
    {
        int required = mm.InstanceCount * Stride16;
        if (staging is null || staging.Length != required)
        {
            staging = required > 0 ? new float[required] : Array.Empty<float>();
        }
        return staging;
    }

    /// <summary>
    /// Packs a single 3D transform and custom data <see cref="Color"/> into <paramref name="buffer"/>
    /// at <c>instanceIndex * 16</c> in Godot's row-major 3x4 + RGBA layout.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteInstance16(float[] buffer, int instanceIndex, in Transform3D xform, in Color custom)
    {
        Span<float> dst = buffer.AsSpan(instanceIndex * Stride16, Stride16);
        Basis b = xform.Basis;
        Vector3 org = xform.Origin;
        dst[0] = b.Row0.X;
        dst[1] = b.Row0.Y;
        dst[2] = b.Row0.Z;
        dst[3] = org.X;
        dst[4] = b.Row1.X;
        dst[5] = b.Row1.Y;
        dst[6] = b.Row1.Z;
        dst[7] = org.Y;
        dst[8] = b.Row2.X;
        dst[9] = b.Row2.Y;
        dst[10] = b.Row2.Z;
        dst[11] = org.Z;
        dst[12] = custom.R;
        dst[13] = custom.G;
        dst[14] = custom.B;
        dst[15] = custom.A;
    }

    /// <summary>
    /// Commits <paramref name="activeCount"/> packed instances to <paramref name="mm"/>.
    /// When <paramref name="activeCount"/> is 0, sets <see cref="MultiMesh.VisibleInstanceCount"/> to 0
    /// without uploading. When <paramref name="activeCount"/> &gt; 0, ensures the staging buffer matches
    /// <c>mm.InstanceCount * 16</c>, clamps <see cref="MultiMesh.VisibleInstanceCount"/>, and uploads
    /// in one <see cref="RenderingServer.MultimeshSetBuffer"/> call.
    /// </summary>
    public static void Commit16(MultiMesh mm, ref float[]? staging, int activeCount)
    {
        if (activeCount <= 0)
        {
            mm.VisibleInstanceCount = 0;
            return;
        }

        int instanceCount = mm.InstanceCount;
        if (instanceCount <= 0)
        {
            mm.VisibleInstanceCount = 0;
            return;
        }

        int expectedLen = instanceCount * Stride16;
        if (staging is null || staging.Length != expectedLen)
        {
            var resized = new float[expectedLen];
            if (staging is not null && staging.Length > 0)
            {
                Array.Copy(staging, resized, Math.Min(staging.Length, expectedLen));
            }
            staging = resized;
        }

        int visible = activeCount > instanceCount ? instanceCount : activeCount;
        mm.VisibleInstanceCount = visible;
        RenderingServer.Singleton.MultimeshSetBuffer(mm.GetRid(), staging);
    }
}
