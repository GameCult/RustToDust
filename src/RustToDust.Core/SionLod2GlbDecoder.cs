using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
    /// <summary>
    /// Immutable managed mesh staging payload decoded from a Sion <c>city_lod2_*.glb</c> file,
    /// with Godot CW front-face triangle winding and packed shader palette color channels.
    /// </summary>
    public sealed class StagedLod2Mesh
    {
        public static readonly StagedLod2Mesh Empty = new(
            Array.Empty<Vector3>(),
            Array.Empty<Vector3>(),
            Array.Empty<Vector2>(),
            Array.Empty<Vector4>(),
            Array.Empty<int>(),
            Vector3.Zero,
            Vector3.Zero,
            Array.Empty<Vector2>());

        public StagedLod2Mesh(
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwIndices,
            Vector3 boundsMin,
            Vector3 boundsMax,
            Vector2[]? uvs2 = null)
        {
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            Uvs2 = uvs2 ?? new Vector2[positions.Length];
            ColorsRgba = colorsRgba;
            CwIndices = cwIndices;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
        }

        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector2[] Uvs2 { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwIndices { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public bool IsEmpty => Positions.Length == 0 || CwIndices.Length == 0;
    }

    /// <summary>
    /// Pure-C# binary glTF 2.0 (<c>.glb</c>) decoder for Sion LOD2 building hull tiles.
    /// Runs safely on background worker threads with zero Godot scene-tree or RenderingServer calls,
    /// applying Godot's <c>(i0, i2, i1)</c> CCW-to-CW triangle winding flip and single-authority
    /// palette color channel packing matching <c>sion_building_intact.gdshader</c>.
    /// </summary>
    public static class SionLod2GlbDecoder
    {
        private const uint GlbMagic = 0x46546C67u; // "glTF"
        private const uint GlbVersion2 = 2u;
        private const uint ChunkTypeJson = 0x4E4F534Au; // "JSON"
        private const uint ChunkTypeBin = 0x004E4942u;  // "BIN\0"

        private const int ComponentUnsignedByte = 5121;
        private const int ComponentUnsignedShort = 5123;
        private const int ComponentUnsignedInt = 5125;
        private const int ComponentFloat = 5126;
        private const int ModeTriangles = 4;

        private static readonly Dictionary<string, byte> MaterialNameToPaletteIdMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["plinth_stone"] = 0,
            ["fortress_stone"] = 1,
            ["crepis_ochre"] = 2,
            ["crepis_cream"] = 3,
            ["crepis_venetian_red"] = 4,
            ["crepis_sage"] = 5,
            ["crepis_sand"] = 6,
            ["concrete_aggregate"] = 7,
            ["concrete_slab"] = 8,
            ["corrugated_steel"] = 9,
            ["stone_trim"] = 10,
            ["window_dark_glass"] = 11,
            ["shutter_green"] = 12,
            ["shutter_red"] = 13,
            ["shutter_brown"] = 14,
            ["roof_terracotta"] = 15,
            ["roof_lauzes"] = 16,
            ["roof_industrial"] = 17,
            ["interior_plaster"] = 18,
            ["scorched_stone"] = 19,
            ["galvanized_steel"] = 20,
            ["emissive_lamp"] = 21,
            ["stadium_turf"] = 22,
            ["cable_stay_steel"] = 23,
            ["bridge_asphalt"] = 24,
            ["dry_stone_wall"] = 25,
            ["sandstone_civic"] = 26,
            ["swiss_accent_yellow"] = 27,
            ["solar_panel"] = 28
        };

        public static IReadOnlyDictionary<string, byte> MaterialNameToPaletteId => MaterialNameToPaletteIdMap;

        public static byte ResolvePaletteId(string? materialName)
        {
            if (!string.IsNullOrWhiteSpace(materialName) &&
                MaterialNameToPaletteIdMap.TryGetValue(materialName, out byte id))
            {
                return id;
            }
            return 6; // PAL_CREPIS_SAND fallback
        }

        public static ConstructiveFacadeStyle ResolveLod2FacadeStyle(byte palId) =>
            palId switch
            {
                9 or 20 or 23 => ConstructiveFacadeStyle.IndustrialSteel,
                7 or 8 => ConstructiveFacadeStyle.VissigenConcrete,
                0 or 1 or 10 or 19 or 25 or 26 => ConstructiveFacadeStyle.HeritageOldTown,
                _ => ConstructiveFacadeStyle.SwissCrepis,
            };

        public static Vector4 PackLod2VertexColor(byte palId) =>
            new(0f, ConstructiveKitCatalog.PackPaletteColorG(palId, hasWindows: false, ResolveLod2FacadeStyle(palId)), 0.86f, 0f);

        public static StagedLod2Mesh DecodeFile(string glbPath)
        {
            if (string.IsNullOrWhiteSpace(glbPath) || !File.Exists(glbPath))
            {
                return StagedLod2Mesh.Empty;
            }
            byte[] bytes = File.ReadAllBytes(glbPath);
            return DecodeBytes(bytes, glbPath);
        }

        public static StagedLod2Mesh DecodeBytes(ReadOnlySpan<byte> glbBytes, string sourceName = "<memory>")
        {
            if (glbBytes.Length < 12)
            {
                throw new InvalidDataException($"GLB '{sourceName}' too small ({glbBytes.Length} bytes).");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(0, 4));
            if (magic != GlbMagic)
            {
                throw new InvalidDataException($"GLB '{sourceName}' invalid magic 0x{magic:X8}.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(4, 4));
            if (version != GlbVersion2)
            {
                throw new InvalidDataException($"GLB '{sourceName}' unsupported version {version}.");
            }

            uint totalLengthU = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(8, 4));
            if (totalLengthU < 12u || totalLengthU > (uint)glbBytes.Length)
            {
                throw new InvalidDataException($"GLB '{sourceName}' declared length {totalLengthU} out of bounds ({glbBytes.Length} bytes).");
            }

            int totalLength = (int)totalLengthU;
            int jsonOffset = -1;
            int jsonLength = 0;
            int binOffset = -1;
            int binLength = 0;

            int cursor = 12;
            while (cursor < totalLength)
            {
                if (cursor + 8 > totalLength)
                {
                    throw new InvalidDataException($"GLB '{sourceName}' truncated chunk header at offset {cursor}.");
                }
                uint chunkLenU = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(cursor, 4));
                uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(cursor + 4, 4));
                cursor += 8;
                if ((ulong)cursor + chunkLenU > (ulong)totalLength)
                {
                    throw new InvalidDataException($"GLB '{sourceName}' chunk length {chunkLenU} exceeds total length {totalLength}.");
                }
                int chunkLen = (int)chunkLenU;
                if (chunkType == ChunkTypeJson && jsonOffset < 0)
                {
                    jsonOffset = cursor;
                    jsonLength = chunkLen;
                }
                else if (chunkType == ChunkTypeBin && binOffset < 0)
                {
                    binOffset = cursor;
                    binLength = chunkLen;
                }
                cursor += chunkLen;
            }

            if (jsonOffset < 0 || jsonLength <= 0)
            {
                throw new InvalidDataException($"GLB '{sourceName}' missing JSON chunk.");
            }

            ReadOnlySpan<byte> binSpan = binOffset >= 0
                ? glbBytes.Slice(binOffset, binLength)
                : ReadOnlySpan<byte>.Empty;

            var reader = new Utf8JsonReader(glbBytes.Slice(jsonOffset, jsonLength));
            using JsonDocument doc = JsonDocument.ParseValue(ref reader);
            JsonElement root = doc.RootElement;

            BufferViewInfo[] bufferViews = ParseBufferViews(root, sourceName);
            AccessorInfo[] accessors = ParseAccessors(root, sourceName);
            byte[] materialPalettes = ParseMaterialPalettes(root);
            MeshDef[] meshes = ParseMeshes(root, sourceName);
            NodeDef[] nodes = ParseNodes(root, sourceName);
            int[] rootNodes = ResolveRootNodeIndices(root, nodes.Length, sourceName);

            var outPos = new List<Vector3>(1024);
            var outNorm = new List<Vector3>(1024);
            var outUv = new List<Vector2>(1024);
            var outUv2 = new List<Vector2>(1024);
            var outCol = new List<Vector4>(1024);
            var outIdx = new List<int>(2048);
            var boundsMin = new Vector3(float.PositiveInfinity);
            var boundsMax = new Vector3(float.NegativeInfinity);

            var visited = new HashSet<int>();
            for (int i = 0; i < rootNodes.Length; i++)
            {
                WalkNode(
                    rootNodes[i],
                    nodes,
                    meshes,
                    materialPalettes,
                    accessors,
                    bufferViews,
                    binSpan,
                    Matrix4x4.Identity,
                    parentIsIdentity: true,
                    visited,
                    depth: 0,
                    sourceName,
                    outPos,
                    outNorm,
                    outUv,
                    outUv2,
                    outCol,
                    outIdx,
                    ref boundsMin,
                    ref boundsMax);
            }

            if (outPos.Count == 0 || outIdx.Count == 0)
            {
                return StagedLod2Mesh.Empty;
            }

            return new StagedLod2Mesh(
                outPos.ToArray(),
                outNorm.ToArray(),
                outUv.ToArray(),
                outCol.ToArray(),
                outIdx.ToArray(),
                boundsMin,
                boundsMax,
                outUv2.ToArray());
        }

        private readonly record struct BufferViewInfo(int Buffer, int ByteOffset, int ByteLength, int ByteStride);

        private readonly record struct AccessorInfo(int BufferView, int ByteOffset, int ComponentType, int Count, string Type, bool Normalized);

        private readonly record struct PrimitiveDef(int PositionAccessor, int NormalAccessor, int TexCoord1Accessor, int IndexAccessor, int MaterialIndex, int Mode);

        private readonly record struct MeshDef(PrimitiveDef[] Primitives);

        private readonly record struct NodeDef(int MeshIndex, int[] Children, Matrix4x4 LocalTransform, bool IsIdentity);

        private static BufferViewInfo[] ParseBufferViews(JsonElement root, string sourceName)
        {
            if (!root.TryGetProperty("bufferViews", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<BufferViewInfo>();
            }
            var result = new BufferViewInfo[arr.GetArrayLength()];
            int i = 0;
            foreach (var elem in arr.EnumerateArray())
            {
                int buffer = elem.TryGetProperty("buffer", out var bProp) ? bProp.GetInt32() : 0;
                int byteOffset = elem.TryGetProperty("byteOffset", out var oProp) ? oProp.GetInt32() : 0;
                int byteLength = elem.TryGetProperty("byteLength", out var lProp) ? lProp.GetInt32() : 0;
                int byteStride = elem.TryGetProperty("byteStride", out var sProp) ? sProp.GetInt32() : 0;
                if (byteOffset < 0 || byteLength < 0 || byteStride < 0)
                {
                    throw new InvalidDataException($"GLB '{sourceName}' invalid negative bufferView metrics at index {i}.");
                }
                result[i++] = new BufferViewInfo(buffer, byteOffset, byteLength, byteStride);
            }
            return result;
        }

        private static AccessorInfo[] ParseAccessors(JsonElement root, string sourceName)
        {
            if (!root.TryGetProperty("accessors", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<AccessorInfo>();
            }
            var result = new AccessorInfo[arr.GetArrayLength()];
            int i = 0;
            foreach (var elem in arr.EnumerateArray())
            {
                int bv = elem.TryGetProperty("bufferView", out var bvProp) ? bvProp.GetInt32() : -1;
                int byteOffset = elem.TryGetProperty("byteOffset", out var oProp) ? oProp.GetInt32() : 0;
                int compType = elem.GetProperty("componentType").GetInt32();
                int count = elem.GetProperty("count").GetInt32();
                string type = elem.GetProperty("type").GetString() ?? string.Empty;
                bool normalized = elem.TryGetProperty("normalized", out var normProp) && normProp.ValueKind == JsonValueKind.True;
                if (byteOffset < 0 || count < 0)
                {
                    throw new InvalidDataException($"GLB '{sourceName}' invalid negative accessor metrics at index {i}.");
                }
                result[i++] = new AccessorInfo(bv, byteOffset, compType, count, type, normalized);
            }
            return result;
        }

        private static byte[] ParseMaterialPalettes(JsonElement root)
        {
            if (!root.TryGetProperty("materials", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<byte>();
            }
            var result = new byte[arr.GetArrayLength()];
            int i = 0;
            foreach (var elem in arr.EnumerateArray())
            {
                string? name = elem.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                result[i++] = ResolvePaletteId(name);
            }
            return result;
        }

        private static MeshDef[] ParseMeshes(JsonElement root, string sourceName)
        {
            if (!root.TryGetProperty("meshes", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<MeshDef>();
            }
            var result = new MeshDef[arr.GetArrayLength()];
            int mi = 0;
            foreach (var mElem in arr.EnumerateArray())
            {
                if (!mElem.TryGetProperty("primitives", out var pArr) || pArr.ValueKind != JsonValueKind.Array)
                {
                    result[mi++] = new MeshDef(Array.Empty<PrimitiveDef>());
                    continue;
                }
                var prims = new PrimitiveDef[pArr.GetArrayLength()];
                int pi = 0;
                foreach (var pElem in pArr.EnumerateArray())
                {
                    int mode = pElem.TryGetProperty("mode", out var modeProp) ? modeProp.GetInt32() : ModeTriangles;
                    int posAcc = -1;
                    int nrmAcc = -1;
                    int uv2Acc = -1;
                    if (pElem.TryGetProperty("attributes", out var attrElem) && attrElem.ValueKind == JsonValueKind.Object)
                    {
                        if (attrElem.TryGetProperty("POSITION", out var posProp))
                        {
                            posAcc = posProp.GetInt32();
                        }
                        if (attrElem.TryGetProperty("NORMAL", out var nrmProp))
                        {
                            nrmAcc = nrmProp.GetInt32();
                        }
                        if (attrElem.TryGetProperty("TEXCOORD_1", out var uv2Prop))
                        {
                            uv2Acc = uv2Prop.GetInt32();
                        }
                    }
                    int idxAcc = pElem.TryGetProperty("indices", out var idxProp) ? idxProp.GetInt32() : -1;
                    int matIdx = pElem.TryGetProperty("material", out var matProp) ? matProp.GetInt32() : -1;
                    if (mode != ModeTriangles)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' mesh {mi} primitive {pi} has unsupported mode {mode} (expected TRIANGLES=4).");
                    }
                    prims[pi++] = new PrimitiveDef(posAcc, nrmAcc, uv2Acc, idxAcc, matIdx, mode);
                }
                result[mi++] = new MeshDef(prims);
            }
            return result;
        }

        private static NodeDef[] ParseNodes(JsonElement root, string sourceName)
        {
            if (!root.TryGetProperty("nodes", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<NodeDef>();
            }
            var result = new NodeDef[arr.GetArrayLength()];
            Span<float> m = stackalloc float[16];
            int ni = 0;
            foreach (var nElem in arr.EnumerateArray())
            {
                int meshIdx = nElem.TryGetProperty("mesh", out var mProp) ? mProp.GetInt32() : -1;
                int[] children = Array.Empty<int>();
                if (nElem.TryGetProperty("children", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                {
                    children = new int[cArr.GetArrayLength()];
                    int ci = 0;
                    foreach (var cElem in cArr.EnumerateArray())
                    {
                        children[ci++] = cElem.GetInt32();
                    }
                }

                Matrix4x4 local = Matrix4x4.Identity;
                bool isIdentity = true;

                if (nElem.TryGetProperty("matrix", out var matArr) && matArr.ValueKind == JsonValueKind.Array)
                {
                    if (matArr.GetArrayLength() != 16)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' node {ni} matrix must have 16 elements.");
                    }
                    int k = 0;
                    foreach (var v in matArr.EnumerateArray())
                    {
                        m[k++] = v.GetSingle();
                    }
                    // glTF stores column-major 4x4 (translation in m[12..14]); System.Numerics.Matrix4x4
                    // is row-vector (v * M) with translation in M41..M43, so the 16 elements map 1:1.
                    local = new Matrix4x4(
                        m[0], m[1], m[2], m[3],
                        m[4], m[5], m[6], m[7],
                        m[8], m[9], m[10], m[11],
                        m[12], m[13], m[14], m[15]);
                    isIdentity = local == Matrix4x4.Identity;
                }
                else
                {
                    bool hasT = nElem.TryGetProperty("translation", out var tArr) && tArr.ValueKind == JsonValueKind.Array;
                    bool hasR = nElem.TryGetProperty("rotation", out var rArr) && rArr.ValueKind == JsonValueKind.Array;
                    bool hasS = nElem.TryGetProperty("scale", out var sArr) && sArr.ValueKind == JsonValueKind.Array;
                    if (hasT || hasR || hasS)
                    {
                        Vector3 t = hasT ? ReadVec3(tArr, sourceName, "translation") : Vector3.Zero;
                        Quaternion r = hasR ? ReadQuat(rArr, sourceName) : Quaternion.Identity;
                        Vector3 s = hasS ? ReadVec3(sArr, sourceName, "scale") : Vector3.One;
                        // Column-vector T * R * S transposes to row-vector S * R * T.
                        local = Matrix4x4.CreateScale(s) *
                                Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(r)) *
                                Matrix4x4.CreateTranslation(t);
                        isIdentity = local == Matrix4x4.Identity;
                    }
                }

                result[ni++] = new NodeDef(meshIdx, children, local, isIdentity);
            }
            return result;
        }

        private static Vector3 ReadVec3(JsonElement arr, string sourceName, string propName)
        {
            if (arr.GetArrayLength() != 3)
            {
                throw new InvalidDataException($"GLB '{sourceName}' {propName} must have 3 elements.");
            }
            return new Vector3(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle());
        }

        private static Quaternion ReadQuat(JsonElement arr, string sourceName)
        {
            if (arr.GetArrayLength() != 4)
            {
                throw new InvalidDataException($"GLB '{sourceName}' rotation must have 4 elements.");
            }
            return new Quaternion(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), arr[3].GetSingle());
        }

        private static int[] ResolveRootNodeIndices(JsonElement root, int nodeCount, string sourceName)
        {
            if (nodeCount == 0)
            {
                return Array.Empty<int>();
            }
            if (root.TryGetProperty("scenes", out var scenesArr) &&
                scenesArr.ValueKind == JsonValueKind.Array &&
                scenesArr.GetArrayLength() > 0)
            {
                int sceneIdx = root.TryGetProperty("scene", out var scProp) ? scProp.GetInt32() : 0;
                if ((uint)sceneIdx >= (uint)scenesArr.GetArrayLength())
                {
                    throw new InvalidDataException($"GLB '{sourceName}' scene index {sceneIdx} out of range.");
                }
                JsonElement sceneElem = scenesArr[sceneIdx];
                if (sceneElem.TryGetProperty("nodes", out var nodesArr) && nodesArr.ValueKind == JsonValueKind.Array)
                {
                    var roots = new int[nodesArr.GetArrayLength()];
                    int i = 0;
                    foreach (var n in nodesArr.EnumerateArray())
                    {
                        roots[i++] = n.GetInt32();
                    }
                    return roots;
                }
                return Array.Empty<int>();
            }

            var all = new int[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                all[i] = i;
            }
            return all;
        }

        private static void WalkNode(
            int nodeIdx,
            NodeDef[] nodes,
            MeshDef[] meshes,
            byte[] materialPalettes,
            AccessorInfo[] accessors,
            BufferViewInfo[] bufferViews,
            ReadOnlySpan<byte> binSpan,
            Matrix4x4 parentWorld,
            bool parentIsIdentity,
            HashSet<int> visited,
            int depth,
            string sourceName,
            List<Vector3> outPos,
            List<Vector3> outNorm,
            List<Vector2> outUv,
            List<Vector2> outUv2,
            List<Vector4> outCol,
            List<int> outIdx,
            ref Vector3 boundsMin,
            ref Vector3 boundsMax)
        {
            if ((uint)nodeIdx >= (uint)nodes.Length)
            {
                throw new InvalidDataException($"GLB '{sourceName}' node index {nodeIdx} out of range.");
            }
            if (depth > 64 || !visited.Add(nodeIdx))
            {
                throw new InvalidDataException($"GLB '{sourceName}' cyclic or overly deep node hierarchy at node {nodeIdx}.");
            }

            ref readonly var node = ref nodes[nodeIdx];
            bool worldIsIdentity = parentIsIdentity && node.IsIdentity;
            Matrix4x4 world = worldIsIdentity
                ? Matrix4x4.Identity
                : (parentIsIdentity ? node.LocalTransform : (node.IsIdentity ? parentWorld : node.LocalTransform * parentWorld));

            if (node.MeshIndex >= 0)
            {
                if ((uint)node.MeshIndex >= (uint)meshes.Length)
                {
                    throw new InvalidDataException($"GLB '{sourceName}' node {nodeIdx} references invalid mesh {node.MeshIndex}.");
                }
                EmitMesh(
                    in meshes[node.MeshIndex],
                    materialPalettes,
                    accessors,
                    bufferViews,
                    binSpan,
                    in world,
                    worldIsIdentity,
                    sourceName,
                    outPos,
                    outNorm,
                    outUv,
                    outUv2,
                    outCol,
                    outIdx,
                    ref boundsMin,
                    ref boundsMax);
            }

            for (int i = 0; i < node.Children.Length; i++)
            {
                WalkNode(
                    node.Children[i],
                    nodes,
                    meshes,
                    materialPalettes,
                    accessors,
                    bufferViews,
                    binSpan,
                    world,
                    worldIsIdentity,
                    visited,
                    depth + 1,
                    sourceName,
                    outPos,
                    outNorm,
                    outUv,
                    outUv2,
                    outCol,
                    outIdx,
                    ref boundsMin,
                    ref boundsMax);
            }

            visited.Remove(nodeIdx);
        }

        private static void EmitMesh(
            in MeshDef mesh,
            byte[] materialPalettes,
            AccessorInfo[] accessors,
            BufferViewInfo[] bufferViews,
            ReadOnlySpan<byte> binSpan,
            in Matrix4x4 world,
            bool worldIsIdentity,
            string sourceName,
            List<Vector3> outPos,
            List<Vector3> outNorm,
            List<Vector2> outUv,
            List<Vector2> outUv2,
            List<Vector4> outCol,
            List<int> outIdx,
            ref Vector3 boundsMin,
            ref Vector3 boundsMax)
        {
            Matrix4x4 normalMat = Matrix4x4.Identity;
            bool mirrored = false;
            if (!worldIsIdentity)
            {
                float det = world.GetDeterminant();
                mirrored = det < 0f;
                if (Matrix4x4.Invert(world, out var inv))
                {
                    normalMat = Matrix4x4.Transpose(inv);
                }
                else
                {
                    normalMat = world;
                }
            }

            for (int p = 0; p < mesh.Primitives.Length; p++)
            {
                ref readonly var prim = ref mesh.Primitives[p];
                if (prim.PositionAccessor < 0 || (uint)prim.PositionAccessor >= (uint)accessors.Length)
                {
                    continue;
                }

                AccessorInfo posAcc = accessors[prim.PositionAccessor];
                if (posAcc.Count == 0)
                {
                    continue;
                }
                if (posAcc.ComponentType != ComponentFloat || !string.Equals(posAcc.Type, "VEC3", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"GLB '{sourceName}' POSITION accessor must be FLOAT VEC3.");
                }
                ReadOnlySpan<byte> posView = SliceAccessorData(posAcc, elemByteSize: 12, bufferViews, binSpan, sourceName, out int posStride);

                bool hasNorm = prim.NormalAccessor >= 0;
                ReadOnlySpan<byte> nrmView = ReadOnlySpan<byte>.Empty;
                int nrmStride = 12;
                int nrmCount = 0;
                if (hasNorm)
                {
                    if ((uint)prim.NormalAccessor >= (uint)accessors.Length)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' NORMAL accessor index {prim.NormalAccessor} out of range.");
                    }
                    AccessorInfo nrmAcc = accessors[prim.NormalAccessor];
                    if (nrmAcc.ComponentType != ComponentFloat || !string.Equals(nrmAcc.Type, "VEC3", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' NORMAL accessor must be FLOAT VEC3.");
                    }
                    nrmCount = nrmAcc.Count;
                    nrmView = SliceAccessorData(nrmAcc, elemByteSize: 12, bufferViews, binSpan, sourceName, out nrmStride);
                }

                bool hasUv2 = prim.TexCoord1Accessor >= 0;
                ReadOnlySpan<byte> uv2View = ReadOnlySpan<byte>.Empty;
                int uv2Stride = 4;
                int uv2Count = 0;
                int uv2CompType = ComponentUnsignedShort;
                bool uv2Normalized = true;
                if (hasUv2)
                {
                    if ((uint)prim.TexCoord1Accessor >= (uint)accessors.Length)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' TEXCOORD_1 accessor index {prim.TexCoord1Accessor} out of range.");
                    }
                    AccessorInfo uv2Acc = accessors[prim.TexCoord1Accessor];
                    if (!string.Equals(uv2Acc.Type, "VEC2", StringComparison.Ordinal) ||
                        (uv2Acc.ComponentType != ComponentUnsignedShort && uv2Acc.ComponentType != ComponentFloat))
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' TEXCOORD_1 accessor must be UNSIGNED_SHORT or FLOAT VEC2.");
                    }
                    uv2CompType = uv2Acc.ComponentType;
                    uv2Normalized = uv2Acc.Normalized;
                    uv2Count = uv2Acc.Count;
                    int elemBytes = uv2CompType == ComponentFloat ? 8 : 4;
                    uv2View = SliceAccessorData(uv2Acc, elemByteSize: elemBytes, bufferViews, binSpan, sourceName, out uv2Stride);
                }

                byte palId = (prim.MaterialIndex >= 0 && prim.MaterialIndex < materialPalettes.Length)
                    ? materialPalettes[prim.MaterialIndex]
                    : (byte)6;
                Vector4 vCol = PackLod2VertexColor(palId);

                int baseV = outPos.Count;
                int vertCount = posAcc.Count;
                if (outPos.Capacity < baseV + vertCount)
                {
                    outPos.Capacity = Math.Max(outPos.Capacity * 2, baseV + vertCount);
                    outNorm.Capacity = outPos.Capacity;
                    outUv.Capacity = outPos.Capacity;
                    outUv2.Capacity = outPos.Capacity;
                    outCol.Capacity = outPos.Capacity;
                }

                for (int v = 0; v < vertCount; v++)
                {
                    int pOff = v * posStride;
                    var pos = new Vector3(
                        BinaryPrimitives.ReadSingleLittleEndian(posView.Slice(pOff, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(posView.Slice(pOff + 4, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(posView.Slice(pOff + 8, 4)));
                    if (!worldIsIdentity)
                    {
                        pos = Vector3.Transform(pos, world);
                    }
                    outPos.Add(pos);
                    boundsMin = Vector3.Min(boundsMin, pos);
                    boundsMax = Vector3.Max(boundsMax, pos);

                    Vector3 n;
                    if (hasNorm && v < nrmCount)
                    {
                        int nOff = v * nrmStride;
                        n = new Vector3(
                            BinaryPrimitives.ReadSingleLittleEndian(nrmView.Slice(nOff, 4)),
                            BinaryPrimitives.ReadSingleLittleEndian(nrmView.Slice(nOff + 4, 4)),
                            BinaryPrimitives.ReadSingleLittleEndian(nrmView.Slice(nOff + 8, 4)));
                        if (!worldIsIdentity)
                        {
                            n = Vector3.TransformNormal(n, normalMat);
                        }
                        float lenSq = n.LengthSquared();
                        n = lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
                    }
                    else
                    {
                        n = Vector3.UnitY;
                    }
                    outNorm.Add(n);
                    outUv.Add(Vector2.Zero);

                    Vector2 uv2 = Vector2.Zero;
                    if (hasUv2 && v < uv2Count)
                    {
                        int uOff = v * uv2Stride;
                        if (uv2CompType == ComponentFloat)
                        {
                            uv2 = new Vector2(
                                BinaryPrimitives.ReadSingleLittleEndian(uv2View.Slice(uOff, 4)),
                                BinaryPrimitives.ReadSingleLittleEndian(uv2View.Slice(uOff + 4, 4)));
                        }
                        else
                        {
                            ushort ux = BinaryPrimitives.ReadUInt16LittleEndian(uv2View.Slice(uOff, 2));
                            ushort uy = BinaryPrimitives.ReadUInt16LittleEndian(uv2View.Slice(uOff + 2, 2));
                            uv2 = uv2Normalized
                                ? new Vector2(ux / 65535f, uy / 65535f)
                                : new Vector2(ux, uy);
                        }
                    }
                    outUv2.Add(uv2);
                    outCol.Add(vCol);
                }

                if (prim.IndexAccessor >= 0)
                {
                    if ((uint)prim.IndexAccessor >= (uint)accessors.Length)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' index accessor {prim.IndexAccessor} out of range.");
                    }
                    AccessorInfo idxAcc = accessors[prim.IndexAccessor];
                    if (!string.Equals(idxAcc.Type, "SCALAR", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' index accessor must be SCALAR.");
                    }
                    int idxElemSize = idxAcc.ComponentType switch
                    {
                        ComponentUnsignedByte => 1,
                        ComponentUnsignedShort => 2,
                        ComponentUnsignedInt => 4,
                        _ => throw new InvalidDataException($"GLB '{sourceName}' unsupported index componentType {idxAcc.ComponentType}.")
                    };
                    if ((idxAcc.Count % 3) != 0)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' triangle index count {idxAcc.Count} is not a multiple of 3.");
                    }
                    ReadOnlySpan<byte> idxView = SliceAccessorData(idxAcc, idxElemSize, bufferViews, binSpan, sourceName, out int idxStride);
                    if (outIdx.Capacity < outIdx.Count + idxAcc.Count)
                    {
                        outIdx.Capacity = Math.Max(outIdx.Capacity * 2, outIdx.Count + idxAcc.Count);
                    }

                    for (int k = 0; k < idxAcc.Count; k += 3)
                    {
                        int i0 = ReadIndex(idxView, k * idxStride, idxAcc.ComponentType, vertCount, sourceName);
                        int i1 = ReadIndex(idxView, (k + 1) * idxStride, idxAcc.ComponentType, vertCount, sourceName);
                        int i2 = ReadIndex(idxView, (k + 2) * idxStride, idxAcc.ComponentType, vertCount, sourceName);

                        // glTF 2.0 triangles are CCW outward; Godot cull_back expects CW (i0, i2, i1)
                        // matching Godot GltfDocument.GenerateScene. A negative-determinant mirror cancels the swap.
                        if (!mirrored)
                        {
                            outIdx.Add(baseV + i0);
                            outIdx.Add(baseV + i2);
                            outIdx.Add(baseV + i1);
                        }
                        else
                        {
                            outIdx.Add(baseV + i0);
                            outIdx.Add(baseV + i1);
                            outIdx.Add(baseV + i2);
                        }
                    }
                }
                else
                {
                    if ((vertCount % 3) != 0)
                    {
                        throw new InvalidDataException($"GLB '{sourceName}' non-indexed triangle vertex count {vertCount} is not a multiple of 3.");
                    }
                    for (int k = 0; k < vertCount; k += 3)
                    {
                        if (!mirrored)
                        {
                            outIdx.Add(baseV + k);
                            outIdx.Add(baseV + k + 2);
                            outIdx.Add(baseV + k + 1);
                        }
                        else
                        {
                            outIdx.Add(baseV + k);
                            outIdx.Add(baseV + k + 1);
                            outIdx.Add(baseV + k + 2);
                        }
                    }
                }
            }
        }

        private static ReadOnlySpan<byte> SliceAccessorData(
            AccessorInfo acc,
            int elemByteSize,
            BufferViewInfo[] bufferViews,
            ReadOnlySpan<byte> binSpan,
            string sourceName,
            out int stride)
        {
            if ((uint)acc.BufferView >= (uint)bufferViews.Length)
            {
                throw new InvalidDataException($"GLB '{sourceName}' accessor references invalid bufferView {acc.BufferView}.");
            }
            BufferViewInfo bv = bufferViews[acc.BufferView];
            if (bv.Buffer != 0)
            {
                throw new InvalidDataException($"GLB '{sourceName}' unsupported external buffer index {bv.Buffer}.");
            }
            stride = bv.ByteStride > 0 ? bv.ByteStride : elemByteSize;
            if (stride < elemByteSize)
            {
                throw new InvalidDataException($"GLB '{sourceName}' bufferView stride {stride} < element size {elemByteSize}.");
            }
            if (acc.Count == 0)
            {
                return ReadOnlySpan<byte>.Empty;
            }
            long start = (long)bv.ByteOffset + acc.ByteOffset;
            long needed = (long)(acc.Count - 1) * stride + elemByteSize;
            long bvEnd = (long)bv.ByteOffset + bv.ByteLength;
            if (start < 0 || needed < 0 || start + needed > bvEnd || bvEnd > binSpan.Length)
            {
                throw new InvalidDataException(
                    $"GLB '{sourceName}' accessor slice [{start}..{start + needed}] out of bufferView/BIN bounds ({binSpan.Length} bytes).");
            }
            return binSpan.Slice((int)start, (int)needed);
        }

        private static int ReadIndex(ReadOnlySpan<byte> view, int offset, int componentType, int vertCount, string sourceName)
        {
            uint val = componentType switch
            {
                ComponentUnsignedByte => view[offset],
                ComponentUnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(offset, 2)),
                ComponentUnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(view.Slice(offset, 4)),
                _ => throw new InvalidDataException($"GLB '{sourceName}' unsupported index componentType {componentType}.")
            };
            if (val >= (uint)vertCount)
            {
                throw new InvalidDataException($"GLB '{sourceName}' index {val} out of vertex bounds [0..{vertCount - 1}].");
            }
            return (int)val;
        }
    }
}
