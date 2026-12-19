using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core
{
    public sealed class DecodedKitMesh
    {
        public static readonly DecodedKitMesh Empty = new(
            Array.Empty<Vector3>(),
            Array.Empty<Vector3>(),
            Array.Empty<Vector2>(),
            Array.Empty<Vector4>(),
            Array.Empty<int>(),
            Vector3.Zero,
            Vector3.Zero);

        public DecodedKitMesh(
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwIndices,
            Vector3 boundsMin,
            Vector3 boundsMax)
        {
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            CwIndices = cwIndices;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
        }

        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwIndices { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public bool IsEmpty => Positions.Length == 0 || CwIndices.Length == 0;
    }

    /// <summary>
    /// Pure-C# binary glTF 2.0 (<c>.glb</c>) decoder for Brokkr Sion modular architectural kit pieces.
    /// Zero Godot dependencies: decodes POSITION, NORMAL, TEXCOORD_0, optional COLOR_0.b (baked reveal AO),
    /// maps semantic material names to shader palette IDs (including 29/30/31 instance-substituted slots)
    /// into COLOR.g, and flips glTF CCW triangles to Godot CW <c>cull_back</c> winding.
    /// </summary>
    public static class SionKitGlbDecoder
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

        public static DecodedKitMesh DecodeFile(string glbPath, ConstructiveFacadeStyle defaultStyle = ConstructiveFacadeStyle.HeritageOldTown)
        {
            if (string.IsNullOrWhiteSpace(glbPath) || !File.Exists(glbPath))
            {
                return DecodedKitMesh.Empty;
            }
            byte[] bytes = File.ReadAllBytes(glbPath);
            return DecodeBytes(bytes, defaultStyle, glbPath);
        }

        public static DecodedKitMesh DecodeBytes(
            ReadOnlySpan<byte> glbBytes,
            ConstructiveFacadeStyle defaultStyle = ConstructiveFacadeStyle.HeritageOldTown,
            string sourceName = "<memory>")
        {
            if (glbBytes.Length < 12)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' too small ({glbBytes.Length} bytes).");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(0, 4));
            if (magic != GlbMagic)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' invalid magic 0x{magic:X8}.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(4, 4));
            if (version != GlbVersion2)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' unsupported version {version}.");
            }

            uint totalLengthU = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(8, 4));
            if (totalLengthU < 12u || totalLengthU > (uint)glbBytes.Length)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' declared length {totalLengthU} out of bounds ({glbBytes.Length} bytes).");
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
                    throw new InvalidDataException($"Kit GLB '{sourceName}' truncated chunk header at {cursor}.");
                }
                uint chunkLenU = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(cursor, 4));
                uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(glbBytes.Slice(cursor + 4, 4));
                cursor += 8;
                if ((ulong)cursor + chunkLenU > (ulong)totalLength)
                {
                    throw new InvalidDataException($"Kit GLB '{sourceName}' chunk length {chunkLenU} exceeds total {totalLength}.");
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
                throw new InvalidDataException($"Kit GLB '{sourceName}' missing JSON chunk.");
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
            var outCol = new List<Vector4>(1024);
            var outIdx = new List<int>(2048);
            var boundsMin = new Vector3(float.PositiveInfinity);
            var boundsMax = new Vector3(float.NegativeInfinity);

            var visited = new HashSet<int>();
            for (int i = 0; i < rootNodes.Length; i++)
            {
                WalkNode(
                    rootNodes[i], nodes, meshes, materialPalettes, defaultStyle,
                    accessors, bufferViews, binSpan,
                    Matrix4x4.Identity, parentIsIdentity: true,
                    visited, depth: 0, sourceName,
                    outPos, outNorm, outUv, outCol, outIdx,
                    ref boundsMin, ref boundsMax);
            }

            if (outPos.Count == 0 || outIdx.Count == 0)
            {
                return DecodedKitMesh.Empty;
            }

            return new DecodedKitMesh(
                outPos.ToArray(),
                outNorm.ToArray(),
                outUv.ToArray(),
                outCol.ToArray(),
                outIdx.ToArray(),
                boundsMin,
                boundsMax);
        }

        private readonly record struct BufferViewInfo(int Buffer, int ByteOffset, int ByteLength, int ByteStride);
        private readonly record struct AccessorInfo(int BufferView, int ByteOffset, int ComponentType, int Count, string Type);
        private readonly record struct PrimitiveDef(int PositionAccessor, int NormalAccessor, int UvAccessor, int Color0Accessor, int IndexAccessor, int MaterialIndex, int Mode);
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
                    throw new InvalidDataException($"Kit GLB '{sourceName}' invalid negative bufferView at {i}.");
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
                if (byteOffset < 0 || count < 0)
                {
                    throw new InvalidDataException($"Kit GLB '{sourceName}' invalid negative accessor at {i}.");
                }
                result[i++] = new AccessorInfo(bv, byteOffset, compType, count, type);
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
                result[i++] = SionKitCatalog.ResolveSemanticMaterialPaletteId(name);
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
                    int posAcc = -1, nrmAcc = -1, uvAcc = -1, col0Acc = -1;
                    if (pElem.TryGetProperty("attributes", out var attrElem) && attrElem.ValueKind == JsonValueKind.Object)
                    {
                        if (attrElem.TryGetProperty("POSITION", out var posProp)) posAcc = posProp.GetInt32();
                        if (attrElem.TryGetProperty("NORMAL", out var nrmProp)) nrmAcc = nrmProp.GetInt32();
                        if (attrElem.TryGetProperty("TEXCOORD_0", out var uvProp)) uvAcc = uvProp.GetInt32();
                        if (attrElem.TryGetProperty("COLOR_0", out var c0Prop)) col0Acc = c0Prop.GetInt32();
                    }
                    int idxAcc = pElem.TryGetProperty("indices", out var idxProp) ? idxProp.GetInt32() : -1;
                    int matIdx = pElem.TryGetProperty("material", out var matProp) ? matProp.GetInt32() : -1;
                    if (mode != ModeTriangles)
                    {
                        throw new InvalidDataException($"Kit GLB '{sourceName}' mesh {mi} prim {pi} unsupported mode {mode}.");
                    }
                    prims[pi++] = new PrimitiveDef(posAcc, nrmAcc, uvAcc, col0Acc, idxAcc, matIdx, mode);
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
                        throw new InvalidDataException($"Kit GLB '{sourceName}' node {ni} matrix must have 16 elements.");
                    }
                    int k = 0;
                    foreach (var v in matArr.EnumerateArray())
                    {
                        m[k++] = v.GetSingle();
                    }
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
                        Vector3 t = hasT ? new Vector3(tArr[0].GetSingle(), tArr[1].GetSingle(), tArr[2].GetSingle()) : Vector3.Zero;
                        Quaternion r = hasR ? new Quaternion(rArr[0].GetSingle(), rArr[1].GetSingle(), rArr[2].GetSingle(), rArr[3].GetSingle()) : Quaternion.Identity;
                        Vector3 s = hasS ? new Vector3(sArr[0].GetSingle(), sArr[1].GetSingle(), sArr[2].GetSingle()) : Vector3.One;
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
                    throw new InvalidDataException($"Kit GLB '{sourceName}' scene index {sceneIdx} out of range.");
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
            for (int i = 0; i < nodeCount; i++) all[i] = i;
            return all;
        }

        private static void WalkNode(
            int nodeIdx,
            NodeDef[] nodes,
            MeshDef[] meshes,
            byte[] materialPalettes,
            ConstructiveFacadeStyle defaultStyle,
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
            List<Vector4> outCol,
            List<int> outIdx,
            ref Vector3 boundsMin,
            ref Vector3 boundsMax)
        {
            if ((uint)nodeIdx >= (uint)nodes.Length || depth > 64 || !visited.Add(nodeIdx))
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' invalid or cyclic node {nodeIdx}.");
            }

            ref readonly var node = ref nodes[nodeIdx];
            bool worldIsIdentity = parentIsIdentity && node.IsIdentity;
            Matrix4x4 world = worldIsIdentity
                ? Matrix4x4.Identity
                : (parentIsIdentity ? node.LocalTransform : (node.IsIdentity ? parentWorld : node.LocalTransform * parentWorld));

            if (node.MeshIndex >= 0 && node.MeshIndex < meshes.Length)
            {
                EmitMesh(
                    in meshes[node.MeshIndex], materialPalettes, defaultStyle,
                    accessors, bufferViews, binSpan,
                    in world, worldIsIdentity, sourceName,
                    outPos, outNorm, outUv, outCol, outIdx,
                    ref boundsMin, ref boundsMax);
            }

            for (int i = 0; i < node.Children.Length; i++)
            {
                WalkNode(
                    node.Children[i], nodes, meshes, materialPalettes, defaultStyle,
                    accessors, bufferViews, binSpan,
                    world, worldIsIdentity, visited, depth + 1, sourceName,
                    outPos, outNorm, outUv, outCol, outIdx,
                    ref boundsMin, ref boundsMax);
            }

            visited.Remove(nodeIdx);
        }

        private static void EmitMesh(
            in MeshDef mesh,
            byte[] materialPalettes,
            ConstructiveFacadeStyle defaultStyle,
            AccessorInfo[] accessors,
            BufferViewInfo[] bufferViews,
            ReadOnlySpan<byte> binSpan,
            in Matrix4x4 world,
            bool worldIsIdentity,
            string sourceName,
            List<Vector3> outPos,
            List<Vector3> outNorm,
            List<Vector2> outUv,
            List<Vector4> outCol,
            List<int> outIdx,
            ref Vector3 boundsMin,
            ref Vector3 boundsMax)
        {
            Matrix4x4 normalMat = Matrix4x4.Identity;
            bool mirrored = false;
            if (!worldIsIdentity)
            {
                mirrored = world.GetDeterminant() < 0f;
                normalMat = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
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
                ReadOnlySpan<byte> posView = SliceAccessorData(posAcc, 12, bufferViews, binSpan, sourceName, out int posStride);

                bool hasNorm = prim.NormalAccessor >= 0 && (uint)prim.NormalAccessor < (uint)accessors.Length;
                ReadOnlySpan<byte> nrmView = ReadOnlySpan<byte>.Empty;
                int nrmStride = 12, nrmCount = 0;
                if (hasNorm)
                {
                    AccessorInfo nrmAcc = accessors[prim.NormalAccessor];
                    nrmCount = nrmAcc.Count;
                    nrmView = SliceAccessorData(nrmAcc, 12, bufferViews, binSpan, sourceName, out nrmStride);
                }

                bool hasUv = prim.UvAccessor >= 0 && (uint)prim.UvAccessor < (uint)accessors.Length;
                ReadOnlySpan<byte> uvView = ReadOnlySpan<byte>.Empty;
                int uvStride = 8, uvCount = 0;
                if (hasUv)
                {
                    AccessorInfo uvAcc = accessors[prim.UvAccessor];
                    if (uvAcc.ComponentType == ComponentFloat && string.Equals(uvAcc.Type, "VEC2", StringComparison.Ordinal))
                    {
                        uvCount = uvAcc.Count;
                        uvView = SliceAccessorData(uvAcc, 8, bufferViews, binSpan, sourceName, out uvStride);
                    }
                    else
                    {
                        hasUv = false;
                    }
                }

                bool hasCol0 = prim.Color0Accessor >= 0 && (uint)prim.Color0Accessor < (uint)accessors.Length;
                ReadOnlySpan<byte> colView = ReadOnlySpan<byte>.Empty;
                int colStride = 0, colCount = 0, colCompType = 0;
                if (hasCol0)
                {
                    AccessorInfo colAcc = accessors[prim.Color0Accessor];
                    int comps = colAcc.Type == "VEC4" ? 4 : (colAcc.Type == "VEC3" ? 3 : 0);
                    int compBytes = colAcc.ComponentType switch
                    {
                        ComponentUnsignedByte => 1,
                        ComponentUnsignedShort => 2,
                        ComponentFloat => 4,
                        _ => 0,
                    };
                    if (comps >= 3 && compBytes > 0)
                    {
                        colCompType = colAcc.ComponentType;
                        colCount = colAcc.Count;
                        colView = SliceAccessorData(colAcc, comps * compBytes, bufferViews, binSpan, sourceName, out colStride);
                    }
                    else
                    {
                        hasCol0 = false;
                    }
                }

                byte palId = (prim.MaterialIndex >= 0 && prim.MaterialIndex < materialPalettes.Length)
                    ? materialPalettes[prim.MaterialIndex]
                    : SionKitCatalog.PalInstanceWall;
                float packedG = ConstructiveKitCatalog.PackPaletteColorG(palId, hasWindows: false, defaultStyle);

                int baseV = outPos.Count;
                int vertCount = posAcc.Count;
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
                        n = lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.UnitZ;
                    }
                    else
                    {
                        n = Vector3.UnitZ;
                    }
                    outNorm.Add(n);

                    Vector2 uv = Vector2.Zero;
                    if (hasUv && v < uvCount)
                    {
                        int uOff = v * uvStride;
                        uv = new Vector2(
                            BinaryPrimitives.ReadSingleLittleEndian(uvView.Slice(uOff, 4)),
                            BinaryPrimitives.ReadSingleLittleEndian(uvView.Slice(uOff + 4, 4)));
                    }
                    outUv.Add(uv);

                    float ao = 0.95f;
                    if (hasCol0 && v < colCount)
                    {
                        int cOff = v * colStride;
                        ao = colCompType switch
                        {
                            ComponentUnsignedByte => colView[cOff + 2] / 255f,
                            ComponentUnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(colView.Slice(cOff + 4, 2)) / 65535f,
                            ComponentFloat => BinaryPrimitives.ReadSingleLittleEndian(colView.Slice(cOff + 8, 4)),
                            _ => 0.95f,
                        };
                        ao = Math.Clamp(ao, 0.25f, 1.0f);
                    }
                    outCol.Add(new Vector4(0f, packedG, ao, 0f));
                }

                if (prim.IndexAccessor >= 0 && (uint)prim.IndexAccessor < (uint)accessors.Length)
                {
                    AccessorInfo idxAcc = accessors[prim.IndexAccessor];
                    int idxElemSize = idxAcc.ComponentType switch
                    {
                        ComponentUnsignedByte => 1,
                        ComponentUnsignedShort => 2,
                        ComponentUnsignedInt => 4,
                        _ => throw new InvalidDataException($"Kit GLB '{sourceName}' unsupported index componentType {idxAcc.ComponentType}."),
                    };
                    ReadOnlySpan<byte> idxView = SliceAccessorData(idxAcc, idxElemSize, bufferViews, binSpan, sourceName, out int idxStride);
                    for (int k = 0; k + 2 < idxAcc.Count; k += 3)
                    {
                        int i0 = ReadIndex(idxView, k * idxStride, idxAcc.ComponentType, vertCount, sourceName);
                        int i1 = ReadIndex(idxView, (k + 1) * idxStride, idxAcc.ComponentType, vertCount, sourceName);
                        int i2 = ReadIndex(idxView, (k + 2) * idxStride, idxAcc.ComponentType, vertCount, sourceName);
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
                    for (int k = 0; k + 2 < vertCount; k += 3)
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
            if (acc.BufferView < 0 || (uint)acc.BufferView >= (uint)bufferViews.Length)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' accessor bufferView {acc.BufferView} out of range.");
            }
            BufferViewInfo bv = bufferViews[acc.BufferView];
            stride = bv.ByteStride > 0 ? bv.ByteStride : elemByteSize;
            int start = bv.ByteOffset + acc.ByteOffset;
            int required = acc.Count > 0 ? (acc.Count - 1) * stride + elemByteSize : 0;
            if (start < 0 || start + required > binSpan.Length)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' accessor data out of BIN bounds.");
            }
            return binSpan.Slice(start, required);
        }

        private static int ReadIndex(ReadOnlySpan<byte> data, int byteOffset, int componentType, int vertCount, string sourceName)
        {
            int idx = componentType switch
            {
                ComponentUnsignedByte => data[byteOffset],
                ComponentUnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(byteOffset, 2)),
                ComponentUnsignedInt => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(byteOffset, 4))),
                _ => throw new InvalidDataException($"Kit GLB '{sourceName}' invalid index type {componentType}."),
            };
            if ((uint)idx >= (uint)vertCount)
            {
                throw new InvalidDataException($"Kit GLB '{sourceName}' index {idx} out of vertex bounds {vertCount}.");
            }
            return idx;
        }
    }
}
