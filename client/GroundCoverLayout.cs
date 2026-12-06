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

    public const int MaxVisibleInstances = 131_072; // 128k
    public const int Cmd0FirstInstance = 0;
    public const int Cmd0MaxInstances = 49_152;     // 48k (Ring 1 grass)
    public const int Cmd1FirstInstance = 49_152;
    public const int Cmd1MaxInstances = 81_920;     // 80k (Ring 2 + Ring 3 shrubs/scrub/vineyard)

    public const int Cmd0VertexOffset = 0;
    public const int Cmd0VertexCount = 5;
    public const int Cmd0FirstIndex = 0;
    public const int Cmd0IndexCount = 9;

    public const int Cmd1VertexOffset = 5;
    public const int Cmd1VertexCount = 12;
    public const int Cmd1FirstIndex = 9;
    public const int Cmd1IndexCount = 18;

    public const int TotalVertexCount = Cmd0VertexCount + Cmd1VertexCount; // 17
    public const int TotalIndexCount = Cmd0IndexCount + Cmd1IndexCount;    // 27

    public const int VertexStrideBytes = 40;
    public const int InstanceStrideBytes = 32;
    public const int IndirectCommandStrideBytes = 20;
    public const int IndirectCommandCount = 2;
    public const int IndirectBufferBytes = IndirectCommandStrideBytes * IndirectCommandCount; // 40
    public const int FrameUboBytes = 368;
    public const int CullPushConstantBytes = 48;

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

    public static byte[] BuildInitialIndirectBufferBytes()
    {
        byte[] bytes = new byte[IndirectBufferBytes];
        IndirectIndexedCommand cmd0 = CreateCmd0Template();
        IndirectIndexedCommand cmd1 = CreateCmd1Template();
        MemoryMarshal.Write(bytes.AsSpan(0, IndirectCommandStrideBytes), in cmd0);
        MemoryMarshal.Write(bytes.AsSpan(IndirectCommandStrideBytes, IndirectCommandStrideBytes), in cmd1);
        return bytes;
    }

    public static int ComputeGridHalfCells(float maxRadiusMeters, float spacingMeters)
    {
        return (int)MathF.Ceiling(maxRadiusMeters / MathF.Max(0.1f, spacingMeters)) + 1;
    }

    public static bool ValidateNonOverlappingLayout()
    {
        return ValidateNonOverlappingLayout(
            Cmd0FirstInstance,
            Cmd0MaxInstances,
            Cmd1FirstInstance,
            Cmd1MaxInstances,
            MaxVisibleInstances,
            Cmd0FirstIndex,
            Cmd0IndexCount,
            Cmd1FirstIndex,
            Cmd1IndexCount,
            TotalIndexCount,
            Cmd0VertexOffset,
            Cmd0VertexCount,
            Cmd1VertexOffset,
            Cmd1VertexCount,
            TotalVertexCount);
    }

    public static bool ValidateNonOverlappingLayout(
        int cmd0FirstInst,
        int cmd0MaxInst,
        int cmd1FirstInst,
        int cmd1MaxInst,
        int maxVisibleInst,
        int cmd0FirstIdx,
        int cmd0IdxCount,
        int cmd1FirstIdx,
        int cmd1IdxCount,
        int totalIdxCount,
        int cmd0VtxOff,
        int cmd0VtxCount,
        int cmd1VtxOff,
        int cmd1VtxCount,
        int totalVtxCount)
    {
        return cmd0FirstInst >= 0
            && cmd0MaxInst > 0
            && cmd1FirstInst >= 0
            && cmd1MaxInst > 0
            && cmd0FirstInst + cmd0MaxInst <= cmd1FirstInst
            && cmd1FirstInst + cmd1MaxInst <= maxVisibleInst
            && cmd0FirstIdx + cmd0IdxCount <= cmd1FirstIdx
            && cmd1FirstIdx + cmd1IdxCount <= totalIdxCount
            && cmd0VtxOff + cmd0VtxCount <= cmd1VtxOff
            && cmd1VtxOff + cmd1VtxCount <= totalVtxCount;
    }
}
