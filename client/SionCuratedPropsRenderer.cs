using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Client-side batched <see cref="MultiMeshInstance3D"/> renderer for curated photo-matched
/// Sion street furniture GLBs (<c>civic_plaza</c>, <c>rhone_embankment</c>, <c>chateaux_alley</c>).
/// Driven by <c>assets/kits/sion/sion_curated_placements.json</c> with exact runtime
/// <c>streets_sion.rstr</c> barycentric deck grounding and zero wire/physics coupling.
/// </summary>
public sealed partial class SionCuratedPropsRenderer : Node3D
{
    public const float SmallFurnitureMaxDistM = 260f;
    public const float LandmarkMaxDistM = 900f;

    private const float RebuildMoveThresholdSq = 8.0f * 8.0f;
    private const float RebuildTurnCosThreshold = 0.866f;
    private const float FrustumCullMinDistSq = 48.0f * 48.0f;
    private const float FrustumRearConeCosSq = 0.35f * 0.35f;

    private const uint GlbMagic = 0x46546C67u;
    private const uint GlbVersion2 = 2u;
    private const uint ChunkTypeJson = 0x4E4F534Au;
    private const uint ChunkTypeBin = 0x004E4942u;
    private const int ComponentUnsignedByte = 5121;
    private const int ComponentUnsignedShort = 5123;
    private const int ComponentUnsignedInt = 5125;
    private const int ComponentFloat = 5126;
    private const int ModeTriangles = 4;

    private sealed class CuratedPlacementSpec
    {
        public string Kit { get; init; } = string.Empty;
        public string Asset { get; init; } = string.Empty;
        public float X { get; init; }
        public float Z { get; init; }
        public float YOffset { get; init; }
        public float YawDeg { get; init; }
        public float Scale { get; init; } = 1f;
        public bool AlignToSlope { get; init; }
        public float CullDistM { get; init; } = SmallFurnitureMaxDistM;
        public bool Shadow { get; init; } = true;
    }

    private sealed class PrecomputedInstance
    {
        public Godot.Vector3 Position;
        public Transform3D WorldXform;
        public float CullDistSq;
    }

    private sealed class AssetBatch
    {
        public string AssetKey = string.Empty;
        public MultiMesh MultiMesh = null!;
        public MultiMeshInstance3D Instance = null!;
        public bool WantsShadow;
        public readonly List<PrecomputedInstance> Items = new(16);
        public readonly List<int> VisibleIndices = new(16);
    }

    private readonly Dictionary<string, StandardMaterial3D> _materialCache = new(StringComparer.Ordinal);
    private readonly List<AssetBatch> _batches = new(32);
    private readonly Dictionary<string, AssetBatch> _batchByKey = new(StringComparer.Ordinal);
    private string? _boundDir;
    private bool _manifestLoaded;
    private bool _loadAttempted;
    private bool _shadowsEnabled = true;

    private Godot.Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
    private Godot.Vector2 _lastCamFwdXz = new(0f, 1f);
    private bool _lastCamConeActive;

