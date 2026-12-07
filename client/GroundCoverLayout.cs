using System;
using System.Runtime.InteropServices;

namespace RustToDust.Client;

/// <summary>
/// Pure-C# layout constants, indirect draw command descriptors, and mesh/SSBO partition math
/// shared between <c>GroundCoverCompositorEffect</c> and <c>RustToDust.Tests</c>.
/// </summary>
public static class GroundCoverLayout
{
    public const string CullShaderPath = "res://shaders/ground_cover_cull.glsl";
    public const string IndirectVertexShaderPath = "res://shaders/ground_cover_indirect_vert.glsl";
    public const string IndirectFragmentShaderPath = "res://shaders/ground_cover_indirect_frag.glsl";

    public const int MaxVisibleInstances = 139_264; // 136k (48k grass + 80k shrubs + 8k scree rocks)
    public const int Cmd0FirstInstance = 0;
    public const int Cmd0MaxInstances = 49_152;     // 48k (Ring 1 grass/crevice tufts)
    public const int Cmd1FirstInstance = 49_152;
    public const int Cmd1MaxInstances = 81_920;     // 80k (Ring 2 + Ring 3 shrubs/scrub/vineyard)
    public const int Cmd2FirstInstance = 131_072;
    public const int Cmd2MaxInstances = 8_192;      // 8k (Ring 1 close 3D angular scree rocks)

    public const int Cmd0VertexOffset = 0;
    public const int Cmd0VertexCount = 5;
    public const int Cmd0FirstIndex = 0;
    public const int Cmd0IndexCount = 9;

    public const int Cmd1VertexOffset = 5;
    public const int Cmd1VertexCount = 12;
    public const int Cmd1FirstIndex = 9;
    public const int Cmd1IndexCount = 18;

    public const int Cmd2VertexOffset = 17;
    public const int Cmd2VertexCount = 8;
    public const int Cmd2FirstIndex = 27;
    public const int Cmd2IndexCount = 36;

    public const int TotalVertexCount = Cmd0VertexCount + Cmd1VertexCount + Cmd2VertexCount; // 25
    public const int TotalIndexCount = Cmd0IndexCount + Cmd1IndexCount + Cmd2IndexCount;    // 63

    public const int VertexStrideBytes = 40;
    public const int InstanceStrideBytes = 32;
    public const int IndirectCommandStrideBytes = 20;
    public const int IndirectCommandCount = 3;
    public const int IndirectBufferBytes = IndirectCommandStrideBytes * IndirectCommandCount; // 60
    public const int FrameUboBytes = 416;
    public const int CullPushConstantBytes = 48;
    public const int DeltaNeighborhoodCount = 4;

    // Ring grid parameters (meters)
    public const float Ring1SpacingMeters = 0.70f;
    public const float Ring1MaxRadiusMeters = 185.0f;
    public const float Ring2SpacingMeters = 2.20f;
    public const float Ring2MaxRadiusMeters = 600.0f;
    public const float Ring3SpacingMeters = 5.50f;
    public const float Ring3MinRadiusMeters = 540.0f;
    public const float Ring3MaxRadiusMeters = 1350.0f;

    public const float MaxWindAmplitudeMeters = 0.12f;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct IndirectIndexedCommand
    {
        public uint IndexCount;
        public uint InstanceCount;
        public uint FirstIndex;
        public int VertexOffset;
        public uint FirstInstance;
    }

    public static IndirectIndexedCommand CreateCmd0Template() => new()
    {
        IndexCount = Cmd0IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd0FirstIndex,
        VertexOffset = Cmd0VertexOffset,
        FirstInstance = Cmd0FirstInstance
    };

    public static IndirectIndexedCommand CreateCmd1Template() => new()
    {
        IndexCount = Cmd1IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd1FirstIndex,
        VertexOffset = Cmd1VertexOffset,
        FirstInstance = Cmd1FirstInstance
    };

    public static IndirectIndexedCommand CreateCmd2Template() => new()
    {
        IndexCount = Cmd2IndexCount,
        InstanceCount = 0u,
        FirstIndex = Cmd2FirstIndex,
        VertexOffset = Cmd2VertexOffset,
        FirstInstance = Cmd2FirstInstance
    };

    public static byte[] BuildInitialIndirectBufferBytes()
    {
        byte[] bytes = new byte[IndirectBufferBytes];
        IndirectIndexedCommand cmd0 = CreateCmd0Template();
        IndirectIndexedCommand cmd1 = CreateCmd1Template();
        IndirectIndexedCommand cmd2 = CreateCmd2Template();
        MemoryMarshal.Write(bytes.AsSpan(0, IndirectCommandStrideBytes), in cmd0);
        MemoryMarshal.Write(bytes.AsSpan(IndirectCommandStrideBytes, IndirectCommandStrideBytes), in cmd1);
        MemoryMarshal.Write(bytes.AsSpan(IndirectCommandStrideBytes * 2, IndirectCommandStrideBytes), in cmd2);
        return bytes;
    }