    public bool IsLoaded => _manifestLoaded;
    public int TotalPropCount { get; private set; }
    public int VisiblePropCount { get; private set; }
    public int BatchCount => _batches.Count;
    public double LoadTimeMs { get; private set; }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var budget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);
        SetShadowsEnabled(budget.ShelterShadow);
    }

    public void SetShadowsEnabled(bool enabled)
    {
        _shadowsEnabled = enabled;
        for (int i = 0; i < _batches.Count; i++)
        {
            var b = _batches[i];
            if (IsInstanceValid(b.Instance))
            {
                b.Instance.CastShadow = (_shadowsEnabled && b.WantsShadow)
                    ? GeometryInstance3D.ShadowCastingSetting.On
                    : GeometryInstance3D.ShadowCastingSetting.Off;
            }
        }
    }

    public void Invalidate()
    {
        _lastCamPos = new Godot.Vector3(float.NaN, float.NaN, float.NaN);
        _lastCamFwdXz = new Godot.Vector2(0f, 1f);
        _lastCamConeActive = false;
    }

    public void HideProps()
    {
        Visible = false;
        VisiblePropCount = 0;
    }

    public void Sync(SionMapData sionMap, Godot.Vector3 camPos)
    {
        if (sionMap.Streets.PopulatedTileCount == 0)
        {
            HideProps();
            return;
        }

        if (!_loadAttempted)
        {
            LoadManifestAndBuild(sionMap);
        }
        else if (!string.Equals(_boundDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            RebindToMap(sionMap);
        }

        if (!_manifestLoaded || _batches.Count == 0)
        {
            HideProps();
            return;
        }

        Visible = true;

        Godot.Vector2 camFwdXz = new(0f, 1f);
        bool useCamCone = false;
        var cam = GetViewport()?.GetCamera3D();
        if (cam is not null)
        {
            Godot.Vector3 fwd = -cam.GlobalTransform.Basis.Z;
            if (MathF.Abs(fwd.Y) <= 0.50f)
            {
                float lenSq = fwd.X * fwd.X + fwd.Z * fwd.Z;
                if (lenSq > 1e-4f)
                {
                    float inv = 1f / MathF.Sqrt(lenSq);
                    camFwdXz = new Godot.Vector2(fwd.X * inv, fwd.Z * inv);
                    useCamCone = true;
                }
            }
        }

        bool movedFar = !_lastCamPos.IsFinite() || _lastCamPos.DistanceSquaredTo(camPos) >= RebuildMoveThresholdSq;
        bool coneToggled = useCamCone != _lastCamConeActive;
        bool turnedFar = useCamCone && (_lastCamFwdXz.X * camFwdXz.X + _lastCamFwdXz.Y * camFwdXz.Y) < RebuildTurnCosThreshold;
        if (!movedFar && !coneToggled && !turnedFar)
        {
            return;
        }

        _lastCamPos = camPos;
        _lastCamConeActive = useCamCone;
        if (useCamCone)
        {
            _lastCamFwdXz = camFwdXz;
        }
        RebuildBatches(camPos, useCamCone ? camFwdXz : null);
    }

    public override void _ExitTree()
    {
        ReleaseResources();
        base._ExitTree();
    }

    private void ReleaseResources()
    {
        for (int i = 0; i < _batches.Count; i++)
        {
            var b = _batches[i];
            if (b.MultiMesh is not null)
            {
                var mesh = b.MultiMesh.Mesh;
                if (IsInstanceValid(b.Instance))
                {
                    b.Instance.Multimesh = null;
                }
                b.MultiMesh.Mesh = null;
                if (mesh is not null && IsInstanceValid(mesh))
                {
                    mesh.Dispose();
                }
                if (IsInstanceValid(b.MultiMesh))
                {
                    b.MultiMesh.Dispose();
                }
            }
            if (IsInstanceValid(b.Instance))
            {
                b.Instance.QueueFree();
            }
            b.Items.Clear();
            b.VisibleIndices.Clear();
        }
        _batches.Clear();
        _batchByKey.Clear();

        foreach (var kv in _materialCache)
        {
            if (kv.Value is not null && IsInstanceValid(kv.Value))
            {
                kv.Value.Dispose();
            }
        }
        _materialCache.Clear();

        TotalPropCount = 0;
        VisiblePropCount = 0;
        _boundDir = null;
        _manifestLoaded = false;
        _loadAttempted = false;
        Invalidate();
    }

    private void RebindToMap(SionMapData sionMap)
    {
        ReleaseResources();
        LoadManifestAndBuild(sionMap);
    }

    private void LoadManifestAndBuild(SionMapData sionMap)
    {
        _loadAttempted = true;
        long t0 = Stopwatch.GetTimestamp();

        string kitsDir;
        try
        {
            kitsDir = SionKitLibrary.LocateKitsDirectory();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"SionCuratedPropsRenderer: kits/sion directory unavailable ({ex.Message}).");
            return;
        }

        string manifestPath = Path.Combine(kitsDir, "sion_curated_placements.json");
        if (!File.Exists(manifestPath))
        {
            GD.PushWarning($"SionCuratedPropsRenderer: missing '{manifestPath}'.");
            return;
        }

        List<CuratedPlacementSpec> specs;
        try
        {
            specs = ParseManifest(manifestPath);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"SionCuratedPropsRenderer: failed reading '{manifestPath}': {ex.Message}");
            return;
        }

        if (specs.Count == 0)
        {
            return;
        }

        // Group specs by kit/asset and load each unique GLB exactly once.
        var deckCache = new Dictionary<(int, int), UnpackedStreetTile?>();
        int placed = 0;
        int ungrounded = 0;

        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            string key = $"{spec.Kit}/{spec.Asset}";
            if (!_batchByKey.TryGetValue(key, out var batch))
            {
                string glbPath = Path.Combine(kitsDir, spec.Kit, $"{spec.Asset}.glb");
                if (!File.Exists(glbPath))
                {
                    GD.PushWarning($"SionCuratedPropsRenderer: missing GLB '{glbPath}'.");
                    continue;
                }

                ArrayMesh? mesh;
                try
                {
                    mesh = DecodeGlbToMultiSurfaceMesh(glbPath);
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"SionCuratedPropsRenderer: failed decoding '{glbPath}': {ex.Message}");
                    continue;
                }
                if (mesh is null || mesh.GetSurfaceCount() == 0)
                {
                    continue;
                }

                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    UseCustomData = false,
                    Mesh = mesh
                };
                var mmi = new MultiMeshInstance3D
                {
                    Name = $"Curated_{spec.Asset}",
                    Multimesh = mm,
                    CastShadow = (_shadowsEnabled && spec.Shadow)
                        ? GeometryInstance3D.ShadowCastingSetting.On
                        : GeometryInstance3D.ShadowCastingSetting.Off,
                    PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                    Visible = false
                };
                AddChild(mmi);

                batch = new AssetBatch
                {
                    AssetKey = key,
                    MultiMesh = mm,
                    Instance = mmi,
                    WantsShadow = spec.Shadow
                };
                _batches.Add(batch);
                _batchByKey[key] = batch;
            }

            if (!TrySampleDeckExact(sionMap.Streets, deckCache, spec.X, spec.Z, out float groundY, out Godot.Vector3 groundNormal))
            {
                // Wall-mounted props sit ~3cm outside a facade edge where RSTR may stop slightly short:
                // probe outward along the prop's facing normal before falling back.
                float yawRadProbe = spec.YawDeg * (MathF.PI / 180f);
                float fx = MathF.Sin(yawRadProbe);
                float fz = MathF.Cos(yawRadProbe);
                bool found = false;
                for (int step = 1; step <= 2 && !found; step++)
                {
                    float dist = step * 0.6f;
                    found = TrySampleDeckExact(sionMap.Streets, deckCache, spec.X + fx * dist, spec.Z + fz * dist, out groundY, out groundNormal);
                }
                if (!found)
                {
                    float fallback = sionMap.Streets.SampleStreetMaxY(spec.X, spec.Z);
                    if (float.IsFinite(fallback))
                    {
                        groundY = fallback;
                        groundNormal = Godot.Vector3.Up;
                    }
                    else
                    {
                        ungrounded++;
                        continue;
                    }
                }
            }

            float yawRad = spec.YawDeg * (MathF.PI / 180f);
            Basis basis;
            if (spec.AlignToSlope && groundNormal.Y > 0.5f)
            {
                Godot.Vector3 up = groundNormal.Normalized();
                Godot.Vector3 fwd = new(MathF.Sin(yawRad), 0f, MathF.Cos(yawRad));
                Godot.Vector3 right = up.Cross(fwd);
                if (right.LengthSquared() < 1e-6f)
                {
                    right = Godot.Vector3.Right;
                }
                else
                {
                    right = right.Normalized();
                }
                fwd = right.Cross(up).Normalized();
                basis = new Basis(right, up, fwd);
            }
            else
            {
                basis = new Basis(Godot.Vector3.Up, yawRad);
            }

            float sc = spec.Scale > 0.01f ? spec.Scale : 1f;
            basis *= Basis.FromScale(new Godot.Vector3(sc, sc, sc));

            var pos = new Godot.Vector3(spec.X, groundY + spec.YOffset, spec.Z);
            float cullDist = spec.CullDistM > 1f ? spec.CullDistM : SmallFurnitureMaxDistM;
            batch.Items.Add(new PrecomputedInstance
            {
                Position = pos,
                WorldXform = new Transform3D(basis, pos),
                CullDistSq = cullDist * cullDist
            });
            placed++;
        }

        _boundDir = sionMap.DirectoryPath;
        TotalPropCount = placed;
        _manifestLoaded = placed > 0;
        LoadTimeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        Invalidate();

        GD.Print($"SionCuratedPropsRenderer: placed {placed} curated props across {_batches.Count} MultiMesh batches ({ungrounded} skipped ungrounded) in {LoadTimeMs:F1} ms.");
    }

    private void RebuildBatches(Godot.Vector3 camPos, Godot.Vector2? camFwdXz)
    {
        int totalVis = 0;
        for (int b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            var vis = batch.VisibleIndices;
            vis.Clear();

            var items = batch.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                float dx = item.Position.X - camPos.X;
                float dz = item.Position.Z - camPos.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 > item.CullDistSq)
                {
                    continue;
                }
                if (camFwdXz.HasValue && d2 > FrustumCullMinDistSq)
                {
                    float dot = dx * camFwdXz.Value.X + dz * camFwdXz.Value.Y;
                    if (dot < 0f && dot * dot > d2 * FrustumRearConeCosSq)
                    {
                        continue;
                    }
                }
                vis.Add(i);
            }

            int cnt = vis.Count;
            totalVis += cnt;
            if (cnt == 0)
            {
                batch.MultiMesh.InstanceCount = 0;
                batch.Instance.Visible = false;
                continue;
            }

            batch.MultiMesh.InstanceCount = cnt;
            for (int j = 0; j < cnt; j++)
            {
                batch.MultiMesh.SetInstanceTransform(j, items[vis[j]].WorldXform);
            }
            batch.Instance.Visible = true;
        }
        VisiblePropCount = totalVis;
    }

    private static List<CuratedPlacementSpec> ParseManifest(string path)
    {
        var result = new List<CuratedPlacementSpec>(128);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("placements", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (var el in arr.EnumerateArray())
        {
            string kit = el.GetProperty("kit").GetString() ?? string.Empty;
            string asset = el.GetProperty("asset").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(kit) || string.IsNullOrWhiteSpace(asset))
            {
                continue;
            }
            result.Add(new CuratedPlacementSpec
            {
                Kit = kit,
                Asset = asset,
                X = el.GetProperty("x").GetSingle(),
                Z = el.GetProperty("z").GetSingle(),
                YOffset = el.TryGetProperty("yOffset", out var yo) ? yo.GetSingle() : 0f,
                YawDeg = el.TryGetProperty("yawDeg", out var yd) ? yd.GetSingle() : 0f,
                Scale = el.TryGetProperty("scale", out var sc) ? sc.GetSingle() : 1f,
                AlignToSlope = el.TryGetProperty("alignToSlope", out var al) && al.GetBoolean(),
                CullDistM = el.TryGetProperty("cullDistM", out var cd) ? cd.GetSingle() : SmallFurnitureMaxDistM,
                Shadow = !el.TryGetProperty("shadow", out var sh) || sh.GetBoolean()
            });
        }
        return result;
    }

    // -----------------------------------------------------------------------
    // Exact barycentric RSTR deck grounding (curbs, retaining walls & skirts excluded)
    // -----------------------------------------------------------------------
    private static bool TrySampleDeckExact(
        SionStreetCatalog streets,
        Dictionary<(int, int), UnpackedStreetTile?> tileCache,
        float x,
        float z,
        out float deckY,
        out Godot.Vector3 deckNormal)
    {
        deckY = float.NegativeInfinity;
        deckNormal = Godot.Vector3.Up;

        int tx = Math.Clamp((int)MathF.Floor((x + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
        int tz = Math.Clamp((int)MathF.Floor((z + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
        var key = (tx, tz);
        if (!tileCache.TryGetValue(key, out var tile))
        {
            streets.TryGetTile(tx, tz, out tile);
            tileCache[key] = tile;
        }
        if (tile is null || tile.CwRenderIndices.Length < 3)
        {
            return false;
        }

        const float curbSurfNorm = (float)SionStreetSurfaceClass.GraniteCurb / 255f;
        const float curbEps = 0.5f / 255f;
        var pos = tile.Positions;
        var norm = tile.Normals;
        var cols = tile.ColorsRgba;
        var idx = tile.CwRenderIndices;

        bool hit = false;
        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            int i0 = idx[i];
            if (MathF.Abs(cols[i0].X - curbSurfNorm) < curbEps)
            {
                continue;
            }
            int feat = (int)MathF.Round(cols[i0].Y * 255f);
            if ((feat & (int)SionStreetFeatureMask.OuterSkirt) != 0)
            {
                continue;
            }
            if (norm[i0].Y < 0.45f)
            {
                continue;
            }

            int i1 = idx[i + 1];
            int i2 = idx[i + 2];
            var p0 = pos[i0];
            var p1 = pos[i1];
            var p2 = pos[i2];

            float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X)) - 0.02f;
            float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X)) + 0.02f;
            if (x < minX || x > maxX) continue;
            float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z)) - 0.02f;
            float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z)) + 0.02f;
            if (z < minZ || z > maxZ) continue;

            float v0x = p1.X - p0.X, v0z = p1.Z - p0.Z;
            float v1x = p2.X - p0.X, v1z = p2.Z - p0.Z;
            float denom = v0x * v1z - v0z * v1x;
            if (MathF.Abs(denom) < 1e-6f) continue;

            float dx = x - p0.X, dz = z - p0.Z;
            float invD = 1f / denom;
            float u = (dx * v1z - dz * v1x) * invD;
            float v = (v0x * dz - v0z * dx) * invD;
            if (u < -0.01f || v < -0.01f || u + v > 1.01f) continue;

            float y = p0.Y + u * (p1.Y - p0.Y) + v * (p2.Y - p0.Y);
            if (y > deckY)
            {
                deckY = y;
                float w = 1f - u - v;
                var n = norm[i0] * w + norm[i1] * u + norm[i2] * v;
                deckNormal = new Godot.Vector3(n.X, n.Y, n.Z).Normalized();
                hit = true;
            }
        }

        if (hit)
        {
            return true;
        }

        float cellY = tile.SampleHorizontalDeckY(x, z);
        if (float.IsFinite(cellY))
        {
            deckY = cellY;
            deckNormal = Godot.Vector3.Up;
            return true;
        }
        return false;
    }

    // -----------------------------------------------------------------------
    // Compact GLB 2.0 multi-surface PBR decoder (preserves semantic materials)
    // -----------------------------------------------------------------------
    private readonly record struct BufferViewInfo(int ByteOffset, int ByteLength, int ByteStride);
    private readonly record struct AccessorInfo(int BufferView, int ByteOffset, int ComponentType, int Count, string Type);
    private readonly record struct PrimDef(int Pos, int Norm, int Uv, int Idx, int MatIdx, int Mode);
    private readonly record struct NodeDef(int MeshIdx, int[] Children, Matrix4x4 LocalXform);

    private sealed class SurfaceAccum
    {
        public readonly List<Godot.Vector3> Pos = new(128);
        public readonly List<Godot.Vector3> Norm = new(128);
        public readonly List<Godot.Vector2> Uv = new(128);
        public readonly List<int> Idx = new(256);
    }

    private ArrayMesh? DecodeGlbToMultiSurfaceMesh(string glbPath)
    {
        byte[] bytes = File.ReadAllBytes(glbPath);
        if (bytes.Length < 12) return null;

        ReadOnlySpan<byte> span = bytes;
        if (BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0, 4)) != GlbMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4)) != GlbVersion2)
        {
            throw new InvalidDataException($"Invalid GLB header in '{glbPath}'.");
        }

        ulong totalLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4));
        if (totalLen < 12UL || totalLen > (ulong)bytes.Length)
        {
            throw new InvalidDataException($"Invalid GLB length {totalLen} in '{glbPath}' ({bytes.Length} bytes).");
        }
        int jsonOff = -1, jsonLen = 0, binOff = -1, binLen = 0;
        ulong cur = 12UL;
        while (cur + 8UL <= totalLen)
        {
            int cOff = (int)cur;
            ulong cLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(cOff, 4));
            uint cType = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(cOff + 4, 4));
            cur += 8UL;
            if (cLen > totalLen - cur)
            {
                throw new InvalidDataException($"Truncated GLB chunk length {cLen} at offset {cur} in '{glbPath}'.");
            }
            if (cType == ChunkTypeJson && jsonOff < 0) { jsonOff = (int)cur; jsonLen = (int)cLen; }
            else if (cType == ChunkTypeBin && binOff < 0) { binOff = (int)cur; binLen = (int)cLen; }
            cur += cLen;
        }
        if (jsonOff < 0 || jsonLen <= 0 || binOff < 0) return null;

        ReadOnlySpan<byte> bin = span.Slice(binOff, binLen);
        var reader = new Utf8JsonReader(span.Slice(jsonOff, jsonLen));
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;

        var bvs = ParseBufferViews(root);
        var accs = ParseAccessors(root);
        var matNames = ParseAndRegisterMaterials(root);
        var meshes = ParseMeshes(root);
        var nodes = ParseNodes(root);
        int[] roots = ParseRootNodes(root, nodes.Length);

        var accumByMat = new Dictionary<string, SurfaceAccum>(StringComparer.Ordinal);
        var visited = new HashSet<int>();
        for (int i = 0; i < roots.Length; i++)
        {
            WalkNode(roots[i], nodes, meshes, matNames, accs, bvs, bin, Matrix4x4.Identity, visited, accumByMat);
        }

        if (accumByMat.Count == 0) return null;

        var arrayMesh = new ArrayMesh();
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);

        int surfIdx = 0;
        foreach (var kv in accumByMat)
        {
            var sa = kv.Value;
            if (sa.Pos.Count == 0 || sa.Idx.Count < 3) continue;
            arr[(int)Mesh.ArrayType.Vertex] = sa.Pos.ToArray();
            arr[(int)Mesh.ArrayType.Normal] = sa.Norm.ToArray();
            arr[(int)Mesh.ArrayType.TexUV] = sa.Uv.ToArray();
            arr[(int)Mesh.ArrayType.Index] = sa.Idx.ToArray();
            arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            if (_materialCache.TryGetValue(kv.Key, out var mat))
            {
                arrayMesh.SurfaceSetMaterial(surfIdx, mat);
            }
            surfIdx++;
        }
        return surfIdx > 0 ? arrayMesh : null;
    }

    private string[] ParseAndRegisterMaterials(JsonElement root)
    {
        if (!root.TryGetProperty("materials", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }
        var names = new string[arr.GetArrayLength()];
        int i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var np) ? (np.GetString() ?? "default") : "default";
            names[i++] = name;
            if (_materialCache.ContainsKey(name))
            {
                continue;
            }
            _materialCache[name] = BuildWeatheredMaterial(name, el);
        }
        return names;
    }

    private static StandardMaterial3D BuildWeatheredMaterial(string name, JsonElement el)
    {
        float lr = 0.5f, lg = 0.5f, lb = 0.5f, alpha = 1f;
        float metallic = 0f;
        float roughness = 0.85f;
        if (el.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorFactor", out var bc) && bc.ValueKind == JsonValueKind.Array && bc.GetArrayLength() >= 3)
            {
                lr = bc[0].GetSingle();
                lg = bc[1].GetSingle();
                lb = bc[2].GetSingle();
                if (bc.GetArrayLength() >= 4) alpha = bc[3].GetSingle();
            }
            if (pbr.TryGetProperty("metallicFactor", out var mp)) metallic = mp.GetSingle();
            if (pbr.TryGetProperty("roughnessFactor", out var rp)) roughness = rp.GetSingle();
        }

        // Convert glTF linear baseColorFactor to Godot sRGB AlbedoColor (prevents double-linear darkening).
        var albedo = new Color(LinearToSrgb(lr), LinearToSrgb(lg), LinearToSrgb(lb), alpha);
        var mat = new StandardMaterial3D
        {
            ResourceName = name,
            AlbedoColor = albedo,
            Metallic = metallic,
            Roughness = roughness,
            CullMode = BaseMaterial3D.CullModeEnum.Back
        };

        // Subtle emissive passthrough if authored on the GLB material.
        if (el.TryGetProperty("emissiveFactor", out var ef) && ef.ValueKind == JsonValueKind.Array && ef.GetArrayLength() >= 3)
        {
            float er = ef[0].GetSingle(), eg = ef[1].GetSingle(), eb = ef[2].GetSingle();
            if (er > 0.001f || eg > 0.001f || eb > 0.001f)
            {
                float emStrength = 1.0f;
                if (el.TryGetProperty("extensions", out var ext) &&
                    ext.TryGetProperty("KHR_materials_emissive_strength", out var ks) &&
                    ks.TryGetProperty("emissiveStrength", out var sp))
                {
                    emStrength = sp.GetSingle();
                }
                mat.EmissionEnabled = true;
                mat.Emission = new Color(LinearToSrgb(er), LinearToSrgb(eg), LinearToSrgb(eb));
                mat.EmissionEnergyMultiplier = Math.Clamp(emStrength * 0.45f, 0.25f, 1.4f);
            }
        }

        // Curated Sion PBR tuning: keep weathered alpine contrast natural in midday sun.
        switch (name)
        {
            case "window_glass":
                mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                mat.AlbedoColor = new Color(0.56f, 0.71f, 0.78f, 0.34f);
                mat.Roughness = 0.08f;
                mat.Metallic = 0.06f;
                mat.MetallicSpecular = 0.85f;
                mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
                break;
            case "water_dark":
                mat.AlbedoColor = new Color(0.14f, 0.23f, 0.26f, 1f);
                mat.Roughness = 0.06f;
                mat.Metallic = 0.14f;
                mat.MetallicSpecular = 0.90f;
                break;
            case "canvas_white":
                mat.AlbedoColor = new Color(0.84f, 0.81f, 0.75f, 1f);
                mat.Roughness = 0.88f;
                break;
            case "frame_light":
                mat.AlbedoColor = new Color(0.76f, 0.74f, 0.70f, 1f);
                mat.Roughness = 0.56f;
                break;
            case "reflective_white":
                mat.AlbedoColor = new Color(0.82f, 0.81f, 0.78f, 1f);
                mat.Roughness = 0.32f;
                break;
            case "stone_trim":
                mat.AlbedoColor = new Color(0.68f, 0.65f, 0.59f, 1f);
                mat.Roughness = 0.88f;
                mat.Metallic = 0.02f;
                break;
            case "concrete_slab":
                mat.AlbedoColor = new Color(0.56f, 0.54f, 0.50f, 1f);
                mat.Roughness = 0.90f;
                mat.Metallic = 0.02f;
                break;
            case "plinth_stone":
                mat.AlbedoColor = new Color(0.49f, 0.47f, 0.44f, 1f);
                mat.Roughness = 0.90f;
                mat.Metallic = 0.02f;
                break;
            case "railing_green_grey":
                mat.AlbedoColor = new Color(0.26f, 0.34f, 0.30f, 1f);
                mat.Roughness = 0.48f;
                mat.Metallic = 0.52f;
                break;
            case "lamp_emissive":
            case "lamp_glow":
                // Abandoned daylight Sion lamps stay warm frosted amber without blowing out midday exposure.
                mat.AlbedoColor = new Color(0.86f, 0.80f, 0.66f, 1f);
                mat.Roughness = 0.28f;
                mat.EmissionEnabled = true;
                mat.Emission = new Color(1.0f, 0.84f, 0.58f);
                mat.EmissionEnergyMultiplier = 0.35f;
                break;
            case "shelter_bronze":
                mat.AlbedoColor = new Color(0.20f, 0.16f, 0.13f, 1f);
                mat.Roughness = 0.44f;
                mat.Metallic = 0.54f;
                break;
            case "shelter_cream":
                mat.AlbedoColor = new Color(0.75f, 0.71f, 0.58f, 1f);
                mat.Roughness = 0.70f;
                break;
            case "shelter_roof_sand":
                mat.AlbedoColor = new Color(0.66f, 0.57f, 0.42f, 1f);
                mat.Roughness = 0.66f;
                break;
        }
        return mat;
    }

    private static float LinearToSrgb(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    private static BufferViewInfo[] ParseBufferViews(JsonElement root)
    {
        if (!root.TryGetProperty("bufferViews", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<BufferViewInfo>();
        var res = new BufferViewInfo[arr.GetArrayLength()];
        int i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            res[i++] = new BufferViewInfo(
                el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0,
                el.TryGetProperty("byteLength", out var l) ? l.GetInt32() : 0,
                el.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0);
        }
        return res;
    }

    private static AccessorInfo[] ParseAccessors(JsonElement root)
    {
        if (!root.TryGetProperty("accessors", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<AccessorInfo>();
        var res = new AccessorInfo[arr.GetArrayLength()];
        int i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            res[i++] = new AccessorInfo(
                el.TryGetProperty("bufferView", out var bv) ? bv.GetInt32() : -1,
                el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0,
                el.GetProperty("componentType").GetInt32(),
                el.GetProperty("count").GetInt32(),
                el.GetProperty("type").GetString() ?? string.Empty);
        }
        return res;
    }

    private static PrimDef[][] ParseMeshes(JsonElement root)
    {
        if (!root.TryGetProperty("meshes", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<PrimDef[]>();
        var res = new PrimDef[arr.GetArrayLength()][];
        int i = 0;
        foreach (var mel in arr.EnumerateArray())
        {
            if (!mel.TryGetProperty("primitives", out var parr) || parr.ValueKind != JsonValueKind.Array)
            {
                res[i++] = Array.Empty<PrimDef>();
                continue;
            }
            var prims = new List<PrimDef>(parr.GetArrayLength());
            foreach (var pel in parr.EnumerateArray())
            {
                int mode = pel.TryGetProperty("mode", out var mp) ? mp.GetInt32() : ModeTriangles;
                if (mode != ModeTriangles || !pel.TryGetProperty("attributes", out var attrs)) continue;
                int pos = attrs.TryGetProperty("POSITION", out var p) ? p.GetInt32() : -1;
                if (pos < 0) continue;
                int nrm = attrs.TryGetProperty("NORMAL", out var n) ? n.GetInt32() : -1;
                int uv = attrs.TryGetProperty("TEXCOORD_0", out var t) ? t.GetInt32() : -1;
                int idx = pel.TryGetProperty("indices", out var ix) ? ix.GetInt32() : -1;
                int mat = pel.TryGetProperty("material", out var mt) ? mt.GetInt32() : -1;
                prims.Add(new PrimDef(pos, nrm, uv, idx, mat, mode));
            }
            res[i++] = prims.ToArray();
        }
        return res;
    }

    private static NodeDef[] ParseNodes(JsonElement root)
    {
        if (!root.TryGetProperty("nodes", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<NodeDef>();
        var res = new NodeDef[arr.GetArrayLength()];
        Span<float> m = stackalloc float[16];
        int i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int mesh = el.TryGetProperty("mesh", out var mp) ? mp.GetInt32() : -1;
            int[] kids = Array.Empty<int>();
            if (el.TryGetProperty("children", out var cp) && cp.ValueKind == JsonValueKind.Array)
            {
                kids = new int[cp.GetArrayLength()];
                int k = 0;
                foreach (var c in cp.EnumerateArray()) kids[k++] = c.GetInt32();
            }
            Matrix4x4 xf = Matrix4x4.Identity;
            if (el.TryGetProperty("matrix", out var matEl) && matEl.ValueKind == JsonValueKind.Array && matEl.GetArrayLength() == 16)
            {
                for (int j = 0; j < 16; j++) m[j] = matEl[j].GetSingle();
                xf = new Matrix4x4(
                    m[0], m[1], m[2], m[3],
                    m[4], m[5], m[6], m[7],
                    m[8], m[9], m[10], m[11],
                    m[12], m[13], m[14], m[15]);
            }
            else
            {
                var tr = System.Numerics.Vector3.Zero;
                var rt = System.Numerics.Quaternion.Identity;
                var sc = System.Numerics.Vector3.One;
                if (el.TryGetProperty("translation", out var tp) && tp.GetArrayLength() == 3)
                    tr = new(tp[0].GetSingle(), tp[1].GetSingle(), tp[2].GetSingle());
                if (el.TryGetProperty("rotation", out var rp) && rp.GetArrayLength() == 4)
                    rt = new(rp[0].GetSingle(), rp[1].GetSingle(), rp[2].GetSingle(), rp[3].GetSingle());
                if (el.TryGetProperty("scale", out var sp) && sp.GetArrayLength() == 3)
                    sc = new(sp[0].GetSingle(), sp[1].GetSingle(), sp[2].GetSingle());
                xf = Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(rt) * Matrix4x4.CreateTranslation(tr);
            }
            res[i++] = new NodeDef(mesh, kids, xf);
        }
        return res;
    }

    private static int[] ParseRootNodes(JsonElement root, int nodeCount)
    {
        if (root.TryGetProperty("scenes", out var scenes) && scenes.ValueKind == JsonValueKind.Array && scenes.GetArrayLength() > 0)
        {
            int si = root.TryGetProperty("scene", out var sp) ? sp.GetInt32() : 0;
            var sc = scenes[Math.Clamp(si, 0, scenes.GetArrayLength() - 1)];
            if (sc.TryGetProperty("nodes", out var ns) && ns.ValueKind == JsonValueKind.Array)
            {
                var res = new int[ns.GetArrayLength()];
                int k = 0;
                foreach (var n in ns.EnumerateArray()) res[k++] = n.GetInt32();
                return res;
            }
        }
        var all = new int[nodeCount];
        for (int i = 0; i < nodeCount; i++) all[i] = i;
        return all;
    }

    private static void WalkNode(
        int nodeIdx,
        NodeDef[] nodes,
        PrimDef[][] meshes,
        string[] matNames,
        AccessorInfo[] accs,
        BufferViewInfo[] bvs,
        ReadOnlySpan<byte> bin,
        Matrix4x4 parentWorld,
        HashSet<int> visited,
        Dictionary<string, SurfaceAccum> accumByMat)
    {
        if ((uint)nodeIdx >= (uint)nodes.Length || !visited.Add(nodeIdx)) return;
        var nd = nodes[nodeIdx];
        var world = nd.LocalXform * parentWorld;
        bool isIdentity = world.IsIdentity;

        if ((uint)nd.MeshIdx < (uint)meshes.Length)
        {
            var prims = meshes[nd.MeshIdx];
            for (int p = 0; p < prims.Length; p++)
            {
                var pr = prims[p];
                string matName = (uint)pr.MatIdx < (uint)matNames.Length ? matNames[pr.MatIdx] : "default";
                if (!accumByMat.TryGetValue(matName, out var sa))
                {
                    sa = new SurfaceAccum();
                    accumByMat[matName] = sa;
                }

                if ((uint)pr.Pos >= (uint)accs.Length) continue;
                var posAcc = accs[pr.Pos];
                if (posAcc.BufferView < 0 || posAcc.Count <= 0) continue;
                int vBase = sa.Pos.Count;
                ReadVec3(bin, bvs, posAcc, out var positions);
                System.Numerics.Vector3[]? normals = (uint)pr.Norm < (uint)accs.Length ? ReadVec3Array(bin, bvs, accs[pr.Norm]) : null;
                System.Numerics.Vector2[]? uvs = (uint)pr.Uv < (uint)accs.Length ? ReadVec2Array(bin, bvs, accs[pr.Uv]) : null;

                Matrix4x4 nMat = Matrix4x4.Identity;
                if (!isIdentity && Matrix4x4.Invert(world, out var inv)) nMat = Matrix4x4.Transpose(inv);

                for (int v = 0; v < positions.Length; v++)
                {
                    var wp = isIdentity ? positions[v] : System.Numerics.Vector3.Transform(positions[v], world);
                    System.Numerics.Vector3 wn;
                    if (normals is not null && v < normals.Length)
                    {
                        var tn = isIdentity ? normals[v] : System.Numerics.Vector3.TransformNormal(normals[v], nMat);
                        wn = tn.LengthSquared() > 1e-8f
                            ? System.Numerics.Vector3.Normalize(tn)
                            : System.Numerics.Vector3.UnitY;
                    }
                    else
                    {
                        wn = System.Numerics.Vector3.UnitY;
                    }
                    var wt = uvs is not null && v < uvs.Length ? uvs[v] : System.Numerics.Vector2.Zero;
                    sa.Pos.Add(new Godot.Vector3(wp.X, wp.Y, wp.Z));
                    sa.Norm.Add(new Godot.Vector3(wn.X, wn.Y, wn.Z));
                    sa.Uv.Add(new Godot.Vector2(wt.X, wt.Y));
                }

                // Flip glTF CCW winding -> Godot CW cull_back winding.
                if ((uint)pr.Idx < (uint)accs.Length)
                {
                    int[] idxs = ReadIndexArray(bin, bvs, accs[pr.Idx]);
                    for (int k = 0; k + 2 < idxs.Length; k += 3)
                    {
                        int i0 = idxs[k], i1 = idxs[k + 1], i2 = idxs[k + 2];
                        if ((uint)i0 >= (uint)positions.Length ||
                            (uint)i1 >= (uint)positions.Length ||
                            (uint)i2 >= (uint)positions.Length)
                        {
                            throw new InvalidDataException($"GLB triangle index out of bounds ({i0}, {i1}, {i2} >= {positions.Length}).");
                        }
                        sa.Idx.Add(vBase + i0);
                        sa.Idx.Add(vBase + i2);
                        sa.Idx.Add(vBase + i1);
                    }
                }
                else
                {
                    for (int k = 0; k + 2 < positions.Length; k += 3)
                    {
                        sa.Idx.Add(vBase + k);
                        sa.Idx.Add(vBase + k + 2);
                        sa.Idx.Add(vBase + k + 1);
                    }
                }
            }
        }

        for (int c = 0; c < nd.Children.Length; c++)
        {
            WalkNode(nd.Children[c], nodes, meshes, matNames, accs, bvs, bin, world, visited, accumByMat);
        }
        visited.Remove(nodeIdx);
    }

    private static void ValidateAccessorRange(
        int binLen,
        BufferViewInfo[] bvs,
        AccessorInfo acc,
        int elemSize,
        out int stride,
        out int off)
    {
        if ((uint)acc.BufferView >= (uint)bvs.Length)
        {
            throw new InvalidDataException($"GLB accessor bufferView {acc.BufferView} out of range ({bvs.Length}).");
        }
        if (acc.Count < 0 || acc.ByteOffset < 0)
        {
            throw new InvalidDataException($"GLB accessor has negative count ({acc.Count}) or byteOffset ({acc.ByteOffset}).");
        }
        var bv = bvs[acc.BufferView];
        if (bv.ByteOffset < 0 || bv.ByteStride < 0)
        {
            throw new InvalidDataException($"GLB bufferView has negative byteOffset ({bv.ByteOffset}) or byteStride ({bv.ByteStride}).");
        }
        stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
        if (stride < elemSize)
        {
            throw new InvalidDataException($"GLB bufferView byteStride {stride} smaller than element size {elemSize}.");
        }
        long startL = (long)bv.ByteOffset + acc.ByteOffset;
        if (startL < 0 || startL > binLen)
        {
            throw new InvalidDataException($"GLB accessor start offset {startL} out of range ({binLen}).");
        }
        if (acc.Count > 0)
        {
            long endL = startL + (long)(acc.Count - 1) * stride + elemSize;
            if (endL > binLen)
            {
                throw new InvalidDataException($"GLB accessor end offset {endL} exceeds BIN chunk length {binLen}.");
            }
        }
        off = (int)startL;
    }

    private static void ReadVec3(ReadOnlySpan<byte> bin, BufferViewInfo[] bvs, AccessorInfo acc, out System.Numerics.Vector3[] dst)
        => dst = ReadVec3Array(bin, bvs, acc);

    private static System.Numerics.Vector3[] ReadVec3Array(ReadOnlySpan<byte> bin, BufferViewInfo[] bvs, AccessorInfo acc)
    {
        ValidateAccessorRange(bin.Length, bvs, acc, 12, out int stride, out int off);
        var res = new System.Numerics.Vector3[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int p = off + i * stride;
            res[i] = new System.Numerics.Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(p, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(p + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(p + 8, 4)));
        }
        return res;
    }

    private static System.Numerics.Vector2[] ReadVec2Array(ReadOnlySpan<byte> bin, BufferViewInfo[] bvs, AccessorInfo acc)
    {
        ValidateAccessorRange(bin.Length, bvs, acc, 8, out int stride, out int off);
        var res = new System.Numerics.Vector2[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int p = off + i * stride;
            res[i] = new System.Numerics.Vector2(
                BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(p, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(p + 4, 4)));
        }
        return res;
    }

    private static int[] ReadIndexArray(ReadOnlySpan<byte> bin, BufferViewInfo[] bvs, AccessorInfo acc)
    {
        int elemSize = acc.ComponentType switch
        {
            ComponentUnsignedShort => 2,
            ComponentUnsignedInt => 4,
            ComponentUnsignedByte => 1,
            _ => throw new InvalidDataException($"Unsupported GLB index componentType {acc.ComponentType}.")
        };
        ValidateAccessorRange(bin.Length, bvs, acc, elemSize, out int stride, out int off);
        var res = new int[acc.Count];
        if (elemSize == 2)
        {
            for (int i = 0; i < acc.Count; i++)
                res[i] = BinaryPrimitives.ReadUInt16LittleEndian(bin.Slice(off + i * stride, 2));
        }
        else if (elemSize == 4)
        {
            for (int i = 0; i < acc.Count; i++)
                res[i] = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bin.Slice(off + i * stride, 4)));
        }
        else
        {
            for (int i = 0; i < acc.Count; i++)
                res[i] = bin[off + i * stride];
        }
        return res;
    }
}