    public static int ComputeGridHalfCells(float maxRadiusMeters, float spacingMeters)
    {
        return (int)MathF.Ceiling(maxRadiusMeters / MathF.Max(0.1f, spacingMeters)) + 1;
    }

    /// <summary>
    /// Resolves terrain surface elevation and crater offset from base DEM height and an optional
    /// baked <c>delta_height_tex.r</c> sample.
    /// On Sion (<paramref name="isSion"/> == true), <paramref name="deltaSample"/> is additive.
    /// On Desert (<paramref name="isSion"/> == false), <c>terrain_tile_bake.glsl</c> writes full absolute
    /// height into <c>delta_height_tex.r</c>, so <paramref name="deltaSample"/> replaces <paramref name="baseH"/>
    /// and <paramref name="craterDelta"/> is <c>deltaSample - baseH</c>.
    /// </summary>
    public static float ResolveSurfaceHeight(
        bool isSion,
        float baseH,
        bool hasDelta,
        float deltaSample,
        out float craterDelta)
    {
        if (!hasDelta)
        {
            craterDelta = 0f;
            return baseH;
        }
        if (isSion)
        {
            craterDelta = deltaSample;
            return baseH + deltaSample;
        }
        craterDelta = deltaSample - baseH;
        return deltaSample;
    }

    /// <summary>
    /// Computes the top-left tile index <c>(tx0, tz0)</c> of the 2x2 delta-tile neighborhood
    /// centered around <paramref name="camX"/>, <paramref name="camZ"/> so Ring 1 (&lt;= 185m)
    /// stays covered across 192m tile boundaries.
    /// </summary>
    public static void ComputeDeltaNeighborhoodOrigin(
        float camX,
        float camZ,
        float arenaHalfExtent,
        float tileSize,
        int tileGridCount,
        out int tx0,
        out int tz0)
    {
        if (tileGridCount <= 1 || tileSize <= 0.01f)
        {
            tx0 = 0;
            tz0 = 0;
            return;
        }
        int maxOrigin = Math.Max(0, tileGridCount - 2);
        tx0 = Math.Clamp((int)MathF.Floor((camX + arenaHalfExtent) / tileSize - 0.5f), 0, maxOrigin);
        tz0 = Math.Clamp((int)MathF.Floor((camZ + arenaHalfExtent) / tileSize - 0.5f), 0, maxOrigin);
    }

    public static bool ValidateNonOverlappingLayout()
    {
        return ValidateNonOverlappingLayout(
            Cmd0FirstInstance,
            Cmd0MaxInstances,
            Cmd1FirstInstance,
            Cmd1MaxInstances,
            Cmd2FirstInstance,
            Cmd2MaxInstances,
            MaxVisibleInstances,
            Cmd0FirstIndex,
            Cmd0IndexCount,
            Cmd1FirstIndex,
            Cmd1IndexCount,
            Cmd2FirstIndex,
            Cmd2IndexCount,
            TotalIndexCount,
            Cmd0VertexOffset,
            Cmd0VertexCount,
            Cmd1VertexOffset,
            Cmd1VertexCount,
            Cmd2VertexOffset,
            Cmd2VertexCount,
            TotalVertexCount);
    }

    public static bool ValidateNonOverlappingLayout(
        int cmd0FirstInst,
        int cmd0MaxInst,
        int cmd1FirstInst,
        int cmd1MaxInst,
        int cmd2FirstInst,
        int cmd2MaxInst,
        int maxVisibleInst,
        int cmd0FirstIdx,
        int cmd0IdxCount,
        int cmd1FirstIdx,
        int cmd1IdxCount,
        int cmd2FirstIdx,
        int cmd2IdxCount,
        int totalIdxCount,
        int cmd0VtxOff,
        int cmd0VtxCount,
        int cmd1VtxOff,
        int cmd1VtxCount,
        int cmd2VtxOff,
        int cmd2VtxCount,
        int totalVtxCount)
    {
        return cmd0FirstInst >= 0
            && cmd0MaxInst > 0
            && cmd1FirstInst >= 0
            && cmd1MaxInst > 0
            && cmd2FirstInst >= 0
            && cmd2MaxInst > 0
            && cmd0FirstInst + cmd0MaxInst <= cmd1FirstInst
            && cmd1FirstInst + cmd1MaxInst <= cmd2FirstInst
            && cmd2FirstInst + cmd2MaxInst <= maxVisibleInst
            && cmd0FirstIdx + cmd0IdxCount <= cmd1FirstIdx
            && cmd1FirstIdx + cmd1IdxCount <= cmd2FirstIdx
            && cmd2FirstIdx + cmd2IdxCount <= totalIdxCount
            && cmd0VtxOff + cmd0VtxCount <= cmd1VtxOff
            && cmd1VtxOff + cmd1VtxCount <= cmd2VtxOff
            && cmd2VtxOff + cmd2VtxCount <= totalVtxCount;
    }
}
