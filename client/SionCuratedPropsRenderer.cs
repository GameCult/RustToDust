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
/// Sion street furniture, district prop packs (<c>props/*/placements.json</c>), and hero
/// landmarks (<c>landmarks/*/placements.json</c>). Supports both semantic PBR packs and
/// embedded glTF 2.0 PBR textures, with <c>streets_sion.rstr</c> deck, terrain, and absolute grounding.
/// </summary>
public sealed partial class SionCuratedPropsRenderer : Node3D
{
    public const float SmallFurnitureMaxDistM = 260f;
    public const float LandmarkMaxDistM = 2600f;

    public static HashSet<int> DiscoverReplacedLandmarkBids(string kitsDir) =>
        SionKitCatalog.DiscoverReplacedLandmarkBids(kitsDir);

    private const float RebuildMoveThresholdSq = 8.0f * 8.0f;
    private const float RebuildTurnCosThreshold = 0.866f;
    private const float FrustumCullMinDistSq = 48.0f * 48.0f;
    private const float FrustumRearConeCosSq = 0.35f * 0.35f;
    private static readonly Transform3D ZeroTransform = new(
        new Basis(Godot.Vector3.Zero, Godot.Vector3.Zero, Godot.Vector3.Zero),
        new Godot.Vector3(0f, -10000f, 0f));

    private const uint GlbMagic = 0x46546C67u;
    private const uint GlbVersion2 = 2u;
    private const uint ChunkTypeJson = 0x4E4F534Au;
    private const uint ChunkTypeBin = 0x004E4942u;
    private const int ComponentUnsignedByte = 5121;
    private const int ComponentUnsignedShort = 5123;
    private const int ComponentUnsignedInt = 5125;
    private const int ComponentFloat = 5126;
    private const int ModeTriangles = 4;

    private sealed class PrecomputedInstance
    {
        public ushort PropId;
        public Godot.Vector3 Position;
        public Transform3D WorldXform;
        public float CullDistSq;
        public int VisibleSlot = -1;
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
    private readonly Dictionary<string, Mesh[]> _componentMeshCache = new(StringComparer.Ordinal);
    private readonly List<Texture2D> _ownedTextures = new(48);
    private PropPbrPack? _pbrPack;
    private readonly List<AssetBatch> _batches = new(32);
    private readonly Dictionary<string, AssetBatch> _batchByKey = new(StringComparer.Ordinal);
    private SionCuratedPropCatalog? _boundCatalog;
    private (int BatchIdx, int ItemIdx)[] _slotByPropId = Array.Empty<(int, int)>();
    private byte[] _propStates = Array.Empty<byte>();
    private SionCuratedPropDestructionState? _syncedState;
    private int _syncedRenderVersion = -1;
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
    public int DestroyedPropCount { get; private set; }
    public int RebuildBatchesCount { get; private set; }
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

    public void Sync(SionMapData sionMap, Godot.Vector3 camPos, SionCuratedPropDestructionState? destruction = null)
    {
        if (sionMap.Ground.PopulatedTileCount == 0 && sionMap.Streets.PopulatedTileCount == 0)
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

        if (destruction is not null)
        {
            if (!ReferenceEquals(_syncedState, destruction) || _syncedRenderVersion != destruction.RenderVersion)
            {
                SyncAllStates(destruction);
            }
        }
        else if (_syncedState is not null || _syncedRenderVersion != -1)
        {
            RepairAll();
            _syncedState = null;
            _syncedRenderVersion = -1;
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
                b.MultiMesh.InstanceCount = 0;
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

        foreach (var kv in _componentMeshCache)
        {
            if (kv.Value is null) continue;
            for (int i = 0; i < kv.Value.Length; i++)
            {
                if (kv.Value[i] is { } pm && IsInstanceValid(pm))
                {
                    pm.Dispose();
                }
            }
        }
        _componentMeshCache.Clear();

        foreach (var kv in _materialCache)
        {
            if (kv.Value is not null && IsInstanceValid(kv.Value))
            {
                kv.Value.Dispose();
            }
        }
        _materialCache.Clear();

        for (int i = 0; i < _ownedTextures.Count; i++)
        {
            var tex = _ownedTextures[i];
            if (tex is not null && IsInstanceValid(tex))
            {
                tex.Dispose();
            }
        }
        _ownedTextures.Clear();
        _pbrPack = null;

        _boundCatalog = null;
        _slotByPropId = Array.Empty<(int, int)>();
        _propStates = Array.Empty<byte>();
        _syncedState = null;
        _syncedRenderVersion = -1;
        TotalPropCount = 0;
        VisiblePropCount = 0;
        DestroyedPropCount = 0;
        RebuildBatchesCount = 0;
        _boundDir = null;
        _manifestLoaded = false;
        _loadAttempted = false;
        Invalidate();
    }

    public static bool IsTopplablePoleAsset(string? asset)
    {
        if (string.IsNullOrWhiteSpace(asset))
        {
            return false;
        }
        return asset.Contains("streetlamp", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("promenade_lamp", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("pedestal_lamp", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("prismatic_lamp", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("lantern_post", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("wrought_iron_lantern", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("traffic_signal", StringComparison.OrdinalIgnoreCase) ||
               asset.Contains("flagpole", StringComparison.OrdinalIgnoreCase);
    }

    public bool TryGetToppleVisual(
        ushort propId,
        out ArrayMesh? mesh,
        out Transform3D worldXform,
        out float heightY,
        out float radiusXZ)
    {
        if (_boundCatalog is not null &&
            propId < _boundCatalog.Count &&
            propId < _slotByPropId.Length)
        {
            var placement = _boundCatalog.Props[propId];
            if (IsTopplablePoleAsset(placement.Asset))
            {
                var (bIdx, iIdx) = _slotByPropId[propId];
                if ((uint)bIdx < (uint)_batches.Count && (uint)iIdx < (uint)_batches[bIdx].Items.Count)
                {
                    var batch = _batches[bIdx];
                    if (batch.MultiMesh?.Mesh is ArrayMesh am)
                    {
                        mesh = am;
                        worldXform = batch.Items[iIdx].WorldXform;
                        heightY = placement.HeightY;
                        radiusXZ = placement.BoundingRadiusXZ;
                        return true;
                    }
                }
            }
        }
        mesh = null;
        worldXform = Transform3D.Identity;
        heightY = 0f;
        radiusXZ = 0f;
        return false;
    }

    public bool TryGetPropMeta(ushort propId, out SionCuratedPropPlacement placement, out Godot.Vector3 worldPos)
    {
        if (_boundCatalog is not null && propId < _boundCatalog.Count)
        {
            placement = _boundCatalog.Props[propId];
            if (propId < _slotByPropId.Length)
            {
                var (bIdx, iIdx) = _slotByPropId[propId];
                if ((uint)bIdx < (uint)_batches.Count && (uint)iIdx < (uint)_batches[bIdx].Items.Count)
                {
                    worldPos = _batches[bIdx].Items[iIdx].Position;
                    return true;
                }
            }
            worldPos = new Godot.Vector3(placement.X, placement.GroundY, placement.Z);
            return true;
        }
        placement = default;
        worldPos = default;
        return false;
    }

    /// <summary>
    /// Extracts up to 4 cached sub-surface <see cref="ArrayMesh"/> parts for a curated prop
    /// (sliced once per unique <c>AssetKey</c> so repeat smashes cost 0 ms).
    /// </summary>
    public bool TryExtractPropComponentMeshes(ushort propId, out Mesh[] parts, out Transform3D baseTransform)
    {
        if (_boundCatalog is not null &&
            propId < _boundCatalog.Count &&
            propId < _slotByPropId.Length)
        {
            var (bIdx, iIdx) = _slotByPropId[propId];
            if ((uint)bIdx < (uint)_batches.Count && (uint)iIdx < (uint)_batches[bIdx].Items.Count)
            {
                var batch = _batches[bIdx];
                baseTransform = batch.Items[iIdx].WorldXform;
                if (_componentMeshCache.TryGetValue(batch.AssetKey, out var cached))
                {
                    parts = cached;
                    return parts.Length > 0;
                }

                if (batch.MultiMesh?.Mesh is ArrayMesh srcMesh && srcMesh.GetSurfaceCount() > 0)
                {
                    parts = ExtractAndCacheComponentMeshes(batch.AssetKey, srcMesh);
                    return parts.Length > 0;
                }
            }
        }

        parts = Array.Empty<Mesh>();
        baseTransform = Transform3D.Identity;
        return false;
    }

    private Mesh[] ExtractAndCacheComponentMeshes(string assetKey, ArrayMesh srcMesh)
    {
        const int MaxParts = 4;
        int surfCount = srcMesh.GetSurfaceCount();
        var extracted = new List<Mesh>(MaxParts);

        if (surfCount >= 2)
        {
            // Order surfaces by triangle/vertex count descending so major structural parts
            // (body, wheels, canopy, windshield) win over tiny trim surfaces when > 4 exist.
            var surfaceOrder = new (int SurfIdx, int VertCount)[surfCount];
            for (int s = 0; s < surfCount; s++)
            {
                int vc = srcMesh.SurfaceGetArrayLen(s);
                surfaceOrder[s] = (s, vc);
            }
            if (surfCount > MaxParts)
            {
                Array.Sort(surfaceOrder, static (a, b) => b.VertCount.CompareTo(a.VertCount));
            }

            int take = Math.Min(MaxParts, surfCount);
            for (int i = 0; i < take; i++)
            {
                int s = surfaceOrder[i].SurfIdx;
                var arrays = srcMesh.SurfaceGetArrays(s);
                if (arrays is null || arrays.Count <= (int)Mesh.ArrayType.Vertex)
                {
                    continue;
                }
                var verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                if (verts is null || verts.Length < 3)
                {
                    continue;
                }

                var part = new ArrayMesh();
                part.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
                if (srcMesh.SurfaceGetMaterial(s) is { } mat)
                {
                    part.SurfaceSetMaterial(0, mat);
                }
                extracted.Add(part);
            }
        }
        else
        {
            // Single-surface prop: slice triangles into 2-3 spatial chunks along its longest axis.
            SliceSingleSurfaceIntoParts(srcMesh, maxSlices: 3, extracted);
        }

        Mesh[] result = extracted.ToArray();
        _componentMeshCache[assetKey] = result;
        return result;
    }

    private static void SliceSingleSurfaceIntoParts(ArrayMesh srcMesh, int maxSlices, List<Mesh> dest)
    {
        var arrays = srcMesh.SurfaceGetArrays(0);
        if (arrays is null || arrays.Count <= (int)Mesh.ArrayType.Vertex)
        {
            return;
        }
        var verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        if (verts is null || verts.Length < 3)
        {
            return;
        }
        var norms = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
        var uvs = arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array();
        var indices = arrays[(int)Mesh.ArrayType.Index].AsInt32Array();
        bool hasNorms = norms is not null && norms.Length == verts.Length;
        bool hasUvs = uvs is not null && uvs.Length == verts.Length;
        int triCount = (indices is not null && indices.Length >= 3) ? indices.Length / 3 : verts.Length / 3;
        if (triCount < 6)
        {
            var whole = new ArrayMesh();
            whole.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            if (srcMesh.SurfaceGetMaterial(0) is { } matWhole)
            {
                whole.SurfaceSetMaterial(0, matWhole);
            }
            dest.Add(whole);
            return;
        }

        Aabb aabb = srcMesh.GetAabb();
        int axis = 0;
        if (aabb.Size.Y > aabb.Size.X && aabb.Size.Y >= aabb.Size.Z) axis = 1;
        else if (aabb.Size.Z > aabb.Size.X && aabb.Size.Z >= aabb.Size.Y) axis = 2;

        float minA = axis == 0 ? aabb.Position.X : (axis == 1 ? aabb.Position.Y : aabb.Position.Z);
        float spanA = MathF.Max(1e-4f, axis == 0 ? aabb.Size.X : (axis == 1 ? aabb.Size.Y : aabb.Size.Z));
        Material? sharedMat = srcMesh.SurfaceGetMaterial(0);

        var posBuckets = new List<Godot.Vector3>[maxSlices];
        var normBuckets = new List<Godot.Vector3>[maxSlices];
        var uvBuckets = new List<Godot.Vector2>[maxSlices];
        var idxBuckets = new List<int>[maxSlices];
        var mapBuckets = new Dictionary<int, int>[maxSlices];
        for (int b = 0; b < maxSlices; b++)
        {
            posBuckets[b] = new List<Godot.Vector3>(verts.Length / maxSlices + 8);
            normBuckets[b] = new List<Godot.Vector3>(verts.Length / maxSlices + 8);
            uvBuckets[b] = new List<Godot.Vector2>(verts.Length / maxSlices + 8);
            idxBuckets[b] = new List<int>(triCount);
            mapBuckets[b] = new Dictionary<int, int>();
        }

        for (int t = 0; t < triCount; t++)
        {
            int i0 = indices is not null && indices.Length >= 3 ? indices[t * 3] : t * 3;
            int i1 = indices is not null && indices.Length >= 3 ? indices[t * 3 + 1] : t * 3 + 1;
            int i2 = indices is not null && indices.Length >= 3 ? indices[t * 3 + 2] : t * 3 + 2;
            if ((uint)i0 >= (uint)verts.Length || (uint)i1 >= (uint)verts.Length || (uint)i2 >= (uint)verts.Length)
            {
                continue;
            }
            Godot.Vector3 c = (verts[i0] + verts[i1] + verts[i2]) * (1f / 3f);
            float coord = axis == 0 ? c.X : (axis == 1 ? c.Y : c.Z);
            int slice = Math.Clamp((int)MathF.Floor(((coord - minA) / spanA) * maxSlices), 0, maxSlices - 1);

            for (int k = 0; k < 3; k++)
            {
                int srcIdx = k == 0 ? i0 : (k == 1 ? i1 : i2);
                if (!mapBuckets[slice].TryGetValue(srcIdx, out int dstIdx))
                {
                    dstIdx = posBuckets[slice].Count;
                    mapBuckets[slice][srcIdx] = dstIdx;
                    posBuckets[slice].Add(verts[srcIdx]);
                    normBuckets[slice].Add(hasNorms ? norms![srcIdx] : Godot.Vector3.Up);
                    uvBuckets[slice].Add(hasUvs ? uvs![srcIdx] : Godot.Vector2.Zero);
                }
                idxBuckets[slice].Add(dstIdx);
            }
        }

        for (int b = 0; b < maxSlices; b++)
        {
            if (idxBuckets[b].Count < 3)
            {
                continue;
            }
            var subArr = new Godot.Collections.Array();
            subArr.Resize((int)Mesh.ArrayType.Max);
            subArr[(int)Mesh.ArrayType.Vertex] = posBuckets[b].ToArray();
            subArr[(int)Mesh.ArrayType.Normal] = normBuckets[b].ToArray();
            subArr[(int)Mesh.ArrayType.TexUV] = uvBuckets[b].ToArray();
            subArr[(int)Mesh.ArrayType.Index] = idxBuckets[b].ToArray();

            var part = new ArrayMesh();
            part.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, subArr);
            if (sharedMat is not null)
            {
                part.SurfaceSetMaterial(0, sharedMat);
            }
            dest.Add(part);
        }
    }

    public void ApplyPropState(ushort propId, CuratedPropState state)
    {
        if (propId >= _propStates.Length)
        {
            return;
        }

        byte next = (byte)state;
        byte prev = _propStates[propId];
        if (prev == next)
        {
            return;
        }

        _propStates[propId] = next;
        if (next == (byte)CuratedPropState.Destroyed)
        {
            DestroyedPropCount++;
        }
        else if (DestroyedPropCount > 0)
        {
            DestroyedPropCount--;
        }

        var (batchIdx, itemIdx) = _slotByPropId[propId];
        if ((uint)batchIdx >= (uint)_batches.Count)
        {
            return;
        }
        var batch = _batches[batchIdx];
        if ((uint)itemIdx >= (uint)batch.Items.Count)
        {
            return;
        }

        var item = batch.Items[itemIdx];
        if (item.VisibleSlot >= 0)
        {
            batch.MultiMesh.SetInstanceTransform(
                item.VisibleSlot,
                state == CuratedPropState.Destroyed ? ZeroTransform : item.WorldXform);
        }
        else if (state == CuratedPropState.Intact)
        {
            // Repaired prop was previously skipped by RebuildBatches while Destroyed; re-slot on next Sync.
            Invalidate();
        }
    }

    public void SyncAllStates(SionCuratedPropDestructionState? state)
    {
        if (state is null)
        {
            _syncedState = null;
            _syncedRenderVersion = -1;
            return;
        }
        if (_propStates.Length == 0)
        {
            return;
        }

        int count = Math.Min(_propStates.Length, state.Catalog.Count);
        int destroyed = 0;
        bool needsVisibilityRefresh = false;

        for (int i = 0; i < count; i++)
        {
            ushort id = (ushort)i;
            CuratedPropState target = state.GetState(id);
            byte next = (byte)target;
            if (target == CuratedPropState.Destroyed)
            {
                destroyed++;
            }

            if (_propStates[i] == next)
            {
                continue;
            }

            _propStates[i] = next;
            var (batchIdx, itemIdx) = _slotByPropId[i];
            if ((uint)batchIdx < (uint)_batches.Count && (uint)itemIdx < (uint)_batches[batchIdx].Items.Count)
            {
                var batch = _batches[batchIdx];
                var item = batch.Items[itemIdx];
                if (item.VisibleSlot >= 0)
                {
                    batch.MultiMesh.SetInstanceTransform(
                        item.VisibleSlot,
                        target == CuratedPropState.Destroyed ? ZeroTransform : item.WorldXform);
                }
                else if (target == CuratedPropState.Intact)
                {
                    needsVisibilityRefresh = true;
                }
            }
        }

        DestroyedPropCount = destroyed;
        _syncedState = state;
        _syncedRenderVersion = state.RenderVersion;
        if (needsVisibilityRefresh)
        {
            Invalidate();
        }
    }

    public void RepairAll()
    {
        if (_propStates.Length == 0)
        {
            return;
        }

        bool needsVisibilityRefresh = false;
        for (int i = 0; i < _propStates.Length; i++)
        {
            if (_propStates[i] == (byte)CuratedPropState.Intact)
            {
                continue;
            }

            _propStates[i] = (byte)CuratedPropState.Intact;
            var (batchIdx, itemIdx) = _slotByPropId[i];
            if ((uint)batchIdx < (uint)_batches.Count && (uint)itemIdx < (uint)_batches[batchIdx].Items.Count)
            {
                var batch = _batches[batchIdx];
                var item = batch.Items[itemIdx];
                if (item.VisibleSlot >= 0)
                {
                    batch.MultiMesh.SetInstanceTransform(item.VisibleSlot, item.WorldXform);
                }
                else
                {
                    needsVisibilityRefresh = true;
                }
            }
        }

        DestroyedPropCount = 0;
        if (needsVisibilityRefresh)
        {
            Invalidate();
        }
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
            ClientAssets.EnsureAssetsRootRegistered();
            kitsDir = SionKitLibrary.LocateKitsDirectory();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"SionCuratedPropsRenderer: kits/sion directory unavailable ({ex.Message}).");
            return;
        }

        SionCuratedPropCatalog catalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap, kitsDir);
        if (catalog.Count == 0)
        {
            GD.PushWarning($"SionCuratedPropsRenderer: no curated prop placements loaded under '{kitsDir}'.");
            return;
        }

        _boundCatalog = catalog;
        _slotByPropId = new (int, int)[catalog.Count];
        Array.Fill(_slotByPropId, (-1, -1));
        _propStates = new byte[catalog.Count];
        _syncedState = null;
        _syncedRenderVersion = -1;
        DestroyedPropCount = 0;

        _pbrPack ??= BuildPropPbrPack();

        // Group catalog entries by relative GLB path and load each unique GLB exactly once.
        var deckCache = new Dictionary<(int, int), UnpackedStreetTile?>();
        var batchIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        int placed = 0;
        ReadOnlySpan<SionCuratedPropPlacement> props = catalog.AsSpan();

        for (int i = 0; i < props.Length; i++)
        {
            ref readonly var p = ref props[i];
            string key = !string.IsNullOrWhiteSpace(p.GlbRelativePath)
                ? p.GlbRelativePath
                : $"{p.Kit}/{p.Asset}.glb";
            if (!_batchByKey.TryGetValue(key, out var batch))
            {
                string glbPath = Path.Combine(kitsDir, key.Replace('/', Path.DirectorySeparatorChar));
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
                    Name = $"Curated_{p.Asset}",
                    Multimesh = mm,
                    CastShadow = (_shadowsEnabled && p.Shadow)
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
                    WantsShadow = p.Shadow
                };
                batchIndexByKey[key] = _batches.Count;
                _batches.Add(batch);
                _batchByKey[key] = batch;
            }

            float groundY;
            Godot.Vector3 groundNormal;
            if ((p.IsLandmark || string.Equals(p.Grounding, "absolute", StringComparison.OrdinalIgnoreCase)) && p.RawY.HasValue)
            {
                groundY = p.RawY.Value;
                groundNormal = Godot.Vector3.Up;
            }
            else if (sionMap.Ground.PopulatedTileCount > 0)
            {
                if (string.Equals(p.Grounding, "terrain", StringComparison.OrdinalIgnoreCase))
                {
                    if (sionMap.Ground.TrySampleGroundHighest(p.X, p.Z, out float gy, out System.Numerics.Vector3 gn, minNormalY: 0.25f))
                    {
                        groundY = gy;
                        groundNormal = new Godot.Vector3(gn.X, gn.Y, gn.Z);
                    }
                    else
                    {
                        groundY = p.RawY ?? sionMap.SampleBaseDemBilinear(p.X, p.Z);
                        groundNormal = Godot.Vector3.Up;
                    }
                }
                else
                {
                    bool found = sionMap.Ground.TrySampleGroundHighest(p.X, p.Z, out float gy, out System.Numerics.Vector3 gn, minNormalY: 0.45f);
                    if (!found)
                    {
                        float fx = p.SinYaw;
                        float fz = p.CosYaw;
                        for (int step = 1; step <= 2 && !found; step++)
                        {
                            float dist = step * 0.6f;
                            found = sionMap.Ground.TrySampleGroundHighest(
                                p.X + fx * dist,
                                p.Z + fz * dist,
                                out gy,
                                out gn,
                                minNormalY: 0.45f);
                        }
                    }
                    if (!found)
                    {
                        found = sionMap.Ground.TrySampleGroundHighest(p.X, p.Z, out gy, out gn, minNormalY: 0.25f);
                    }
                    if (found)
                    {
                        groundY = gy;
                        groundNormal = new Godot.Vector3(gn.X, gn.Y, gn.Z);
                    }
                    else
                    {
                        groundY = p.RawY ?? sionMap.SampleBaseDemBilinear(p.X, p.Z);
                        groundNormal = Godot.Vector3.Up;
                    }
                }
            }
            else if (string.Equals(p.Grounding, "terrain", StringComparison.OrdinalIgnoreCase))
            {
                groundY = sionMap.SampleBaseDemBilinear(p.X, p.Z);
                groundNormal = Godot.Vector3.Up;
            }
            else if (!TrySampleDeckExact(sionMap.Streets, deckCache, p.X, p.Z, out groundY, out groundNormal))
            {
                // Wall-mounted props sit ~3cm outside a facade edge where RSTR may stop slightly short:
                // probe outward along the prop's facing normal before falling back.
                float fx = p.SinYaw;
                float fz = p.CosYaw;
                bool found = false;
                for (int step = 1; step <= 2 && !found; step++)
                {
                    float dist = step * 0.6f;
                    found = TrySampleDeckExact(sionMap.Streets, deckCache, p.X + fx * dist, p.Z + fz * dist, out groundY, out groundNormal);
                }
                if (!found)
                {
                    float fallback = sionMap.Streets.SampleStreetMaxY(p.X, p.Z);
                    if (float.IsFinite(fallback))
                    {
                        groundY = fallback;
                        groundNormal = Godot.Vector3.Up;
                    }
                    else
                    {
                        groundY = sionMap.SampleBaseDemBilinear(p.X, p.Z);
                        groundNormal = Godot.Vector3.Up;
                    }
                }
            }

            Basis basis;
            if (p.AlignToSlope && groundNormal.Y > 0.5f)
            {
                Godot.Vector3 up = groundNormal.Normalized();
                Godot.Vector3 fwd = new(p.SinYaw, 0f, p.CosYaw);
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
                basis = new Basis(Godot.Vector3.Up, p.YawRad);
            }

            float sc = p.Scale > 0.01f ? p.Scale : 1f;
            basis *= Basis.FromScale(new Godot.Vector3(sc, sc, sc));

            var pos = new Godot.Vector3(p.X, groundY + p.YOffset, p.Z);
            float cullDist = p.CullDistM > 1f ? p.CullDistM : (p.IsLandmark ? LandmarkMaxDistM : SmallFurnitureMaxDistM);
            if (p.IsLandmark)
            {
                cullDist = MathF.Max(cullDist, LandmarkMaxDistM);
            }
            int batchIdx = batchIndexByKey[key];
            int itemIdx = batch.Items.Count;
            batch.Items.Add(new PrecomputedInstance
            {
                PropId = p.PropId,
                Position = pos,
                WorldXform = new Transform3D(basis, pos),
                CullDistSq = cullDist * cullDist,
                VisibleSlot = -1
            });
            _slotByPropId[p.PropId] = (batchIdx, itemIdx);
            placed++;
        }

        _boundDir = sionMap.DirectoryPath;
        TotalPropCount = placed;
        _manifestLoaded = placed > 0;
        LoadTimeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        Invalidate();

        GD.Print($"SionCuratedPropsRenderer: placed {placed} curated props across {_batches.Count} MultiMesh batches in {LoadTimeMs:F1} ms.");
    }

    private void RebuildBatches(Godot.Vector3 camPos, Godot.Vector2? camFwdXz)
    {
        RebuildBatchesCount++;
        int totalVis = 0;
        for (int b = 0; b < _batches.Count; b++)
        {
            var batch = _batches[b];
            var items = batch.Items;
            var vis = batch.VisibleIndices;
            for (int k = 0; k < vis.Count; k++)
            {
                items[vis[k]].VisibleSlot = -1;
            }
            vis.Clear();

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (_propStates[item.PropId] == (byte)CuratedPropState.Destroyed)
                {
                    continue;
                }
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
                var item = items[vis[j]];
                item.VisibleSlot = j;
                batch.MultiMesh.SetInstanceTransform(j, item.WorldXform);
            }
            batch.Instance.Visible = true;
        }
        VisiblePropCount = totalVis;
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
        public List<Color>? Col;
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
        var matNames = ParseAndRegisterMaterials(glbPath, root, bvs, bin);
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
        var glbMin = new Godot.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var glbMax = new Godot.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        foreach (var kv in accumByMat)
        {
            var sa = kv.Value;
            if (sa.Pos.Count == 0 || sa.Idx.Count < 3) continue;
            for (int i = 0; i < sa.Pos.Count; i++)
            {
                var p = sa.Pos[i];
                if (p.X < glbMin.X) glbMin.X = p.X;
                if (p.Y < glbMin.Y) glbMin.Y = p.Y;
                if (p.Z < glbMin.Z) glbMin.Z = p.Z;
                if (p.X > glbMax.X) glbMax.X = p.X;
                if (p.Y > glbMax.Y) glbMax.Y = p.Y;
                if (p.Z > glbMax.Z) glbMax.Z = p.Z;
            }
            _materialCache.TryGetValue(kv.Key, out var mat);
            if (TryReplacePampasGrassSurface(glbPath, kv.Key, sa, mat, out var pampasMat))
            {
                mat = pampasMat;
            }
            else if (TryReplaceLollipopCanopySurface(glbPath, kv.Key, sa, mat, out var canopyMat))
            {
                mat = canopyMat;
            }
            else if (TryEnhanceWetStoneAoOrWaterArcSurface(glbPath, kv.Key, sa, mat, out var waterAoMat))
            {
                mat = waterAoMat;
            }
            else if (TryToneDownPlanterStoneSurface(glbPath, kv.Key, sa, mat, out var stoneMat))
            {
                mat = stoneMat;
            }
            arr[(int)Mesh.ArrayType.Vertex] = sa.Pos.ToArray();
            arr[(int)Mesh.ArrayType.Normal] = sa.Norm.ToArray();
            arr[(int)Mesh.ArrayType.TexUV] = sa.Uv.ToArray();
            arr[(int)Mesh.ArrayType.Index] = sa.Idx.ToArray();
            arr[(int)Mesh.ArrayType.Color] = (sa.Col is { Count: > 0 } && sa.Col.Count == sa.Pos.Count)
                ? Variant.From(sa.Col.ToArray())
                : new Variant();
            arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            if (mat is not null)
            {
                arrayMesh.SurfaceSetMaterial(surfIdx, mat);
            }
            surfIdx++;
        }
        arr[(int)Mesh.ArrayType.Color] = new Variant();
        if (surfIdx > 0 && TryAppendBoulevardLeafLitterSurface(glbPath, glbMin, glbMax, arrayMesh, arr, surfIdx))
        {
            surfIdx++;
        }
        if (surfIdx > 0 && TryAppendPropGroundContactAoSurface(glbPath, glbMin, glbMax, arrayMesh, arr, surfIdx))
        {
            surfIdx++;
        }
        return surfIdx > 0 ? arrayMesh : null;
    }

    /// <summary>
    /// Replaces spiky solid horn/cone pampas grass and ornamental grass geometry (notably
    /// <c>france_roundabout_island.glb</c> and boulevard planter beds) with lush, feathery,
    /// arching golden-silvery Valais pampas mounds (<c>Cortaderia selloana</c> / <c>Miscanthus</c>)
    /// using alpha-scissored curved plume cards anchored strictly inside the authored bed footprint.
    /// </summary>
    private bool TryReplacePampasGrassSurface(
        string glbPath,
        string matKey,
        SurfaceAccum sa,
        StandardMaterial3D? srcMat,
        out StandardMaterial3D? outMat)
    {
        outMat = srcMat;
        var pack = _pbrPack;
        if (pack is null || sa.Pos.Count == 0) return false;

        string matName = srcMat?.ResourceName is { Length: > 0 } rn ? rn : matKey;
        bool isPampasPlumeLight = matName.Contains("pampas_plume_light", StringComparison.OrdinalIgnoreCase);
        bool isPampasPlume = !isPampasPlumeLight && matName.Contains("pampas_plume", StringComparison.OrdinalIgnoreCase);
        bool isPampasBlade = matName.Contains("pampas_blade", StringComparison.OrdinalIgnoreCase);
        bool isOrnamentalGrass = matName.Contains("ornamental_grass", StringComparison.OrdinalIgnoreCase);
        if (!isPampasPlumeLight && !isPampasPlume && !isPampasBlade && !isOrnamentalGrass)
        {
            return false;
        }

        // Compute original AABB and extract low-elevation base anchors so replacement plumes
        // stay strictly inside the authored soil bed (clear of adjacent wireframe cone / curbs).
        var minP = sa.Pos[0];
        var maxP = sa.Pos[0];
        for (int i = 1; i < sa.Pos.Count; i++)
        {
            var p = sa.Pos[i];
            if (p.X < minP.X) minP.X = p.X;
            if (p.Y < minP.Y) minP.Y = p.Y;
            if (p.Z < minP.Z) minP.Z = p.Z;
            if (p.X > maxP.X) maxP.X = p.X;
            if (p.Y > maxP.Y) maxP.Y = p.Y;
            if (p.Z > maxP.Z) maxP.Z = p.Z;
        }
        var size = maxP - minP;
        float baseCutoffY = minP.Y + MathF.Min(0.44f, MathF.Max(0.18f, size.Y * 0.34f));

        var basePts = new List<Godot.Vector3>(256);
        float sumX = 0f, sumZ = 0f;
        int stride = Math.Max(1, sa.Pos.Count / 600);
        for (int i = 0; i < sa.Pos.Count; i += stride)
        {
            var p = sa.Pos[i];
            if (p.Y <= baseCutoffY)
            {
                basePts.Add(p);
                sumX += p.X;
                sumZ += p.Z;
            }
        }
        if (basePts.Count < 8)
        {
            for (int i = 0; i < sa.Pos.Count; i += Math.Max(1, sa.Pos.Count / 64))
            {
                var p = sa.Pos[i];
                basePts.Add(new Godot.Vector3(p.X, minP.Y, p.Z));
                sumX += p.X;
                sumZ += p.Z;
            }
        }
        float cx = sumX / basePts.Count;
        float cz = sumZ / basePts.Count;

        int seed = StringComparer.Ordinal.GetHashCode(glbPath) ^ (StringComparer.Ordinal.GetHashCode(matKey) * 397);

        sa.Pos.Clear();
        sa.Norm.Clear();
        sa.Uv.Clear();
        sa.Idx.Clear();

        int cardCount = isOrnamentalGrass ? 56 : (isPampasBlade ? 300 : 340);
        for (int i = 0; i < cardCount; i++)
        {
            float h1 = Hash2(i * 7 + 1, seed & 0xFFFF, 31);
            float h2 = Hash2(i * 13 + 3, (seed >> 8) & 0xFFFF, 67);
            float h3 = Hash2(i * 19 + 5, (seed >> 16) & 0xFFFF, 103);
            float h4 = Hash2(i * 29 + 11, seed & 0xFFFF, 149);

            int anchorIdx = (int)((i + h1 * 0.7f) * basePts.Count / cardCount) % basePts.Count;
            var anchor = basePts[anchorIdx];

            // Pull anchors slightly inward toward clump centroid so mounds form lush rounded
            // fountain domes over the soil bed instead of jutting over the curb like spiky antlers.
            float pull = isOrnamentalGrass ? 0.14f : (isPampasBlade ? 0.08f : 0.16f);
            float ax = anchor.X + (cx - anchor.X) * pull + (h2 - 0.5f) * 0.24f;
            float az = anchor.Z + (cz - anchor.Z) * pull + (h3 - 0.5f) * 0.24f;
            float ay = minP.Y - 0.03f + (isPampasPlume || isPampasPlumeLight ? h4 * 0.14f : 0f);
            var rootPos = new Godot.Vector3(ax, ay, az);

            // Radial outward direction from clump center for natural fountain-like arch
            var radDir = new Godot.Vector3(ax - cx, 0f, az - cz);
            float radLen = radDir.Length();
            if (radLen < 0.08f)
            {
                float rAng = h1 * MathF.Tau;
                radDir = new Godot.Vector3(MathF.Cos(rAng), 0f, MathF.Sin(rAng));
            }
            else
            {
                radDir /= radLen;
            }

            // Rounded hemispherical tussock dome envelope (taller feathery core, softly cascading outer skirt)
            float radNorm = Math.Clamp(radLen / MathF.Max(1.35f, MathF.Max(size.X, size.Z) * 0.50f), 0f, 1f);
            float domeProfile = MathF.Sqrt(MathF.Max(0.08f, 1.0f - radNorm * radNorm * 0.86f));
            float edgeFade = Math.Clamp(domeProfile, 0.34f, 1.0f);

            float cardH, cardW, archOut, droopTip;
            if (isOrnamentalGrass)
            {
                cardH = Math.Clamp(size.Y * (0.68f + 0.34f * h2) * edgeFade, 0.32f, 1.08f);
                cardW = cardH * (0.34f + 0.14f * h3);
                archOut = cardH * (0.36f + 0.20f * h4);
                droopTip = cardH * 0.24f;
            }
            else if (isPampasBlade)
            {
                // Dense fine arching basal foliage skirt cascading softly over the curb (no chunky plywood slabs)
                cardH = (0.66f + 0.46f * h2) * edgeFade;
                cardW = 0.30f + 0.16f * h3;
                archOut = 0.38f + 0.28f * h4;
                droopTip = 0.26f + 0.18f * h1;
            }
            else
            {
                // Slender feathery silvery-buff Valais pampas panicles rising into soft rounded fountain domes
                float baseH = isPampasPlumeLight ? (1.18f + 0.54f * h2) : (1.02f + 0.50f * h2);
                cardH = baseH * edgeFade;
                cardW = 0.32f + 0.18f * h3;
                archOut = (0.30f + 0.32f * h4) * (1.28f - 0.36f * edgeFade);
                droopTip = 0.24f + 0.22f * h1;
            }

            // Crossed azimuths (radial + tangential + oblique) so the feathery domes stay full from every camera angle
            float baseYaw = MathF.Atan2(radDir.Z, radDir.X);
            float cardYaw = baseYaw + ((i % 3) switch { 0 => 1.5707963f, 1 => 0.52f, _ => -0.54f }) + (h1 - 0.5f) * 0.78f;
            var right = new Godot.Vector3(MathF.Cos(cardYaw), 0f, MathF.Sin(cardYaw));
            var archDir = (radDir * 0.82f + new Godot.Vector3(-right.Z, 0f, right.X) * ((h2 - 0.5f) * 0.54f)).Normalized();

            // 3-segment curved fountain strip tapering to delicate feathery tips (zero flat-topped rectangular planks)
            float hw0 = cardW * 0.30f;
            float hw1 = cardW * 0.50f;
            float hw2 = cardW * 0.44f;
            float hw3 = cardW * 0.20f;

            var pMid1 = rootPos + new Godot.Vector3(0f, cardH * 0.44f, 0f) + archDir * (archOut * 0.22f);
            var pMid2 = rootPos + new Godot.Vector3(0f, cardH * 0.82f, 0f) + archDir * (archOut * 0.62f);
            var pTop  = rootPos + new Godot.Vector3(0f, cardH - droopTip, 0f) + archDir * archOut;

            // Dome-biased upward/outward normals so sunlight wraps softly across the feathery mounds
            var nBase = (radDir * 0.45f + Godot.Vector3.Up * 0.85f).Normalized();
            var nMid1 = (radDir * 0.50f + Godot.Vector3.Up * 0.82f).Normalized();
            var nMid2 = (radDir * 0.46f + Godot.Vector3.Up * 0.86f).Normalized();
            var nTop  = (radDir * 0.36f + Godot.Vector3.Up * 0.92f).Normalized();

            float u0 = (i & 2) == 0 ? 0f : 1f;
            float u1 = 1f - u0;
            float vTop  = isPampasBlade ? 0.32f : 0.0f;
            float vMid2 = Lerp(vTop, 1.0f, 0.33f);
            float vMid1 = Lerp(vTop, 1.0f, 0.67f);

            int vBase = sa.Pos.Count;
            sa.Pos.Add(rootPos - right * hw0);
            sa.Pos.Add(rootPos + right * hw0);
            sa.Pos.Add(pMid1 - right * hw1);
            sa.Pos.Add(pMid1 + right * hw1);
            sa.Pos.Add(pMid2 - right * hw2);
            sa.Pos.Add(pMid2 + right * hw2);
            sa.Pos.Add(pTop - right * hw3);
            sa.Pos.Add(pTop + right * hw3);

            sa.Norm.Add(nBase); sa.Norm.Add(nBase);
            sa.Norm.Add(nMid1); sa.Norm.Add(nMid1);
            sa.Norm.Add(nMid2); sa.Norm.Add(nMid2);
            sa.Norm.Add(nTop);  sa.Norm.Add(nTop);

            sa.Uv.Add(new Godot.Vector2(u0, 1.0f));
            sa.Uv.Add(new Godot.Vector2(u1, 1.0f));
            sa.Uv.Add(new Godot.Vector2(u0, vMid1));
            sa.Uv.Add(new Godot.Vector2(u1, vMid1));
            sa.Uv.Add(new Godot.Vector2(u0, vMid2));
            sa.Uv.Add(new Godot.Vector2(u1, vMid2));
            sa.Uv.Add(new Godot.Vector2(u0, vTop));
            sa.Uv.Add(new Godot.Vector2(u1, vTop));

            for (int seg = 0; seg < 3; seg++)
            {
                int b = vBase + seg * 2;
                sa.Idx.Add(b + 0); sa.Idx.Add(b + 1); sa.Idx.Add(b + 3);
                sa.Idx.Add(b + 0); sa.Idx.Add(b + 3); sa.Idx.Add(b + 2);
            }
        }

        string cacheKey = isPampasPlumeLight
            ? "__valais_pampas_plume_light"
            : isPampasPlume
                ? "__valais_pampas_plume_gold"
                : isPampasBlade
                    ? "__valais_pampas_blade_ochre"
                    : "__valais_ornamental_grass";

        if (!_materialCache.TryGetValue(cacheKey, out var plumeMat))
        {
            // Muted Valais autumn-winter pampas palette calibrated to refs/av_de_france.jpg
            // (deep dry umber-taupe base -> warm golden-straw mid -> airy silvery-cream feathery plumes)
            Color tint = isPampasPlumeLight
                ? new Color(0.88f, 0.84f, 0.75f, 1f) // sunlit silvery-cream feathery tips
                : isPampasPlume
                    ? new Color(0.72f, 0.63f, 0.48f, 1f) // warm Valais golden-buff plumes
                    : isPampasBlade
                        ? new Color(0.41f, 0.35f, 0.25f, 1f) // muted dry umber-olive basal skirt
                        : new Color(0.58f, 0.52f, 0.38f, 1f); // muted ornamental fountain grass

            plumeMat = new StandardMaterial3D
            {
                ResourceName = cacheKey,
                AlbedoColor = tint,
                AlbedoTexture = pack.PampasPlume.Albedo,
                NormalEnabled = true,
                NormalTexture = pack.PampasPlume.Normal,
                NormalScale = 0.55f,
                Roughness = 0.94f,
                Metallic = 0.0f,
                MetallicSpecular = 0.03f,
                Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
                AlphaScissorThreshold = isPampasPlumeLight ? 0.34f : (isPampasBlade ? 0.38f : 0.36f),
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
            };
            _materialCache[cacheKey] = plumeMat;
        }

        outMat = plumeMat;
        return true;
    }

    /// <summary>
    /// Appends a lightweight alpha-scissored fallen autumn Valais leaf-scatter ring around boulevard
    /// planters, tree grates, and roundabout curbs so sidewalks break up sterile uniform grey concrete.
    /// </summary>
    private bool TryAppendBoulevardLeafLitterSurface(
        string glbPath,
        Godot.Vector3 glbMin,
        Godot.Vector3 glbMax,
        ArrayMesh arrayMesh,
        Godot.Collections.Array arr,
        int surfIdx)
    {
        string fname = Path.GetFileName(glbPath);
        bool isPlanter = fname.Contains("planter", StringComparison.OrdinalIgnoreCase) ||
                         fname.Contains("tree_grate", StringComparison.OrdinalIgnoreCase);
        bool isSmallPot = fname.Contains("terracotta", StringComparison.OrdinalIgnoreCase) ||
                          fname.Contains("flowerbox", StringComparison.OrdinalIgnoreCase);
        bool isRoundabout = fname.Contains("roundabout", StringComparison.OrdinalIgnoreCase);
        if (!isPlanter && !isRoundabout)
        {
            return false;
        }
        if (!float.IsFinite(glbMin.X) || !float.IsFinite(glbMax.X))
        {
            return false;
        }

        float cx = (glbMin.X + glbMax.X) * 0.5f;
        float cz = (glbMin.Z + glbMax.Z) * 0.5f;
        float rx = MathF.Max(0.32f, (glbMax.X - glbMin.X) * 0.5f);
        float rz = MathF.Max(0.32f, (glbMax.Z - glbMin.Z) * 0.5f);
        // Clamp above Y=0 so foundation skirts (glbMin.Y < 0) never bury leaf-litter below the sidewalk/asphalt
        float baseY = MathF.Max(0f, glbMin.Y) + 0.016f;

        int seed = StringComparer.Ordinal.GetHashCode(fname);
        int patchCount = isRoundabout ? 26 : (isSmallPot ? 7 : 14);
        var pos = new List<Godot.Vector3>(patchCount * 4);
        var norm = new List<Godot.Vector3>(patchCount * 4);
        var uv = new List<Godot.Vector2>(patchCount * 4);
        var idx = new List<int>(patchCount * 6);

        for (int i = 0; i < patchCount; i++)
        {
            float h1 = Hash2(i * 11 + 3, seed & 0xFFFF, 61);
            float h2 = Hash2(i * 17 + 7, (seed >> 8) & 0xFFFF, 103);
            float h3 = Hash2(i * 23 + 13, (seed >> 16) & 0xFFFF, 151);
            float h4 = Hash2(i * 29 + 19, (seed >> 4) & 0xFFFF, 197);

            float ang = (i + h1 * 0.85f) / patchCount * MathF.Tau;
            float radialOut = isRoundabout
                ? (0.10f + h2 * 1.15f)
                : (isSmallPot ? (0.06f + h2 * 0.68f) : (0.08f + h2 * 1.15f));
            float px = cx + MathF.Cos(ang) * (rx + radialOut);
            float pz = cz + MathF.Sin(ang) * (rz + radialOut);
            float py = baseY + h3 * 0.004f;

            float halfSz = (isRoundabout ? 0.30f : (isSmallPot ? 0.22f : 0.26f)) + h4 * (isSmallPot ? 0.14f : 0.18f);
            float yaw = h3 * MathF.Tau;
            float c = MathF.Cos(yaw);
            float s = MathF.Sin(yaw);
            var right = new Godot.Vector3(c * halfSz, 0f, s * halfSz);
            var fwd = new Godot.Vector3(-s * halfSz, 0f, c * halfSz);

            int b = pos.Count;
            pos.Add(new Godot.Vector3(px, py, pz) - right - fwd);
            pos.Add(new Godot.Vector3(px, py, pz) + right - fwd);
            pos.Add(new Godot.Vector3(px, py, pz) + right + fwd);
            pos.Add(new Godot.Vector3(px, py, pz) - right + fwd);

            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);

            uv.Add(new Godot.Vector2(0f, 0f));
            uv.Add(new Godot.Vector2(1f, 0f));
            uv.Add(new Godot.Vector2(1f, 1f));
            uv.Add(new Godot.Vector2(0f, 1f));

            idx.Add(b + 0); idx.Add(b + 1); idx.Add(b + 2);
            idx.Add(b + 0); idx.Add(b + 2); idx.Add(b + 3);
        }

        const string cacheKey = "__valais_autumn_leaf_litter";
        if (!_materialCache.TryGetValue(cacheKey, out var litterMat))
        {
            var img = Image.CreateEmpty(256, 256, false, Image.Format.Rgba8);
            img.Fill(new Color(0f, 0f, 0f, 0f));
            // Paint 24 sparse, subtle matte dusty-brown/taupe fallen Valais leaves (zero glossy bright-orange puddles!)
            for (int li = 0; li < 24; li++)
            {
                float lx = 24f + Hash2(li * 7 + 1, 31, 97) * 208f;
                float ly = 24f + Hash2(li * 13 + 5, 67, 131) * 208f;
                float lRadX = 5.5f + Hash2(li * 17 + 3, 19, 173) * 5.8f;
                float lRadY = lRadX * (0.48f + Hash2(li * 23 + 9, 43, 211) * 0.32f);
                float lAng = Hash2(li * 29 + 11, 89, 241) * MathF.Tau;
                float lc = MathF.Cos(lAng);
                float ls = MathF.Sin(lAng);
                float tone = Hash2(li * 31 + 15, 113, 277);
                Color leafCol = tone < 0.42f
                    ? new Color(0.25f, 0.21f, 0.16f, 1f) // dusty weathered taupe-brown fallen leaf
                    : (tone < 0.78f
                        ? new Color(0.20f, 0.16f, 0.13f, 1f) // dry matte umber leaf
                        : new Color(0.29f, 0.24f, 0.18f, 1f)); // faded dry straw-brown leaf

                int x0 = Math.Clamp((int)(lx - lRadX - 2f), 0, 255);
                int x1 = Math.Clamp((int)(lx + lRadX + 2f), 0, 255);
                int y0 = Math.Clamp((int)(ly - lRadX - 2f), 0, 255);
                int y1 = Math.Clamp((int)(ly + lRadX + 2f), 0, 255);
                for (int py = y0; py <= y1; py++)
                {
                    for (int px = x0; px <= x1; px++)
                    {
                        float dx = px - lx;
                        float dy = py - ly;
                        float u = (dx * lc + dy * ls) / lRadX;
                        float v = (-dx * ls + dy * lc) / lRadY;
                        // Pointed ovate leaf silhouette
                        float pinch = 1.0f - 0.35f * u * u;
                        float d = (u * u) + (v * v) / MathF.Max(0.20f, pinch * pinch);
                        if (d <= 1.0f)
                        {
                            float shade = 0.85f + 0.22f * (1.0f - MathF.Abs(v));
                            img.SetPixel(px, py, new Color(
                                Math.Clamp(leafCol.R * shade, 0f, 1f),
                                Math.Clamp(leafCol.G * shade, 0f, 1f),
                                Math.Clamp(leafCol.B * shade, 0f, 1f),
                                1f));
                        }
                    }
                }
            }
            img.GenerateMipmaps();
            var tex = ImageTexture.CreateFromImage(img);
            litterMat = new StandardMaterial3D
            {
                ResourceName = cacheKey,
                AlbedoColor = Colors.White,
                AlbedoTexture = tex,
                Roughness = 0.96f,
                Metallic = 0.0f,
                MetallicSpecular = 0.0f,
                Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
                AlphaScissorThreshold = 0.36f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
            };
            _materialCache[cacheKey] = litterMat;
        }

        arr[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        arrayMesh.SurfaceSetMaterial(surfIdx, litterMat);
        return true;
    }

    private static bool IsBlossomCapMaterialName(string matName) =>
        matName.Contains("geranium", StringComparison.OrdinalIgnoreCase) ||
        matName.Contains("blossom", StringComparison.OrdinalIgnoreCase) ||
        matName.Contains("flower", StringComparison.OrdinalIgnoreCase);

    private static bool IsPotBoxwoodProp(string glbPath) =>
        glbPath.Contains("planter", StringComparison.OrdinalIgnoreCase) ||
        glbPath.Contains("flowerbox", StringComparison.OrdinalIgnoreCase) ||
        glbPath.Contains("terracotta", StringComparison.OrdinalIgnoreCase) ||
        glbPath.Contains("cafe_terrace", StringComparison.OrdinalIgnoreCase);

    private static bool IsLollipopCanopyMaterialName(string matName, string glbPath)
    {
        if (IsBlossomCapMaterialName(matName)) return true;
        if (!IsCuratedFoliageMaterial(matName)) return false;
        // Preserve ground grasses, ivy, crops, and long formal park hedges as authored,
        // but replace faceted PS1 dodecahedron pot boxwood bushes in terracotta planters & flowerboxes!
        if (matName.Contains("levee", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("sedge", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("ivy", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("crop", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("hedge", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (matName.Contains("boxwood", StringComparison.OrdinalIgnoreCase))
        {
            return IsPotBoxwoodProp(glbPath);
        }
        return true;
    }

    /// <summary>
    /// Replaces solid opaque spherical/faceted lollipop canopy meshes on curated planter trees and
    /// plaza shrubs with airy, multi-tiered Valais deciduous/olive leaf-spray clusters within the
    /// original canopy AABB (zero changes to planter boxes, trunks, benches, or non-foliage surfaces).
    /// </summary>
    private bool TryReplaceLollipopCanopySurface(
        string glbPath,
        string matKey,
        SurfaceAccum sa,
        StandardMaterial3D? srcMat,
        out StandardMaterial3D? outMat)
    {
        outMat = srcMat;
        var pack = _pbrPack;
        if (pack is null) return false;

        string matName = srcMat?.ResourceName is { Length: > 0 } rn ? rn : matKey;
        if (!IsLollipopCanopyMaterialName(matName, glbPath)) return false;
        if (srcMat is not null && srcMat.Transparency != BaseMaterial3D.TransparencyEnum.Disabled) return false;

        bool isBlossomCap = IsBlossomCapMaterialName(matName);
        bool isPotShrub = !isBlossomCap && IsPotBoxwoodProp(glbPath) &&
                          (matName.Contains("boxwood", StringComparison.OrdinalIgnoreCase) ||
                           matName.Contains("shrub", StringComparison.OrdinalIgnoreCase));

        // Compute original canopy AABB
        var minP = sa.Pos[0];
        var maxP = sa.Pos[0];
        for (int i = 1; i < sa.Pos.Count; i++)
        {
            var p = sa.Pos[i];
            if (p.X < minP.X) minP.X = p.X;
            if (p.Y < minP.Y) minP.Y = p.Y;
            if (p.Z < minP.Z) minP.Z = p.Z;
            if (p.X > maxP.X) maxP.X = p.X;
            if (p.Y > maxP.Y) maxP.Y = p.Y;
            if (p.Z > maxP.Z) maxP.Z = p.Z;
        }
        var size = maxP - minP;
        float minH = isBlossomCap ? 0.14f : 0.24f;
        if (size.Y < minH || MathF.Max(size.X, size.Z) < 0.22f) return false;

        var center = (minP + maxP) * 0.5f;
        float rx = MathF.Max(0.14f, size.X * 0.5f);
        float ry = MathF.Max(0.10f, size.Y * 0.5f);
        float rz = MathF.Max(0.14f, size.Z * 0.5f);
        bool isTreeCrown = !isPotShrub && !isBlossomCap && (size.Y >= 0.80f || minP.Y >= 1.10f);

        // Deterministic seed per (glbPath, matKey)
        int seed = StringComparer.Ordinal.GetHashCode(glbPath) ^ (StringComparer.Ordinal.GetHashCode(matKey) * 397);

        bool isVineTrellis = matName.Contains("grape", StringComparison.OrdinalIgnoreCase) ||
                             matName.Contains("vine", StringComparison.OrdinalIgnoreCase);

        if (isVineTrellis && sa.Idx.Count >= 9)
        {
            // Replace blocky solid rectangular vineyard/arbor boxes with airy leaf-spray clusters
            // anchored directly to sampled triangle centroids so trellis rows & walkways stay exact.
            int triCount = sa.Idx.Count / 3;
            int targetCards = Math.Clamp(triCount / 6, 48, 120);
            var anchors = new List<Godot.Vector3>(targetCards);
            for (int c = 0; c < targetCards; c++)
            {
                int ti = (int)((c + 0.5f) * triCount / targetCards);
                ti = Math.Clamp(ti, 0, triCount - 1);
                var p0 = sa.Pos[sa.Idx[ti * 3 + 0]];
                var p1 = sa.Pos[sa.Idx[ti * 3 + 1]];
                var p2 = sa.Pos[sa.Idx[ti * 3 + 2]];
                anchors.Add((p0 + p1 + p2) * (1f / 3f));
            }

            sa.Pos.Clear();
            sa.Norm.Clear();
            sa.Uv.Clear();
            sa.Idx.Clear();

            for (int i = 0; i < anchors.Count; i++)
            {
                float h1 = Hash2(i * 7 + 1, seed & 0xFFFF, 41);
                float h2 = Hash2(i * 13 + 3, (seed >> 8) & 0xFFFF, 73);
                float h3 = Hash2(i * 19 + 5, (seed >> 16) & 0xFFFF, 109);
                var cardCenter = anchors[i] + new Godot.Vector3((h1 - 0.5f) * 0.18f, (h2 - 0.5f) * 0.14f, (h3 - 0.5f) * 0.18f);
                float sz = 0.44f + 0.24f * h3;
                float hw = sz * 0.54f;
                float hh = sz * 0.50f;
                float yaw = h1 * MathF.Tau;
                float pitch = (h2 - 0.5f) * 0.90f;
                var right = new Godot.Vector3(MathF.Cos(yaw), MathF.Sin(pitch) * 0.42f, MathF.Sin(yaw)).Normalized();
                var up = new Godot.Vector3(-MathF.Sin(yaw) * MathF.Sin(pitch) * 0.45f, MathF.Cos(pitch) * 0.85f + 0.25f, MathF.Cos(yaw) * MathF.Sin(pitch) * 0.45f).Normalized();
                var nBase = (Godot.Vector3.Up * 0.78f + right.Cross(up) * 0.35f).Normalized();

                float u0 = (i & 1) == 0 ? 0f : 1f;
                float u1 = 1f - u0;
                int vBase = sa.Pos.Count;
                sa.Pos.Add(cardCenter - right * hw - up * hh);
                sa.Pos.Add(cardCenter + right * hw - up * hh);
                sa.Pos.Add(cardCenter + right * hw + up * hh);
                sa.Pos.Add(cardCenter - right * hw + up * hh);
                sa.Norm.Add(nBase); sa.Norm.Add(nBase); sa.Norm.Add(nBase); sa.Norm.Add(nBase);
                sa.Uv.Add(new Godot.Vector2(u0, 1f));
                sa.Uv.Add(new Godot.Vector2(u1, 1f));
                sa.Uv.Add(new Godot.Vector2(u1, 0f));
                sa.Uv.Add(new Godot.Vector2(u0, 0f));
                sa.Idx.Add(vBase + 0); sa.Idx.Add(vBase + 1); sa.Idx.Add(vBase + 2);
                sa.Idx.Add(vBase + 0); sa.Idx.Add(vBase + 2); sa.Idx.Add(vBase + 3);
            }

            const string vineKey = "__valais_leaf_spray_vine";
            if (!_materialCache.TryGetValue(vineKey, out var vineMat))
            {
                vineMat = new StandardMaterial3D
                {
                    ResourceName = vineKey,
                    AlbedoColor = new Color(0.35f, 0.39f, 0.23f, 1f), // muted Valais Clavau olive-ochre grapevine
                    AlbedoTexture = pack.LeafSpray.Albedo,
                    NormalEnabled = true,
                    NormalTexture = pack.LeafSpray.Normal,
                    NormalScale = 0.85f,
                    Roughness = 0.92f,
                    Metallic = 0.0f,
                    MetallicSpecular = 0.04f,
                    Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
                    AlphaScissorThreshold = 0.42f,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
                };
                _materialCache[vineKey] = vineMat;
            }
            outMat = vineMat;
            return true;
        }

        sa.Pos.Clear();
        sa.Norm.Clear();
        sa.Uv.Clear();
        sa.Idx.Clear();
        sa.Col = new List<Color>(256);

        int clusterCount = isTreeCrown ? 62 : (isPotShrub ? 44 : (isBlossomCap ? 20 : 28));
        float goldenAngle = 2.39996323f;

        // Precompute 5 asymmetric forked sub-bough centers for tree crowns so plaza planter saplings
        // read as airy, irregular branched crowns instead of compact round CG lollipops!
        var boughCenters = new Godot.Vector3[5];
        var boughRadii = new float[5];
        if (isTreeCrown)
        {
            float baseAz = ((seed & 255) / 255.0f) * MathF.Tau;
            for (int b = 0; b < 5; b++)
            {
                float bh1 = Hash2(b * 11 + 3, seed & 0xFFFF, 61);
                float bh2 = Hash2(b * 17 + 7, (seed >> 8) & 0xFFFF, 97);
                float bAz = baseAz + b * (MathF.Tau / 5.0f) + (bh1 - 0.5f) * 0.65f;
                bool isLeader = (b == 4);
                float bRadOff = isLeader ? (0.16f + 0.14f * bh1) : (0.52f + 0.34f * bh1);
                float bYOff = isLeader ? (0.68f + 0.24f * bh2) : (-0.28f + 0.72f * bh2);
                boughCenters[b] = new Godot.Vector3(
                    MathF.Cos(bAz) * bRadOff * rx * 1.18f,
                    bYOff * ry * 1.08f,
                    MathF.Sin(bAz) * bRadOff * rz * 1.18f);
                boughRadii[b] = isLeader ? (0.48f + 0.16f * bh2) : (0.56f + 0.22f * bh1);
            }
        }

        for (int i = 0; i < clusterCount; i++)
        {
            float t = (i + 0.5f) / clusterCount;
            float h1 = Hash2(i * 7 + 1, seed & 0xFFFF, 41);
            float h2 = Hash2(i * 13 + 3, (seed >> 8) & 0xFFFF, 73);
            float h3 = Hash2(i * 19 + 5, (seed >> 16) & 0xFFFF, 109);
            float h4 = Hash2(i * 23 + 7, seed & 0xFFFF, 151);

            float yNorm;
            float xOff, yOff, zOff;
            float az;
            float radialNorm;

            if (isTreeCrown)
            {
                // Assign each leaf spray to one of the 5 asymmetric forked sub-boughs (open air gaps between boughs!)
                int bIdx = (i < 10) ? 4 : (i % 4);
                var bc = boughCenters[bIdx];
                float br = boughRadii[bIdx];
                az = i * goldenAngle + (h2 - 0.5f) * 0.85f;
                float elevAng = (h1 - 0.42f) * 1.35f;
                float localR = (0.32f + 0.68f * MathF.Sqrt(h3)) * br;
                xOff = bc.X + MathF.Cos(az) * MathF.Cos(elevAng) * localR * rx;
                zOff = bc.Z + MathF.Sin(az) * MathF.Cos(elevAng) * localR * rz;
                yOff = bc.Y + MathF.Sin(elevAng) * localR * ry * 0.85f;
                // Slightly asymmetric wind-lean & airy crown spread (breaks spherical silhouette)
                xOff += (yOff / MathF.Max(0.25f, ry)) * rx * 0.12f;
                yNorm = Math.Clamp(yOff / MathF.Max(0.20f, ry), -0.95f, 1.15f);
                radialNorm = Math.Clamp(MathF.Sqrt((xOff * xOff) / (rx * rx) + (zOff * zOff) / (rz * rz)), 0f, 1.35f);
            }
            else
            {
                // Organic asymmetric shrub/blossom distribution
                yNorm = isPotShrub
                    ? (-0.86f + 1.72f * t + (h1 - 0.5f) * 0.26f)
                    : (-0.70f + 1.45f * t + (h1 - 0.5f) * 0.24f);
                yNorm = Math.Clamp(yNorm, -0.92f, 0.98f);
                float profile = MathF.Sqrt(MathF.Max(0.06f, 1.0f - yNorm * yNorm * 0.88f));
                az = i * goldenAngle + (h2 - 0.5f) * 0.55f;
                float lobeMod = 0.82f + 0.26f * MathF.Sin(az * 3.0f + (seed & 7)) + 0.16f * MathF.Cos(az * 5.0f - 0.8f);
                float shellR = MathF.Pow(0.28f + 0.72f * h3, 0.55f) * profile * lobeMod;
                xOff = MathF.Cos(az) * shellR * rx * (isPotShrub ? 0.94f : 0.82f);
                zOff = MathF.Sin(az) * shellR * rz * (isPotShrub ? 0.94f : 0.82f);
                yOff = yNorm * ry * (isPotShrub ? 0.92f : 0.78f);
                radialNorm = Math.Clamp(shellR, 0f, 1.15f);
            }
            var cardCenter = center + new Godot.Vector3(xOff, yOff, zOff);

            // Card size proportional to crown radius, finer wispy clusters on outer tips for lacy natural silhouette
            float crownRad = MathF.Max(MathF.Max(rx, rz), ry);
            float baseCardSize = isTreeCrown
                ? Math.Clamp(crownRad * (0.34f + 0.28f * h4) * (1.04f - 0.20f * MathF.Abs(yNorm)), 0.20f, 0.86f)
                : (isBlossomCap
                    ? Math.Clamp(crownRad * (0.34f + 0.20f * h4), 0.08f, 0.17f)
                    : (isPotShrub
                        ? Math.Clamp(crownRad * (0.50f + 0.22f * h4), 0.13f, 0.25f)
                        : Math.Clamp(crownRad * (0.52f + 0.24f * h4), 0.16f, 0.42f)));
            float hw = baseCardSize * 0.52f;
            float hh = baseCardSize * 0.56f;

            // Orient spray card roughly outward & slightly tilted so leaves catch sun naturally from all view angles
            var outDir = new Godot.Vector3(xOff / rx, yNorm * 0.65f + 0.28f, zOff / rz);
            if (outDir.LengthSquared() < 1e-4f) outDir = Godot.Vector3.Up;
            outDir = outDir.Normalized();

            // Two crossed orientations per Fibonacci slot (alternating radial-fan vs tangential-canopy pitch)
            float cardYaw = az + ((i & 1) == 0 ? 0.35f : 1.72f) + (h1 - 0.5f) * 0.75f;
            float cardPitch = ((i & 1) == 0 ? 0.38f : -0.46f) + (h2 - 0.5f) * 0.42f;
            var right = new Godot.Vector3(MathF.Cos(cardYaw), MathF.Sin(cardPitch) * 0.35f, MathF.Sin(cardYaw)).Normalized();
            var upApprox = (Godot.Vector3.Up * 0.75f + outDir * 0.45f).Normalized();
            var fwd = right.Cross(upApprox);
            if (fwd.LengthSquared() < 1e-4f) fwd = Godot.Vector3.Forward;
            fwd = fwd.Normalized();
            var up = fwd.Cross(right).Normalized();

            // Subtle dome-bend on the card normal (outward + upward hemisphere bias prevents harsh flat-card lighting)
            var nBase = (outDir * 0.55f + Godot.Vector3.Up * 0.72f).Normalized();
            var nL = (nBase - right * 0.18f).Normalized();
            var nR = (nBase + right * 0.18f).Normalized();
            var nTop = (nBase + up * 0.22f).Normalized();

            // Interior crown AO + subtle warm autumn-olive branch variation (kills uniform flat-green CG ball)
            float crownAo = Math.Clamp(0.56f + 0.24f * radialNorm + 0.20f * (yNorm * 0.5f + 0.5f), 0.52f, 1.06f);
            float warmShift = (h4 - 0.5f) * 0.14f;
            var colBot = new Color(
                Math.Clamp(crownAo * (0.90f + warmShift), 0.35f, 1.0f),
                Math.Clamp(crownAo * (0.92f - warmShift * 0.35f), 0.35f, 1.0f),
                Math.Clamp(crownAo * (0.86f - warmShift * 0.5f), 0.35f, 1.0f),
                1f);
            var colTop = new Color(
                Math.Clamp(crownAo * (1.04f + warmShift), 0.40f, 1.08f),
                Math.Clamp(crownAo * (1.02f - warmShift * 0.25f), 0.40f, 1.06f),
                Math.Clamp(crownAo * (0.94f - warmShift * 0.45f), 0.40f, 1.02f),
                1f);

            // 4-vertex quad with subtle random UV flip for visual variety
            float u0 = (i & 2) == 0 ? 0f : 1f;
            float u1 = 1f - u0;
            int vBase = sa.Pos.Count;
            sa.Pos.Add(cardCenter - right * hw - up * hh);
            sa.Pos.Add(cardCenter + right * hw - up * hh);
            sa.Pos.Add(cardCenter + right * hw + up * hh + fwd * (baseCardSize * 0.08f));
            sa.Pos.Add(cardCenter - right * hw + up * hh + fwd * (baseCardSize * 0.08f));

            sa.Norm.Add(nL);
            sa.Norm.Add(nR);
            sa.Norm.Add((nR + nTop).Normalized());
            sa.Norm.Add((nL + nTop).Normalized());

            sa.Uv.Add(new Godot.Vector2(u0, 1f));
            sa.Uv.Add(new Godot.Vector2(u1, 1f));
            sa.Uv.Add(new Godot.Vector2(u1, 0f));
            sa.Uv.Add(new Godot.Vector2(u0, 0f));

            sa.Col.Add(colBot);
            sa.Col.Add(colBot);
            sa.Col.Add(colTop);
            sa.Col.Add(colTop);

            sa.Idx.Add(vBase + 0); sa.Idx.Add(vBase + 1); sa.Idx.Add(vBase + 2);
            sa.Idx.Add(vBase + 0); sa.Idx.Add(vBase + 2); sa.Idx.Add(vBase + 3);
        }

        // Select muted Valais deciduous/olive canopy tint (dark inner vs sunlit outer vs dry sage pot shrub vs muted geranium sprigs)
        bool isDarkTier = matName.Contains("dark", StringComparison.OrdinalIgnoreCase) ||
                          matName.Contains("deep", StringComparison.OrdinalIgnoreCase);
        bool isShrubTier = !isTreeCrown || isPotShrub || matName.Contains("shrub", StringComparison.OrdinalIgnoreCase);
        string variantKey = isBlossomCap
            ? "__valais_leaf_spray_geranium"
            : (isDarkTier
                ? "__valais_leaf_spray_dark"
                : (isShrubTier ? "__valais_leaf_spray_shrub" : "__valais_leaf_spray_sunlit"));

        if (!_materialCache.TryGetValue(variantKey, out var cachedMat))
        {
            Color tint = isBlossomCap
                ? new Color(0.42f, 0.19f, 0.19f, 1f)   // subtle matte Valais dusty-crimson geranium sprigs
                : (isDarkTier
                    ? new Color(0.22f, 0.26f, 0.18f, 1f)   // deep shaded Valais linden/olive foliage
                    : (isShrubTier
                        ? new Color(0.26f, 0.30f, 0.20f, 1f) // soft matte Valais sage-olive pot shrub sprigs
                        : new Color(0.28f, 0.32f, 0.20f, 1f))); // muted sunlit Valais deciduous olive-green crown
            cachedMat = new StandardMaterial3D
            {
                ResourceName = variantKey,
                AlbedoColor = tint,
                AlbedoTexture = pack.LeafSpray.Albedo,
                VertexColorUseAsAlbedo = true,
                NormalEnabled = true,
                NormalTexture = pack.LeafSpray.Normal,
                NormalScale = 0.85f,
                Roughness = (isBlossomCap || isShrubTier) ? 0.94f : 0.92f,
                Metallic = 0.0f,
                MetallicSpecular = (isBlossomCap || isShrubTier) ? 0.02f : 0.03f,
                Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
                AlphaScissorThreshold = isBlossomCap ? 0.48f : 0.44f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
            };
            _materialCache[variantKey] = cachedMat;
        }

        outMat = cachedMat;
        return true;
    }

    /// <summary>
    /// Tones down stark bright-white concrete/limestone planter boxes on plazas (e.g. Place de la Planta
    /// <c>oldtown_tree_planter_grate.glb</c> and <c>planta_granite_bench_planter_bay.glb</c>) into
    /// weathered dark-grey Valais granite/stone with baked ground-contact base AO.
    /// </summary>
    private bool TryToneDownPlanterStoneSurface(
        string glbPath,
        string matKey,
        SurfaceAccum sa,
        StandardMaterial3D? srcMat,
        out StandardMaterial3D? outMat)
    {
        outMat = srcMat;
        if (srcMat is null || sa.Pos.Count == 0) return false;

        string fname = Path.GetFileName(glbPath);
        bool isPlanterGlb =
            fname.Contains("planter", StringComparison.OrdinalIgnoreCase) ||
            fname.Contains("planta_granite", StringComparison.OrdinalIgnoreCase) ||
            fname.Contains("planta_water", StringComparison.OrdinalIgnoreCase);
        if (!isPlanterGlb) return false;

        string matName = srcMat.ResourceName is { Length: > 0 } rn ? rn : matKey;
        bool isBrightWhiteStone =
            matName.Contains("valais_limestone", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("ValaisGraniteLight", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("SwissConcrete", StringComparison.OrdinalIgnoreCase);
        bool isMidPlanterStone =
            matName.Contains("concrete_slab", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("stone_trim", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("plinth_stone", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("planter_body", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("ValaisGraniteDark", StringComparison.OrdinalIgnoreCase);
        if (!isBrightWhiteStone && !isMidPlanterStone) return false;

        float minY = sa.Pos[0].Y;
        float maxY = sa.Pos[0].Y;
        for (int i = 1; i < sa.Pos.Count; i++)
        {
            float y = sa.Pos[i].Y;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        float invSpanY = 1.0f / MathF.Max(0.12f, maxY - minY);

        sa.Col = new List<Color>(sa.Pos.Count);
        for (int i = 0; i < sa.Pos.Count; i++)
        {
            var p = sa.Pos[i];
            float hNorm = Math.Clamp((p.Y - minY) * invSpanY, 0f, 1f);
            // Smooth dark ground-contact AO skirt at the base of the planter box
            float tAo = Math.Clamp(hNorm / 0.42f, 0f, 1f);
            float baseAo = 0.44f + 0.56f * (tAo * tAo * (3f - 2f * tAo));
            // Subtle stone weathering variation so flat concrete sides never look uniformly sterile
            float weather = 0.92f + 0.12f * MathF.Sin(p.X * 5.3f + p.Z * 4.1f + p.Y * 3.7f);
            float v = Math.Clamp(baseAo * weather, 0.36f, 1.0f);
            sa.Col.Add(new Color(v * 0.98f, v * 0.99f, v * 1.01f, 1f));
        }

        string tonedKey = $"__planter_granite_toned_{matKey}";
        if (!_materialCache.TryGetValue(tonedKey, out var tonedMat))
        {
            tonedMat = (StandardMaterial3D)srcMat.Duplicate();
            tonedMat.ResourceName = tonedKey;
            var c = tonedMat.AlbedoColor;
            float multR = isBrightWhiteStone ? 0.38f : 0.72f;
            float multG = isBrightWhiteStone ? 0.375f : 0.715f;
            float multB = isBrightWhiteStone ? 0.37f : 0.71f;
            tonedMat.AlbedoColor = new Color(
                Math.Clamp(c.R * multR, 0.08f, 0.42f),
                Math.Clamp(c.G * multG, 0.08f, 0.415f),
                Math.Clamp(c.B * multB, 0.08f, 0.41f),
                c.A);
            tonedMat.VertexColorUseAsAlbedo = true;
            tonedMat.Roughness = MathF.Max(tonedMat.Roughness, 0.90f);
            tonedMat.Metallic = MathF.Min(tonedMat.Metallic, 0.03f);
            tonedMat.MetallicSpecular = 0.14f;
            _materialCache[tonedKey] = tonedMat;
        }

        outMat = tonedMat;
        return true;
    }

    /// <summary>
    /// Upgrades <c>wet_stone_ao</c> skirts into feathered wet-cobble &amp; ground-contact AO rings
    /// (preventing buried discs on planters and eliminating hard octagonal concrete slabs around
    /// Fontaine du Lion) and turns opaque <c>water_arc</c> tubes into translucent aerated/misty jets.
    /// </summary>
    private bool TryEnhanceWetStoneAoOrWaterArcSurface(
        string glbPath,
        string matKey,
        SurfaceAccum sa,
        StandardMaterial3D? srcMat,
        out StandardMaterial3D? outMat)
    {
        outMat = srcMat;
        var pack = _pbrPack;
        if (pack is null || sa.Pos.Count == 0) return false;

        string matName = srcMat?.ResourceName is { Length: > 0 } rn ? rn : matKey;
        bool isWetAo = matName.Contains("wet_stone_ao", StringComparison.OrdinalIgnoreCase);
        bool isWaterArc = matName.Contains("water_arc", StringComparison.OrdinalIgnoreCase);
        if (!isWetAo && !isWaterArc) return false;

        string fname = Path.GetFileName(glbPath);
        if (isWaterArc)
        {
            sa.Col = new List<Color>(sa.Pos.Count);
            for (int i = 0; i < sa.Pos.Count; i++)
            {
                var p = sa.Pos[i];
                // Parabolic fountain stream: y ~ 1.66 (brass nozzle) -> 0.75 (basin splash collar)
                float tFall = Math.Clamp((1.68f - p.Y) / 0.94f, 0f, 1f);
                bool isSplashRing = p.Y <= 0.785f;
                float alpha = isSplashRing
                    ? 0.64f
                    : Lerp(0.58f, 0.38f, SmoothStep(0.10f, 0.88f, tFall));
                float froth = isSplashRing ? 1.0f : Lerp(0.84f, 0.98f, tFall);
                sa.Col.Add(new Color(0.86f * froth, 0.93f * froth, 0.97f * froth, alpha));
            }

            const string jetKey = "__fountain_water_arc_mist";
            if (!_materialCache.TryGetValue(jetKey, out var jetMat))
            {
                jetMat = new StandardMaterial3D
                {
                    ResourceName = jetKey,
                    AlbedoColor = new Color(0.86f, 0.93f, 0.96f, 0.88f),
                    AlbedoTexture = pack.FountainWaterJet.Albedo,
                    VertexColorUseAsAlbedo = true,
                    NormalEnabled = true,
                    NormalTexture = pack.FountainWaterJet.Normal,
                    NormalScale = 0.85f,
                    Roughness = 0.08f,
                    Metallic = 0.04f,
                    MetallicSpecular = 0.90f,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                    DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    Uv1Scale = new Godot.Vector3(1.5f, 1.8f, 1.0f),
                    TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
                };
                _materialCache[jetKey] = jetMat;
            }
            outMat = jetMat;
            return true;
        }

        // Wet cobble & ground-contact AO skirt (fountain, terracotta planters, benches, bins)
        bool isFountain = fname.Contains("fontaine", StringComparison.OrdinalIgnoreCase) ||
                          fname.Contains("fountain", StringComparison.OrdinalIgnoreCase);
        bool isTerracotta = fname.Contains("terracotta", StringComparison.OrdinalIgnoreCase);

        float maxR = 0.25f;
        for (int i = 0; i < sa.Pos.Count; i++)
        {
            var p = sa.Pos[i];
            float r = MathF.Sqrt(p.X * p.X + p.Z * p.Z);
            if (r > maxR) maxR = r;
        }

        sa.Col = new List<Color>(sa.Pos.Count);
        for (int i = 0; i < sa.Pos.Count; i++)
        {
            var p = sa.Pos[i];
            if (isTerracotta && p.Y >= 0.0f)
            {
                // Lift above yOffset=-0.02 so the contact-AO collar renders cleanly above cobbles
                p.Y = 0.036f;
                sa.Pos[i] = p;
            }
            else if (isFountain && p.Y >= 0.02f)
            {
                // Keep fountain wet splash apron gently seated just above street deck (yOffset=-0.04)
                p.Y = MathF.Max(p.Y, 0.058f);
                sa.Pos[i] = p;
            }

            float r = MathF.Sqrt(p.X * p.X + p.Z * p.Z);
            float alpha;
            float shade;
            if (p.Y < 0.015f)
            {
                // Buried slope skirt: fade to transparent so sloped decks never show hard clip edges
                alpha = 0f;
                shade = 0.25f;
            }
            else if (isFountain)
            {
                // Fontaine du Lion: dark contact AO hugging plinth (r<=1.92), damp cobble splash pool (1.92..2.38 + spout pools)
                float dSpoutL = MathF.Sqrt((p.X + 1.98f) * (p.X + 1.98f) + p.Z * p.Z);
                float dSpoutR = MathF.Sqrt((p.X - 1.98f) * (p.X - 1.98f) + p.Z * p.Z);
                float dSpout = MathF.Min(dSpoutL, dSpoutR);
                float spoutPool = 1.0f - SmoothStep(0.28f, 0.64f, dSpout);
                float innerAo = 1.0f - SmoothStep(1.76f, 2.02f, r);
                float outerFade = 1.0f - SmoothStep(1.98f, 2.60f, r);
                float organic = 0.90f + 0.10f * MathF.Sin(p.X * 4.3f + p.Z * 5.1f);
                alpha = Math.Clamp(MathF.Max(outerFade * 0.68f, spoutPool * 0.78f) * organic, 0f, 0.88f);
                alpha = MathF.Max(alpha, innerAo * 0.90f);
                shade = Lerp(0.26f, 0.11f, innerAo);
            }
            else
            {
                float innerR = maxR * 0.56f;
                float edgeFade = 1.0f - SmoothStep(innerR, maxR * 0.98f, r);
                alpha = Math.Clamp(edgeFade * 0.80f, 0f, 0.84f);
                shade = Lerp(0.28f, 0.16f, edgeFade);
            }
            sa.Col.Add(new Color(shade, shade * 0.99f, shade * 0.97f, alpha));
        }

        string wetKey = isFountain ? "__wet_basin_cobbles_ao" : "__prop_wet_stone_ao";
        if (!_materialCache.TryGetValue(wetKey, out var wetMat))
        {
            wetMat = new StandardMaterial3D
            {
                ResourceName = wetKey,
                AlbedoColor = isFountain ? new Color(0.34f, 0.33f, 0.32f, 1.0f) : new Color(0.36f, 0.35f, 0.34f, 1.0f),
                AlbedoTexture = pack.UrbanPaver.Albedo,
                VertexColorUseAsAlbedo = true,
                NormalEnabled = true,
                NormalTexture = pack.UrbanPaver.Normal,
                NormalScale = isFountain ? 1.15f : 0.75f,
                Roughness = isFountain ? 0.36f : 0.72f,
                Metallic = 0.02f,
                MetallicSpecular = isFountain ? 0.36f : 0.24f,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
                Uv1Triplanar = true,
                Uv1Scale = new Godot.Vector3(0.48f, 0.48f, 0.48f),
                TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
            };
            _materialCache[wetKey] = wetMat;
        }
        outMat = wetMat;
        return true;
    }

    /// <summary>
    /// Appends soft radial ground-contact AO shadow quads beneath cafe terrace tables/chairs/A-frames
    /// and plaza planters so street furniture grounds crisply onto sunlit Old Town cobblestones.
    /// </summary>
    private bool TryAppendPropGroundContactAoSurface(
        string glbPath,
        Godot.Vector3 glbMin,
        Godot.Vector3 glbMax,
        ArrayMesh arrayMesh,
        Godot.Collections.Array arr,
        int surfIdx)
    {
        if (!float.IsFinite(glbMin.X) || !float.IsFinite(glbMax.X)) return false;

        string fname = Path.GetFileName(glbPath);
        if (fname.Contains("balcony", StringComparison.OrdinalIgnoreCase) ||
            fname.Contains("wall_lantern", StringComparison.OrdinalIgnoreCase) ||
            fname.Contains("hanging_shop_sign", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool isBistro = fname.Contains("bistro_terrace", StringComparison.OrdinalIgnoreCase);
        bool isCafeSet = !isBistro && fname.Contains("cafe", StringComparison.OrdinalIgnoreCase);
        bool isPlanterBox = fname.Contains("tree_planter_grate", StringComparison.OrdinalIgnoreCase) ||
                            fname.Contains("planta_granite_bench_planter", StringComparison.OrdinalIgnoreCase) ||
                            fname.Contains("oldtown_iron_bench", StringComparison.OrdinalIgnoreCase);
        if (!isBistro && !isCafeSet && !isPlanterBox)
        {
            return false;
        }

        var pos = new List<Godot.Vector3>(16);
        var norm = new List<Godot.Vector3>(16);
        var uv = new List<Godot.Vector2>(16);
        var col = new List<Color>(16);
        var idx = new List<int>(24);

        void AddAoQuad(float cx, float cz, float y, float rx, float rz, float alphaScale)
        {
            int b = pos.Count;
            pos.Add(new Godot.Vector3(cx - rx, y, cz - rz));
            pos.Add(new Godot.Vector3(cx + rx, y, cz - rz));
            pos.Add(new Godot.Vector3(cx + rx, y, cz + rz));
            pos.Add(new Godot.Vector3(cx - rx, y, cz + rz));
            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);
            norm.Add(Godot.Vector3.Up);
            uv.Add(new Godot.Vector2(0f, 0f));
            uv.Add(new Godot.Vector2(1f, 0f));
            uv.Add(new Godot.Vector2(1f, 1f));
            uv.Add(new Godot.Vector2(0f, 1f));
            var c = new Color(1f, 1f, 1f, alphaScale);
            col.Add(c); col.Add(c); col.Add(c); col.Add(c);
            idx.Add(b + 0); idx.Add(b + 1); idx.Add(b + 2);
            idx.Add(b + 0); idx.Add(b + 2); idx.Add(b + 3);
        }

        if (isBistro)
        {
            // Localized per-piece AO pads follow sloped Old Town cobbles cleanly (yOffset=-0.01 -> +1.6cm)
            AddAoQuad(-0.18f, -0.06f, 0.026f, 0.58f, 0.50f, 0.72f); // bistro table base
            AddAoQuad(-0.80f, -0.02f, 0.026f, 0.40f, 0.40f, 0.64f); // left chair
            AddAoQuad(0.44f, -0.12f, 0.026f, 0.40f, 0.40f, 0.64f);  // right chair
            AddAoQuad(0.98f, 0.22f, 0.026f, 0.44f, 0.40f, 0.64f);   // A-frame chalkboard
        }
        else
        {
            float cx = (glbMin.X + glbMax.X) * 0.5f;
            float cz = (glbMin.Z + glbMax.Z) * 0.5f;
            float rx = MathF.Max(0.35f, (glbMax.X - glbMin.X) * 0.5f + 0.24f);
            float rz = MathF.Max(0.35f, (glbMax.Z - glbMin.Z) * 0.5f + 0.24f);
            float yAo = isPlanterBox ? 0.036f : 0.032f;
            AddAoQuad(cx, cz, yAo, rx, rz, isPlanterBox ? 0.72f : 0.62f);
        }

        const string aoKey = "__prop_ground_contact_ao";
        if (!_materialCache.TryGetValue(aoKey, out var aoMat))
        {
            var aoTex = CreateGroundContactAoDiscTexture(128);
            aoMat = new StandardMaterial3D
            {
                ResourceName = aoKey,
                AlbedoColor = new Color(0.08f, 0.075f, 0.07f, 1.0f),
                AlbedoTexture = aoTex,
                VertexColorUseAsAlbedo = true,
                Roughness = 0.96f,
                Metallic = 0.0f,
                MetallicSpecular = 0.02f,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled,
                TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps
            };
            _materialCache[aoKey] = aoMat;
        }

        arr[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        arr[(int)Mesh.ArrayType.Color] = col.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        arrayMesh.SurfaceSetMaterial(surfIdx, aoMat);
        arr[(int)Mesh.ArrayType.Color] = new Variant();
        return true;
    }

    private string[] ParseAndRegisterMaterials(string glbPath, JsonElement root, BufferViewInfo[] bvs, ReadOnlySpan<byte> bin)
    {
        if (!root.TryGetProperty("materials", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        JsonElement texturesArr = default;
        bool hasTexturesArr = root.TryGetProperty("textures", out texturesArr) && texturesArr.ValueKind == JsonValueKind.Array;
        JsonElement imagesArr = default;
        bool hasImagesArr = root.TryGetProperty("images", out imagesArr) && imagesArr.ValueKind == JsonValueKind.Array;
        Dictionary<int, ImageTexture?>? glbTextureCache = null;

        var keys = new string[arr.GetArrayLength()];
        int i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var np) ? (np.GetString() ?? "default") : "default";
            if (HasEmbeddedTextures(el) && hasTexturesArr && hasImagesArr)
            {
                string uniqueKey = $"{glbPath}#mat{i}";
                keys[i] = uniqueKey;
                if (!_materialCache.ContainsKey(uniqueKey))
                {
                    glbTextureCache ??= new Dictionary<int, ImageTexture?>(imagesArr.GetArrayLength());
                    _materialCache[uniqueKey] = BuildEmbeddedPbrMaterial(name, el, texturesArr, imagesArr, bvs, bin, glbTextureCache);
                }
            }
            else
            {
                keys[i] = name;
                if (!_materialCache.ContainsKey(name))
                {
                    _materialCache[name] = BuildWeatheredMaterial(name, el);
                }
            }
            i++;
        }
        return keys;
    }

    private static bool HasEmbeddedTextures(JsonElement el)
    {
        if (el.TryGetProperty("normalTexture", out _) ||
            el.TryGetProperty("occlusionTexture", out _) ||
            el.TryGetProperty("emissiveTexture", out _))
        {
            return true;
        }
        if (el.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorTexture", out _) ||
                pbr.TryGetProperty("metallicRoughnessTexture", out _))
            {
                return true;
            }
        }
        return false;
    }

    private ImageTexture? TryDecodeGltfTexture(
        int textureIndex,
        JsonElement texturesArr,
        JsonElement imagesArr,
        BufferViewInfo[] bvs,
        ReadOnlySpan<byte> bin,
        Dictionary<int, ImageTexture?> cache)
    {
        if (textureIndex < 0 || textureIndex >= texturesArr.GetArrayLength())
        {
            return null;
        }
        var texEl = texturesArr[textureIndex];
        if (!texEl.TryGetProperty("source", out var srcEl) || srcEl.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        int imgIdx = srcEl.GetInt32();
        if (cache.TryGetValue(imgIdx, out var cached))
        {
            return cached;
        }
        if (imgIdx < 0 || imgIdx >= imagesArr.GetArrayLength())
        {
            cache[imgIdx] = null;
            return null;
        }

        var imgEl = imagesArr[imgIdx];
        if (!imgEl.TryGetProperty("bufferView", out var bvProp) || bvProp.ValueKind != JsonValueKind.Number)
        {
            cache[imgIdx] = null;
            return null;
        }
        int bvIdx = bvProp.GetInt32();
        if ((uint)bvIdx >= (uint)bvs.Length)
        {
            cache[imgIdx] = null;
            return null;
        }
        var bv = bvs[bvIdx];
        if (bv.ByteOffset < 0 || bv.ByteLength <= 0 || (long)bv.ByteOffset + bv.ByteLength > bin.Length)
        {
            cache[imgIdx] = null;
            return null;
        }

        byte[] imgBytes = bin.Slice(bv.ByteOffset, bv.ByteLength).ToArray();
        string? mimeType = imgEl.TryGetProperty("mimeType", out var mt) && mt.ValueKind == JsonValueKind.String
            ? mt.GetString()
            : null;
        bool isPng = string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase) ||
                     (imgBytes.Length >= 4 && imgBytes[0] == 0x89 && imgBytes[1] == 0x50 && imgBytes[2] == 0x4E && imgBytes[3] == 0x47);

        using var img = new Image();
        Error err = isPng ? img.LoadPngFromBuffer(imgBytes) : img.LoadJpgFromBuffer(imgBytes);
        if (err != Error.Ok || img.IsEmpty())
        {
            GD.PushWarning($"SionCuratedPropsRenderer: failed decoding embedded glTF image[{imgIdx}] ({mimeType ?? "unknown"}): {err}.");
            cache[imgIdx] = null;
            return null;
        }
        if (!img.HasMipmaps())
        {
            img.GenerateMipmaps();
        }
        var tex = ImageTexture.CreateFromImage(img);
        _ownedTextures.Add(tex);
        cache[imgIdx] = tex;
        return tex;
    }

    public static bool IsCuratedFoliageMaterial(string? materialName) =>
        GroundCoverLayout.IsCuratedFoliageMaterial(materialName);

    public static (float R, float G, float B) TameValaisFoliageLinearColor(
        float lr,
        float lg,
        float lb,
        bool hasEmbeddedAlbedoTexture) =>
        GroundCoverLayout.TameValaisFoliageLinearColor(lr, lg, lb, hasEmbeddedAlbedoTexture);

    private StandardMaterial3D BuildEmbeddedPbrMaterial(
        string name,
        JsonElement el,
        JsonElement texturesArr,
        JsonElement imagesArr,
        BufferViewInfo[] bvs,
        ReadOnlySpan<byte> bin,
        Dictionary<int, ImageTexture?> cache)
    {
        float lr = 1f, lg = 1f, lb = 1f, alpha = 1f;
        float metallic = 1f;
        float roughness = 1f;
        ImageTexture? baseColorTex = null;
        ImageTexture? mrTex = null;

        if (el.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorFactor", out var bc) && bc.ValueKind == JsonValueKind.Array && bc.GetArrayLength() >= 3)
            {
                lr = bc[0].GetSingle();
                lg = bc[1].GetSingle();
                lb = bc[2].GetSingle();
                if (bc.GetArrayLength() >= 4) alpha = bc[3].GetSingle();
            }
            bool hasMrTex = pbr.TryGetProperty("metallicRoughnessTexture", out var mrEl) &&
                            mrEl.TryGetProperty("index", out var mrIdxEl);
            metallic = pbr.TryGetProperty("metallicFactor", out var mp) ? mp.GetSingle() : (hasMrTex ? 1f : 0f);
            roughness = pbr.TryGetProperty("roughnessFactor", out var rp) ? rp.GetSingle() : (hasMrTex ? 1f : 0.85f);

            if (pbr.TryGetProperty("baseColorTexture", out var bcEl) && bcEl.TryGetProperty("index", out var bcIdx))
            {
                baseColorTex = TryDecodeGltfTexture(bcIdx.GetInt32(), texturesArr, imagesArr, bvs, bin, cache);
            }
            if (hasMrTex && mrEl.TryGetProperty("index", out var mrIdx))
            {
                mrTex = TryDecodeGltfTexture(mrIdx.GetInt32(), texturesArr, imagesArr, bvs, bin, cache);
            }
        }
        else
        {
            metallic = 0f;
            roughness = 0.85f;
        }

        bool isFoliage = IsCuratedFoliageMaterial(name);
        if (isFoliage)
        {
            (lr, lg, lb) = TameValaisFoliageLinearColor(lr, lg, lb, hasEmbeddedAlbedoTexture: baseColorTex is not null);
            metallic = 0f;
            roughness = mrTex is not null ? 0.96f : Math.Clamp(MathF.Max(roughness, 0.92f), 0.90f, 0.96f);
        }

        var mat = new StandardMaterial3D
        {
            ResourceName = name,
            AlbedoColor = new Color(LinearToSrgb(lr), LinearToSrgb(lg), LinearToSrgb(lb), alpha),
            Metallic = metallic,
            Roughness = roughness,
            MetallicSpecular = isFoliage ? 0.04f : 0.5f,
            CullMode = el.TryGetProperty("doubleSided", out var ds) && ds.GetBoolean()
                ? BaseMaterial3D.CullModeEnum.Disabled
                : BaseMaterial3D.CullModeEnum.Back,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
        };

        if (el.TryGetProperty("alphaMode", out var am) && am.ValueKind == JsonValueKind.String)
        {
            string mode = am.GetString() ?? string.Empty;
            if (string.Equals(mode, "MASK", StringComparison.OrdinalIgnoreCase))
            {
                mat.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
                mat.AlphaScissorThreshold = el.TryGetProperty("alphaCutoff", out var ac) ? ac.GetSingle() : 0.5f;
            }
            else if (string.Equals(mode, "BLEND", StringComparison.OrdinalIgnoreCase))
            {
                if (isFoliage)
                {
                    mat.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
                    mat.AlphaScissorThreshold = 0.42f;
                }
                else
                {
                    mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                }
            }
        }

        if (baseColorTex is not null)
        {
            mat.AlbedoTexture = baseColorTex;
        }
        if (mrTex is not null)
        {
            mat.RoughnessTexture = mrTex;
            mat.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Green;
            if (!isFoliage)
            {
                mat.MetallicTexture = mrTex;
                mat.MetallicTextureChannel = BaseMaterial3D.TextureChannel.Blue;
            }
        }
        if (el.TryGetProperty("normalTexture", out var ntEl) && ntEl.TryGetProperty("index", out var ntIdx))
        {
            var normTex = TryDecodeGltfTexture(ntIdx.GetInt32(), texturesArr, imagesArr, bvs, bin, cache);
            if (normTex is not null)
            {
                mat.NormalEnabled = true;
                mat.NormalTexture = normTex;
                if (ntEl.TryGetProperty("scale", out var nsc) && nsc.ValueKind == JsonValueKind.Number)
                {
                    mat.NormalScale = nsc.GetSingle();
                }
            }
        }
        if (el.TryGetProperty("occlusionTexture", out var otEl) && otEl.TryGetProperty("index", out var otIdx))
        {
            var aoTex = TryDecodeGltfTexture(otIdx.GetInt32(), texturesArr, imagesArr, bvs, bin, cache);
            if (aoTex is not null)
            {
                mat.AOEnabled = true;
                mat.AOTexture = aoTex;
                mat.AOTextureChannel = BaseMaterial3D.TextureChannel.Red;
                if (otEl.TryGetProperty("strength", out var aost) && aost.ValueKind == JsonValueKind.Number)
                {
                    mat.AOLightAffect = aost.GetSingle();
                }
            }
        }
        if (el.TryGetProperty("emissiveTexture", out var etEl) && etEl.TryGetProperty("index", out var etIdx))
        {
            var emTex = TryDecodeGltfTexture(etIdx.GetInt32(), texturesArr, imagesArr, bvs, bin, cache);
            if (emTex is not null)
            {
                mat.EmissionEnabled = true;
                mat.EmissionTexture = emTex;
                mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
            }
        }
        if (el.TryGetProperty("emissiveFactor", out var ef) && ef.ValueKind == JsonValueKind.Array && ef.GetArrayLength() >= 3)
        {
            float er = ef[0].GetSingle(), eg = ef[1].GetSingle(), eb = ef[2].GetSingle();
            if (er > 0.001f || eg > 0.001f || eb > 0.001f)
            {
                mat.EmissionEnabled = true;
                mat.Emission = new Color(LinearToSrgb(er), LinearToSrgb(eg), LinearToSrgb(eb));
            }
        }

        return mat;
    }

    private StandardMaterial3D BuildWeatheredMaterial(string name, JsonElement el)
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

        bool isFoliage = IsCuratedFoliageMaterial(name);
        if (isFoliage)
        {
            (lr, lg, lb) = TameValaisFoliageLinearColor(lr, lg, lb, hasEmbeddedAlbedoTexture: false);
            metallic = 0f;
            roughness = 0.92f;
        }

        // Convert glTF linear baseColorFactor to Godot sRGB AlbedoColor (prevents double-linear darkening).
        var albedo = new Color(LinearToSrgb(lr), LinearToSrgb(lg), LinearToSrgb(lb), alpha);
        var mat = new StandardMaterial3D
        {
            ResourceName = name,
            AlbedoColor = albedo,
            Metallic = metallic,
            Roughness = roughness,
            MetallicSpecular = isFoliage ? 0.04f : 0.5f,
            CullMode = BaseMaterial3D.CullModeEnum.Back,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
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

        var pack = _pbrPack;

        // Curated Sion PBR tuning: real PolyHaven maps + deterministic tileable micro-grain PBR sets
        // with local triplanar projection so zero curated street furniture props read as flat plastic.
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
            case "display_dark":
                mat.AlbedoColor = new Color(0.08f, 0.10f, 0.13f, 1f);
                mat.Roughness = 0.18f;
                mat.Metallic = 0.22f;
                mat.MetallicSpecular = 0.75f;
                break;
            case "water_dark":
                mat.AlbedoColor = new Color(0.09f, 0.18f, 0.21f, 1f);
                mat.Roughness = 0.06f;
                mat.Metallic = 0.12f;
                mat.MetallicSpecular = 0.90f;
                if (pack is not null) ApplyMetricPbr(mat, pack.WaterRipples, 1.85f, 0.72f, 0f, useAlbedo: false, useOrmh: false);
                break;
            case "water_arc":
                mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                mat.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled;
                mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
                mat.AlbedoColor = new Color(0.84f, 0.91f, 0.95f, 0.56f);
                mat.Roughness = 0.08f;
                mat.Metallic = 0.04f;
                mat.MetallicSpecular = 0.90f;
                if (pack is not null) ApplyMetricPbr(mat, pack.FountainWaterJet, 1.5f, 0.85f, 0f, useOrmh: false);
                break;
            case "wet_stone_ao":
                mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                mat.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled;
                mat.AlbedoColor = new Color(0.36f, 0.35f, 0.34f, 0.74f);
                mat.Roughness = 0.26f;
                mat.Metallic = 0.02f;
                mat.MetallicSpecular = 0.70f;
                if (pack is not null) ApplyMetricPbr(mat, pack.UrbanPaver, 0.48f, 0.95f, 0f, useOrmh: false);
                break;
            case "terracotta_pot":
            case "terracotta":
                mat.Roughness = 1.0f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.16f;
                if (pack is not null) ApplyMetricPbr(mat, pack.GraniteMedium, 2.2f, 0.85f, 0.55f);
                break;
            case "canvas_white":
                mat.AlbedoColor = new Color(0.88f, 0.85f, 0.79f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.18f;
                if (pack is not null) ApplyMetricPbr(mat, pack.WovenCanvas, 6.0f, 1.05f, 0f);
                break;
            case "frame_light":
                mat.AlbedoColor = new Color(0.80f, 0.78f, 0.74f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.06f;
                mat.MetallicSpecular = 0.36f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 3.6f, 0.46f, 0f);
                break;
            case "reflective_white":
                mat.AlbedoColor = new Color(0.84f, 0.83f, 0.80f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.14f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 4.0f, 0.36f, 0f);
                break;
            case "stone_trim":
                mat.AlbedoColor = new Color(0.76f, 0.73f, 0.67f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.02f;
                mat.MetallicSpecular = 0.32f;
                if (pack is not null) ApplyMetricPbr(mat, pack.GraniteLight, 1.55f, 1.30f, 0.72f);
                break;
            case "concrete_slab":
                mat.AlbedoColor = new Color(0.65f, 0.63f, 0.59f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.02f;
                mat.MetallicSpecular = 0.30f;
                if (pack is not null) ApplyMetricPbr(mat, pack.GraniteMedium, 1.35f, 1.20f, 0.72f);
                break;
            case "plinth_stone":
                mat.AlbedoColor = new Color(0.58f, 0.56f, 0.52f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.02f;
                mat.MetallicSpecular = 0.30f;
                if (pack is not null) ApplyMetricPbr(mat, pack.GraniteMedium, 1.65f, 1.35f, 0.78f);
                break;
            case "planter_body":
                mat.AlbedoColor = new Color(0.46f, 0.45f, 0.44f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.05f;
                mat.MetallicSpecular = 0.34f;
                if (pack is not null) ApplyMetricPbr(mat, pack.GraniteMedium, 1.90f, 1.15f, 0f);
                break;
            case "cobble_apron":
                mat.AlbedoColor = new Color(0.92f, 0.90f, 0.88f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.02f;
                mat.MetallicSpecular = 0.38f;
                if (pack is not null) ApplyMetricPbr(mat, pack.UrbanPaver, 0.46f, 1.20f, 0.75f);
                break;
            case "railing_green_grey":
                mat.AlbedoColor = new Color(0.30f, 0.39f, 0.34f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.56f;
                mat.MetallicSpecular = 0.50f;
                if (pack is not null) ApplyMetricPbr(mat, pack.CastIron, 3.2f, 0.65f, 0f);
                break;
            case "cast_iron":
                mat.AlbedoColor = new Color(0.34f, 0.33f, 0.32f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.76f;
                if (pack is not null) ApplyMetricPbr(mat, pack.CastIron, 3.0f, 1.05f, 0.60f);
                break;
            case "metal_dark":
                mat.AlbedoColor = new Color(0.28f, 0.29f, 0.31f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.72f;
                if (pack is not null) ApplyMetricPbr(mat, pack.CastIron, 3.4f, 0.70f, 0f);
                break;
            case "metal_galv":
                mat.AlbedoColor = new Color(0.76f, 0.78f, 0.80f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.82f;
                if (pack is not null) ApplyMetricPbr(mat, pack.ZincSpangle, 6.0f, 0.42f, 0f);
                break;
            case "lamp_emissive":
            case "lamp_glow":
                // Abandoned daylight Sion lamps stay warm frosted amber without blowing out midday exposure.
                mat.AlbedoColor = new Color(0.86f, 0.80f, 0.66f, 1f);
                mat.Roughness = 0.32f;
                mat.EmissionEnabled = true;
                mat.Emission = new Color(1.0f, 0.84f, 0.58f);
                mat.EmissionEnergyMultiplier = 0.35f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 5.0f, 0.35f, 0f, useAlbedo: false, useOrmh: false);
                break;
            case "bronze_patina":
                mat.AlbedoColor = new Color(0.36f, 0.29f, 0.23f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.80f;
                mat.MetallicSpecular = 0.60f;
                if (pack is not null) ApplyMetricPbr(mat, pack.WeatheredBronze, 2.2f, 0.90f, 0.55f);
                break;
            case "shelter_bronze":
                mat.AlbedoColor = new Color(0.28f, 0.23f, 0.19f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.68f;
                mat.MetallicSpecular = 0.55f;
                if (pack is not null) ApplyMetricPbr(mat, pack.WeatheredBronze, 2.0f, 0.72f, 0f);
                break;
            case "brass_gilt":
            case "brass_nozzle":
                mat.AlbedoColor = new Color(0.88f, 0.74f, 0.44f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.88f;
                if (pack is not null) ApplyMetricPbr(mat, pack.BrushedBrass, 3.8f, 0.55f, 0f);
                break;
            case "timber_warm":
                mat.AlbedoColor = new Color(0.68f, 0.52f, 0.35f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.24f;
                if (pack is not null) ApplyMetricPbr(mat, pack.TimberLarch, 1.40f, 0.72f, 0.45f);
                break;
            case "shelter_cream":
                mat.AlbedoColor = new Color(0.84f, 0.79f, 0.66f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.24f;
                if (pack is not null) ApplyMetricPbr(mat, pack.CrepisPlaster, 0.62f, 0.78f, 0f);
                break;
            case "shelter_roof_sand":
                mat.AlbedoColor = new Color(0.76f, 0.66f, 0.49f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.05f;
                mat.MetallicSpecular = 0.28f;
                if (pack is not null) ApplyMetricPbr(mat, pack.CrepisPlaster, 0.70f, 0.85f, 0f);
                break;
            case "cafe_red":
                mat.AlbedoColor = new Color(0.74f, 0.28f, 0.26f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.14f;
                mat.MetallicSpecular = 0.40f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 4.2f, 0.50f, 0f);
                break;
            case "transit_yellow":
                mat.AlbedoColor = new Color(0.95f, 0.78f, 0.22f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.10f;
                mat.MetallicSpecular = 0.42f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 3.6f, 0.48f, 0f);
                break;
            case "swiss_blue":
            case "swiss_red":
            case "swiss_yellow":
            case "marker_orange":
            case "bin_bag_red":
                mat.Roughness = 1.0f;
                mat.MetallicSpecular = 0.36f;
                if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 4.0f, 0.48f, 0f);
                break;
            case "soil_dark":
                mat.AlbedoColor = new Color(0.36f, 0.30f, 0.24f, 1f);
                mat.Roughness = 1.0f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.18f;
                if (pack is not null) ApplyMetricPbr(mat, pack.OrganicSoil, 3.2f, 1.20f, 0f);
                break;
            case "foliage_deep":
            case "foliage_shrub":
                mat.Roughness = 0.92f;
                mat.Metallic = 0.0f;
                mat.MetallicSpecular = 0.04f;
                if (pack is not null) ApplyMetricPbr(mat, pack.FoliageStipple, 4.5f, 0.95f, 0f, useAlbedo: false, useOrmh: false);
                break;
            default:
                if (isFoliage)
                {
                    mat.Roughness = 0.92f;
                    mat.Metallic = 0.0f;
                    mat.MetallicSpecular = 0.04f;
                    if (pack is not null) ApplyMetricPbr(mat, pack.FoliageStipple, 4.5f, 0.95f, 0f, useAlbedo: false, useOrmh: false);
                }
                else
                {
                    mat.Roughness = 1.0f;
                    if (pack is not null) ApplyMetricPbr(mat, pack.PowderCoat, 3.2f, 0.42f, 0f);
                }
                break;
        }
        return mat;
    }

    private sealed class PropPbrSet
    {
        public required ImageTexture Albedo;
        public required ImageTexture Normal;
        public required ImageTexture Ormh;
    }

    private sealed class PropPbrPack
    {
        public required PropPbrSet UrbanPaver;
        public required PropPbrSet CrepisPlaster;
        public required PropPbrSet GraniteLight;
        public required PropPbrSet GraniteMedium;
        public required PropPbrSet WeatheredBronze;
        public required PropPbrSet BrushedBrass;
        public required PropPbrSet CastIron;
        public required PropPbrSet ZincSpangle;
        public required PropPbrSet TimberLarch;
        public required PropPbrSet WovenCanvas;
        public required PropPbrSet PowderCoat;
        public required PropPbrSet OrganicSoil;
        public required PropPbrSet FoliageStipple;
        public required PropPbrSet LeafSpray;
        public required PropPbrSet PampasPlume;
        public required PropPbrSet WaterRipples;
        public required PropPbrSet FountainWaterJet;
    }

    private static void ApplyMetricPbr(
        StandardMaterial3D mat,
        PropPbrSet set,
        float scale,
        float normalScale,
        float aoLightAffect,
        bool useAlbedo = true,
        bool useOrmh = true)
    {
        // Use the GLBs' own metric TEXCOORD_0 UVs (1/3 the GPU texture fetches of triplanar!).
        mat.Uv1Triplanar = false;
        mat.Uv1Scale = new Godot.Vector3(scale, scale, scale);
        if (useAlbedo)
        {
            mat.AlbedoTexture = set.Albedo;
        }
        mat.NormalEnabled = true;
        mat.NormalTexture = set.Normal;
        mat.NormalScale = normalScale;
        if (useOrmh)
        {
            mat.Roughness = 1.0f;
            mat.RoughnessTexture = set.Ormh;
            mat.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Green;
            if (aoLightAffect > 0.001f)
            {
                mat.AOEnabled = true;
                mat.AOTexture = set.Ormh;
                mat.AOTextureChannel = BaseMaterial3D.TextureChannel.Red;
                mat.AOLightAffect = aoLightAffect;
            }
        }
    }

    private PropPbrPack BuildPropPbrPack()
    {
        var graniteLight = CreateGraniteSet(256, seed: 101, brightMean: 0.90f, speckleAmp: 0.24f, rghMin: 0.72f, rghMax: 0.93f);
        var graniteMed = CreateGraniteSet(256, seed: 202, brightMean: 0.85f, speckleAmp: 0.28f, rghMin: 0.74f, rghMax: 0.95f);

        var urbanPaver = TryLoadMaterialSet("terrain_pbr", "03_urban_paver") ?? graniteMed;
        var crepisPlaster = TryLoadMaterialSet("building_pbr", "00_crepis_plaster") ?? graniteLight;

        return new PropPbrPack
        {
            UrbanPaver = urbanPaver,
            CrepisPlaster = crepisPlaster,
            GraniteLight = graniteLight,
            GraniteMedium = graniteMed,
            WeatheredBronze = CreateWeatheredBronzeSet(256, seed: 303),
            BrushedBrass = CreateBrushedBrassSet(256, seed: 404),
            CastIron = CreateCastIronSet(256, seed: 505),
            ZincSpangle = CreateZincSpangleSet(256, seed: 606),
            TimberLarch = CreateTimberLarchSet(256, seed: 707),
            WovenCanvas = CreateWovenCanvasSet(256, seed: 808),
            PowderCoat = CreatePowderCoatSet(256, seed: 909),
            OrganicSoil = CreateOrganicSoilSet(256, seed: 1010),
            FoliageStipple = CreateFoliageStippleSet(256, seed: 1111),
            LeafSpray = CreateValaisLeafSpraySet(256, seed: 1313),
            PampasPlume = CreateValaisPampasPlumeSet(512, seed: 1419),
            WaterRipples = CreateWaterRipplesSet(256, seed: 1212),
            FountainWaterJet = CreateFountainWaterJetSet(256, seed: 1515)
        };
    }

    private PropPbrSet? TryLoadMaterialSet(string librarySubdir, string slug)
    {
        try
        {
            ClientAssets.EnsureAssetsRootRegistered();
            string rel = Path.Combine("materials", librarySubdir);
            string dir = AssetPathResolver.LocateSubdirectory(
                rel,
                d => File.Exists(Path.Combine(d, $"{slug}_albedo.png")),
                $"containing 'materials/{librarySubdir}/{slug}_albedo.png'");

            var alb = LoadPngImageTexture(Path.Combine(dir, $"{slug}_albedo.png"), generateMipmaps: true);
            var nrm = LoadPngImageTexture(Path.Combine(dir, $"{slug}_normal.png"), generateMipmaps: true);
            var ormh = LoadPngImageTexture(Path.Combine(dir, $"{slug}_ormh.png"), generateMipmaps: true);
            if (alb is null || nrm is null || ormh is null)
            {
                return null;
            }
            return new PropPbrSet { Albedo = alb, Normal = nrm, Ormh = ormh };
        }
        catch (Exception ex)
        {
            GD.PushWarning($"SionCuratedPropsRenderer: fallback for {librarySubdir}/{slug} ({ex.Message}).");
            return null;
        }
    }

    private ImageTexture? LoadPngImageTexture(string path, bool generateMipmaps)
    {
        if (!File.Exists(path)) return null;
        using var img = Image.LoadFromFile(path);
        if (img is null || img.IsEmpty()) return null;
        if (img.GetWidth() > 512 || img.GetHeight() > 512)
        {
            img.Resize(512, 512, Image.Interpolation.Bilinear);
        }
        if (generateMipmaps && !img.HasMipmaps())
        {
            img.GenerateMipmaps();
        }
        var tex = ImageTexture.CreateFromImage(img);
        _ownedTextures.Add(tex);
        return tex;
    }

    private ImageTexture RegisterTextureFromRgba(int size, byte[] rgba, bool generateMipmaps = true)
    {
        using var img = Image.CreateFromData(size, size, false, Image.Format.Rgba8, rgba);
        if (generateMipmaps)
        {
            img.GenerateMipmaps();
        }
        var tex = ImageTexture.CreateFromImage(img);
        _ownedTextures.Add(tex);
        return tex;
    }

    private PropPbrSet BuildSetFromHeight(int size, byte[] albRgba, float[] height, byte[] ormhRgba, float normalStrength)
    {
        var nrmRgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            int ym = (y + size - 1) % size;
            int yp = (y + 1) % size;
            for (int x = 0; x < size; x++)
            {
                int xm = (x + size - 1) % size;
                int xp = (x + 1) % size;
                // Sobel periodic tangent gradient (OpenGL +X right, +Y up)
                float hL = height[y * size + xm] + 0.5f * (height[ym * size + xm] + height[yp * size + xm]);
                float hR = height[y * size + xp] + 0.5f * (height[ym * size + xp] + height[yp * size + xp]);
                float hD = height[yp * size + x] + 0.5f * (height[yp * size + xm] + height[yp * size + xp]);
                float hU = height[ym * size + x] + 0.5f * (height[ym * size + xm] + height[ym * size + xp]);

                float dx = (hL - hR) * normalStrength;
                float dy = (hD - hU) * normalStrength;
                float dz = 1.0f;
                float inv = 1.0f / MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                int idx = (y * size + x) * 4;
                nrmRgba[idx + 0] = ToByte(0.5f + 0.5f * dx * inv);
                nrmRgba[idx + 1] = ToByte(0.5f + 0.5f * dy * inv);
                nrmRgba[idx + 2] = ToByte(0.5f + 0.5f * dz * inv);
                nrmRgba[idx + 3] = 255;
            }
        }
        return new PropPbrSet
        {
            Albedo = RegisterTextureFromRgba(size, albRgba),
            Normal = RegisterTextureFromRgba(size, nrmRgba),
            Ormh = RegisterTextureFromRgba(size, ormhRgba)
        };
    }

    private PropPbrSet CreateGraniteSet(int n, int seed, float brightMean, float speckleAmp, float rghMin, float rghMax)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float macro = TileFbm(u, v, 4, 3, seed);
                float mid = TileFbm(u, v, 16, 3, seed + 17);
                float fine = TileValueNoise(u, v, 64, seed + 53);
                float grit = Hash2(x, y, seed + 97);

                // Bush-hammered Valais granite: dark biotite flecks, pale quartz crystals, chisel pits
                float fleck = grit < 0.16f ? -0.34f : (grit > 0.87f ? 0.18f : 0f);
                float pit = (grit < 0.08f ? -0.22f : 0f) + (mid - 0.5f) * 0.25f + (fine - 0.5f) * 0.30f;
                float hv = Math.Clamp(0.52f + pit + (macro - 0.5f) * 0.16f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(brightMean + (macro - 0.5f) * 0.14f + (mid - 0.5f) * 0.10f + fleck * speckleAmp + (fine - 0.5f) * 0.09f, 0.28f, 1.0f);
                float warm = (macro - 0.5f) * 0.045f + (grit > 0.87f ? 0.015f : 0f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum + warm);
                alb[idx + 1] = ToByte(lum + warm * 0.45f);
                alb[idx + 2] = ToByte(lum - warm * 0.55f);
                alb[idx + 3] = 255;

                float ao = Math.Clamp(0.62f + 0.38f * hv, 0.55f, 1f);
                float rgh = Math.Clamp(Lerp(rghMax, rghMin, hv) + (grit > 0.90f ? -0.10f : 0f), 0.55f, 0.98f);
                ormh[idx + 0] = ToByte(ao);
                ormh[idx + 1] = ToByte(rgh);
                ormh[idx + 2] = ToByte(Lerp(0.24f, 0.46f, hv));
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 2.35f);
    }

    private PropPbrSet CreateWeatheredBronzeSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float dimple = 1f - TileWorley(u, v, 10, seed);
                float patinaMask = TileFbm(u, v, 4, 3, seed + 29);
                float micro = TileValueNoise(u, v, 40, seed + 71);
                float hv = Math.Clamp(0.55f + (dimple - 0.5f) * 0.18f + (micro - 0.5f) * 0.10f, 0f, 1f);
                h[y * n + x] = hv;

                // Subtle dark aged bronze patina settled gently inside hammered dimples (no green speckle grid)
                float oxid = Math.Clamp((1f - hv) * 0.72f * SmoothStep(0.45f, 0.85f, patinaMask), 0f, 0.45f);
                float ridge = SmoothStep(0.54f, 0.88f, hv);

                float r = Lerp(0.66f, 0.90f, ridge) * (1f - oxid * 0.30f) + oxid * 0.32f;
                float g = Lerp(0.58f, 0.79f, ridge) * (1f - oxid * 0.18f) + oxid * 0.40f;
                float b = Lerp(0.48f, 0.65f, ridge) * (1f - oxid * 0.16f) + oxid * 0.34f;
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(r);
                alb[idx + 1] = ToByte(g);
                alb[idx + 2] = ToByte(b);
                alb[idx + 3] = 255;

                float ao = Math.Clamp(0.68f + 0.32f * hv, 0.62f, 1f);
                float rgh = Math.Clamp(Lerp(0.56f, 0.30f, ridge) + oxid * 0.18f + (micro - 0.5f) * 0.06f, 0.24f, 0.78f);
                ormh[idx + 0] = ToByte(ao);
                ormh[idx + 1] = ToByte(rgh);
                ormh[idx + 2] = ToByte(Lerp(0.42f, 0.70f, ridge));
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.45f);
    }

    private PropPbrSet CreateBrushedBrassSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            float rowStreak = Hash2(0, y, seed);
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float tarnish = TileFbm(u, v, 5, 3, seed + 19);
                float fine = TileValueNoise(u, v, 64, seed + 41);
                float brush = 0.6f * rowStreak + 0.4f * TileValueNoise(u * 0.25f, v * 4f, 16, seed + 7);
                float hv = Math.Clamp(0.5f + (brush - 0.5f) * 0.18f + (fine - 0.5f) * 0.06f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.84f + (brush - 0.5f) * 0.12f - tarnish * 0.14f, 0.55f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum);
                alb[idx + 1] = ToByte(lum * 0.96f);
                alb[idx + 2] = ToByte(lum * 0.88f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.86f + 0.14f * hv, 0.8f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.24f + tarnish * 0.22f + (brush - 0.5f) * 0.08f, 0.18f, 0.56f));
                ormh[idx + 2] = ToByte(0.76f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.0f);
    }

    private PropPbrSet CreateCastIronSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float macro = TileFbm(u, v, 6, 3, seed);
                float pits = TileValueNoise(u, v, 40, seed + 31);
                float grain = Hash2(x, y, seed + 61);
                float hv = Math.Clamp(0.54f + (pits - 0.5f) * 0.30f + (grain - 0.5f) * 0.20f + (macro - 0.5f) * 0.14f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.82f + (macro - 0.5f) * 0.18f + (hv - 0.5f) * 0.22f, 0.52f, 1f);
                float rustHint = SmoothStep(0.68f, 0.92f, macro) * (1f - hv) * 0.22f;
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum + rustHint * 0.45f);
                alb[idx + 1] = ToByte(lum + rustHint * 0.10f);
                alb[idx + 2] = ToByte(lum - rustHint * 0.18f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.68f + 0.32f * hv, 0.6f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(Lerp(0.74f, 0.44f, hv) + rustHint * 0.25f, 0.38f, 0.88f));
                ormh[idx + 2] = ToByte(Lerp(0.35f, 0.62f, hv));
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.95f);
    }

    private PropPbrSet CreateZincSpangleSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float cellId = TileWorleyId(u, v, 28, seed);
                float fine = TileValueNoise(u, v, 48, seed + 23);
                float hv = Math.Clamp(0.50f + (cellId - 0.5f) * 0.08f + (fine - 0.5f) * 0.08f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.90f + (cellId - 0.5f) * 0.10f + (fine - 0.5f) * 0.05f, 0.76f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum * 0.98f);
                alb[idx + 1] = ToByte(lum);
                alb[idx + 2] = ToByte(lum * 1.02f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.90f + 0.10f * hv, 0.84f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.38f + (1f - cellId) * 0.14f, 0.30f, 0.58f));
                ormh[idx + 2] = ToByte(0.68f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 0.65f);
    }

    private PropPbrSet CreateTimberLarchSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float warp = TileFbm(u, v, 4, 3, seed) * 0.07f;
                float fiber = MathF.Sin((v * 8f + warp * 5f) * MathF.Tau) * 0.5f + 0.5f;
                float fineGrain = TileValueNoise(u * 2f, v * 0.25f, 32, seed + 43);
                float streak = TileValueNoise(u, v * 0.125f, 48, seed + 89);

                // Subtle calm Swiss larch/oak wood grain (no high-contrast zebra banding)
                float ring = MathF.Pow(fiber, 1.15f);
                float hv = Math.Clamp(0.50f + (ring - 0.5f) * 0.14f + (streak - 0.5f) * 0.16f + (fineGrain - 0.5f) * 0.10f, 0f, 1f);
                h[y * n + x] = hv;

                float r = Math.Clamp(Lerp(0.84f, 0.99f, ring) * Lerp(0.90f, 1.03f, streak), 0.70f, 1f);
                float g = Math.Clamp(Lerp(0.79f, 0.95f, ring) * Lerp(0.89f, 1.02f, streak), 0.64f, 1f);
                float b = Math.Clamp(Lerp(0.72f, 0.89f, ring) * Lerp(0.87f, 1.01f, streak), 0.56f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(r);
                alb[idx + 1] = ToByte(g);
                alb[idx + 2] = ToByte(b);
                alb[idx + 3] = 255;

                float ao = Math.Clamp(0.78f + 0.22f * hv, 0.72f, 1f);
                float rgh = Math.Clamp(Lerp(0.84f, 0.68f, ring) + (fineGrain - 0.5f) * 0.06f, 0.62f, 0.90f);
                ormh[idx + 0] = ToByte(ao);
                ormh[idx + 1] = ToByte(rgh);
                ormh[idx + 2] = ToByte(0.22f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 0.95f);
    }

    private PropPbrSet CreateWovenCanvasSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float threads = 32f;
                float fx = u * threads;
                float fy = v * threads;
                int ix = (int)MathF.Floor(fx);
                int iy = (int)MathF.Floor(fy);
                float tx = fx - ix;
                float ty = fy - iy;
                bool over = ((ix + iy) & 1) == 0;
                float warp = MathF.Sin(tx * MathF.PI);
                float weft = MathF.Sin(ty * MathF.PI);
                float weave = over ? (0.45f + 0.55f * warp) * (0.72f + 0.28f * weft)
                                   : (0.45f + 0.55f * weft) * (0.72f + 0.28f * warp);
                float sunWeather = TileFbm(u, v, 3, 2, seed);
                float hv = Math.Clamp(weave * 0.85f + sunWeather * 0.15f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.84f + (hv - 0.5f) * 0.18f + (sunWeather - 0.5f) * 0.08f, 0.68f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum);
                alb[idx + 1] = ToByte(lum * 0.99f);
                alb[idx + 2] = ToByte(lum * 0.95f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.72f + 0.28f * hv, 0.66f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.90f + (1f - hv) * 0.07f, 0.88f, 0.98f));
                ormh[idx + 2] = ToByte(0.16f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 2.1f);
    }

    private PropPbrSet CreatePowderCoatSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float macro = TileFbm(u, v, 4, 2, seed);
                float peel = TileValueNoise(u, v, 48, seed + 13);
                float grain = Hash2(x, y, seed + 37);
                float hv = Math.Clamp(0.5f + (peel - 0.5f) * 0.22f + (grain - 0.5f) * 0.08f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.93f + (macro - 0.5f) * 0.09f + (peel - 0.5f) * 0.04f, 0.80f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum);
                alb[idx + 1] = ToByte(lum);
                alb[idx + 2] = ToByte(lum);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.88f + 0.12f * hv, 0.84f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.46f + (macro - 0.5f) * 0.22f + (1f - hv) * 0.08f, 0.34f, 0.72f));
                ormh[idx + 2] = ToByte(0.38f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 0.90f);
    }

    private PropPbrSet CreateOrganicSoilSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float clump = TileFbm(u, v, 8, 3, seed);
                float grit = Hash2(x, y, seed + 51);
                float hv = Math.Clamp(clump * 0.72f + grit * 0.28f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.68f + hv * 0.42f, 0.42f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum * 1.02f);
                alb[idx + 1] = ToByte(lum * 0.90f);
                alb[idx + 2] = ToByte(lum * 0.78f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.55f + 0.45f * hv, 0.50f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.91f + (1f - hv) * 0.07f, 0.88f, 0.98f));
                ormh[idx + 2] = ToByte(0.14f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 2.6f);
    }

    private PropPbrSet CreateFoliageStippleSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float leaf = TileWorley(u, v, 18, seed);
                float macro = TileFbm(u, v, 6, 3, seed + 17);
                float hv = Math.Clamp(0.5f + (0.45f - leaf) * 0.75f + (macro - 0.5f) * 0.25f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.72f + hv * 0.42f, 0.50f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum * 0.94f);
                alb[idx + 1] = ToByte(lum * 1.04f);
                alb[idx + 2] = ToByte(lum * 0.86f);
                alb[idx + 3] = 255;

                ormh[idx + 0] = ToByte(Math.Clamp(0.58f + 0.42f * hv, 0.52f, 1f));
                ormh[idx + 1] = ToByte(Math.Clamp(0.74f + (1f - hv) * 0.16f, 0.68f, 0.92f));
                ormh[idx + 2] = ToByte(0.22f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 2.3f);
    }

    private PropPbrSet CreateValaisLeafSpraySet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];

        // Precompute 34 crisp ovate Valais linden/olive leaves radiating from a central twig spray
        const int LeafCount = 34;
        var lx = new float[LeafCount];
        var ly = new float[LeafCount];
        var lRx = new float[LeafCount];
        var lRy = new float[LeafCount];
        var lCos = new float[LeafCount];
        var lSin = new float[LeafCount];
        var lTone = new float[LeafCount];
        var lWarm = new float[LeafCount];

        float golden = 2.39996323f;
        for (int i = 0; i < LeafCount; i++)
        {
            float t = (i + 0.5f) / LeafCount;
            float r = 0.07f + 0.34f * MathF.Sqrt(t);
            float ang = i * golden + (Hash2(i, 3, seed) - 0.5f) * 0.45f;
            lx[i] = 0.50f + MathF.Cos(ang) * r * 1.04f;
            ly[i] = 0.48f + MathF.Sin(ang) * r * 0.96f;
            float leafAng = ang + (Hash2(i, 7, seed) - 0.5f) * 0.85f;
            lCos[i] = MathF.Cos(leafAng);
            lSin[i] = MathF.Sin(leafAng);
            float sz = 0.062f + 0.040f * Hash2(i, 11, seed);
            lRx[i] = sz * 1.18f;
            lRy[i] = sz * 0.64f;
            lTone[i] = 0.68f + 0.40f * Hash2(i, 17, seed);
            lWarm[i] = Hash2(i, 23, seed);
        }

        for (int y = 0; y < n; y++)
        {
            float v = (y + 0.5f) / n;
            for (int x = 0; x < n; x++)
            {
                float u = (x + 0.5f) / n;
                int idx = (y * n + x) * 4;

                float bestAlpha = 0f;
                float bestH = 0.5f;
                // Seed transparent background with neutral leaf chroma so mipmap filtering never bleeds dark halos
                float rCol = 0.76f, gCol = 0.80f, bCol = 0.66f;

                // Fine woody central stem + 3 side twigs
                float stemDist = MathF.Abs(u - 0.50f - MathF.Sin(v * 5.0f) * 0.025f);
                if (v > 0.22f && v < 0.94f && stemDist < 0.013f)
                {
                    bestAlpha = 1f;
                    bestH = 0.42f;
                    rCol = 0.46f; gCol = 0.40f; bCol = 0.33f;
                }

                // Evaluate overlapping ovate leaves (last/outermost wins with depth jitter)
                for (int i = 0; i < LeafCount; i++)
                {
                    float dx = u - lx[i];
                    float dy = v - ly[i];
                    float px = dx * lCos[i] + dy * lSin[i];
                    float py = -dx * lSin[i] + dy * lCos[i];
                    float nx = px / lRx[i];
                    // Pointed ovate taper along leaf length
                    float taper = 1.0f - 0.32f * Math.Clamp(nx, -1f, 1f) * Math.Clamp(nx, -1f, 1f);
                    float ny = py / MathF.Max(1e-4f, lRy[i] * taper);
                    float d2 = nx * nx + ny * ny;
                    if (d2 < 1.0f)
                    {
                        float edge = Math.Clamp((1.0f - d2) * 4.5f, 0f, 1f);
                        float vein = 1.0f - MathF.Min(1f, MathF.Abs(ny) * 3.8f);
                        float leafH = 0.52f + 0.34f * MathF.Sqrt(1.0f - d2) - vein * 0.06f;
                        float tone = lTone[i] * (0.90f + 0.14f * (1.0f - d2)) * (1.0f - vein * 0.05f);
                        // Natural dappled olive / sage / subtle warm-ochre leaf variation
                        float lr = tone * (0.94f + 0.12f * lWarm[i]);
                        float lg = tone * (1.02f - 0.04f * lWarm[i]);
                        float lb = tone * (0.86f - 0.06f * lWarm[i]);
                        if (edge > bestAlpha || leafH > bestH)
                        {
                            bestAlpha = MathF.Max(bestAlpha, edge);
                            bestH = leafH;
                            rCol = lr; gCol = lg; bCol = lb;
                        }
                    }
                }

                h[y * n + x] = bestH;
                alb[idx + 0] = ToByte(Math.Clamp(rCol, 0f, 1f));
                alb[idx + 1] = ToByte(Math.Clamp(gCol, 0f, 1f));
                alb[idx + 2] = ToByte(Math.Clamp(bCol, 0f, 1f));
                alb[idx + 3] = ToByte(Math.Clamp(bestAlpha, 0f, 1f));

                ormh[idx + 0] = ToByte(Math.Clamp(0.65f + 0.35f * bestH, 0.55f, 1f));
                ormh[idx + 1] = ToByte(0.90f);
                ormh[idx + 2] = ToByte(0.10f);
                ormh[idx + 3] = ToByte(bestH);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 2.1f);
    }

    /// <summary>
    /// Procedural alpha-scissored Valais ornamental pampas grass (<c>Cortaderia selloana</c>)
    /// spray texture: warm golden-ochre arching lower culms & fine blades fanning into 5 silky,
    /// feathery golden-cream / silvery-buff seed plumes at the crown.
    /// </summary>
    private PropPbrSet CreateValaisPampasPlumeSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];

        // 5 well-separated, slender feathery panicle plumes with genuine transparent air gaps (never a solid plank!)
        const int PlumeCount = 5;
        float[] pTipU   = { 0.16f, 0.33f, 0.50f, 0.67f, 0.84f };
        float[] pTipV   = { 0.24f, 0.10f, 0.03f, 0.12f, 0.26f };
        float[] pBaseU  = { 0.42f, 0.46f, 0.50f, 0.54f, 0.58f };
        float[] pLen    = { 0.46f, 0.54f, 0.60f, 0.52f, 0.44f };
        float[] pWidth  = { 0.044f, 0.050f, 0.056f, 0.048f, 0.042f };
        float[] pLight  = { 0.86f, 0.94f, 1.00f, 0.93f, 0.84f };

        // 36 ultra-fine, hair-like arching grass blades & culms fanning from bottom center with clear alpha separation
        const int BladeCount = 36;
        var bEndU = new float[BladeCount];
        var bEndV = new float[BladeCount];
        var bStartU = new float[BladeCount];
        var bThick = new float[BladeCount];
        var bTone = new float[BladeCount];
        for (int i = 0; i < BladeCount; i++)
        {
            float t = (i + 0.5f) / BladeCount;
            float spread = (t - 0.5f) * 2.0f; // -1..+1
            bStartU[i] = 0.50f + spread * 0.18f + (Hash2(i, 3, seed) - 0.5f) * 0.04f;
            bEndU[i] = 0.50f + spread * 0.47f + (Hash2(i, 7, seed) - 0.5f) * 0.06f;
            bEndV[i] = 0.22f + MathF.Abs(spread) * 0.38f + Hash2(i, 11, seed) * 0.20f;
            bThick[i] = 0.0022f + 0.0024f * Hash2(i, 17, seed);
            bTone[i] = 0.44f + 0.36f * Hash2(i, 23, seed);
        }

        for (int y = 0; y < n; y++)
        {
            float v = (y + 0.5f) / n; // 0 = feathery tip, 1 = root base
            for (int x = 0; x < n; x++)
            {
                float u = (x + 0.5f) / n;
                int idx = (y * n + x) * 4;

                float alpha = 0f;
                float bestH = 0.5f;
                // Muted warm straw-taupe background color so mipmaps never bleed dark halos
                float rCol = 0.74f, gCol = 0.69f, bCol = 0.58f;

                // 1. Fine shaggy arching lower blades & culms
                for (int i = 0; i < BladeCount; i++)
                {
                    if (v < bEndV[i] - 0.02f) continue;
                    float s = Math.Clamp((1.0f - v) / MathF.Max(0.05f, 1.0f - bEndV[i]), 0f, 1f);
                    float curveU = Lerp(bStartU[i], bEndU[i], MathF.Pow(s, 1.45f));
                    float halfW = bThick[i] * (1.15f - 0.80f * s);
                    float d = MathF.Abs(u - curveU);
                    if (d < halfW)
                    {
                        float cov = Math.Clamp((1.0f - d / halfW) * 2.6f, 0f, 1f);
                        float rootShade = Lerp(0.52f, 1.0f, Math.Clamp(s * 1.35f, 0f, 1f));
                        float tone = bTone[i] * rootShade;
                        float bh = 0.42f + 0.22f * (1.0f - d / halfW);
                        if (cov > alpha)
                        {
                            alpha = cov;
                            bestH = bh;
                            // Neutral dry Valais straw-taupe blades (no orange cast)
                            rCol = tone * 0.90f;
                            gCol = tone * 0.81f;
                            bCol = tone * 0.64f;
                        }
                    }
                }

                // 2. Slender, airy feathery pampas panicle plumes (delicate hair-like wisps)
                float fineNoise = TileValueNoise(u * 3.6f, v * 3.6f, 56, seed + 53);
                float microNoise = TileValueNoise(u * 7.5f, v * 7.5f, 64, seed + 101);
                for (int p = 0; p < PlumeCount; p++)
                {
                    float v0 = pTipV[p];
                    float v1 = v0 + pLen[p];
                    if (v < v0 - 0.03f || v > v1 + 0.03f) continue;

                    float s = Math.Clamp((v - v0) / MathF.Max(0.05f, pLen[p]), 0f, 1f);
                    float spineU = Lerp(pTipU[p], pBaseU[p], MathF.Pow(s, 1.30f));
                    float du = u - spineU;
                    float absDu = MathF.Abs(du);

                    float env = MathF.Sin(MathF.Pow(s, 0.75f) * MathF.PI);
                    float maxHalfW = pWidth[p] * (0.16f + 0.90f * env);
                    if (absDu > maxHalfW * 1.45f) continue;

                    // High-frequency feathery spikelet filaments fanning upward-outward from rachis
                    float barbPhase = (s * 58.0f - absDu * 48.0f) + (p * 4.3f);
                    float barbWave = 0.5f + 0.5f * MathF.Sin(barbPhase * MathF.Tau * 0.38f + fineNoise * 4.0f);
                    float normR = absDu / MathF.Max(0.005f, maxHalfW);

                    // Slender central rachis + lacy translucent feathery wisps (no solid triangle wedges!)
                    float rachis = Math.Clamp(1.0f - normR * 3.2f, 0f, 1f) * 0.85f;
                    float wispMask = Math.Clamp((1.18f - normR) * (0.20f + 0.95f * barbWave) * (0.48f + 0.68f * microNoise), 0f, 1f);
                    float cov = Math.Clamp(MathF.Max(rachis, wispMask), 0f, 1f);

                    if (cov > 0.14f)
                    {
                        float tipBright = Lerp(1.02f, 0.68f, s) * pLight[p];
                        float wispHighlight = Math.Clamp(normR * 0.22f + barbWave * 0.16f, 0f, 0.30f);
                        // Silvery-buff / desaturated warm straw tips
                        float pr = Math.Clamp(tipBright * (0.91f + wispHighlight * 0.22f), 0f, 1f);
                        float pg = Math.Clamp(tipBright * (0.87f + wispHighlight * 0.26f), 0f, 1f);
                        float pb = Math.Clamp(tipBright * (0.79f + wispHighlight * 0.34f), 0f, 1f);
                        float ph = 0.54f + 0.32f * MathF.Max(0f, 1.0f - normR) + 0.10f * barbWave;

                        if (cov > alpha || ph > bestH)
                        {
                            alpha = MathF.Max(alpha, cov);
                            bestH = MathF.Max(bestH, ph);
                            rCol = pr; gCol = pg; bCol = pb;
                        }
                    }
                }

                h[y * n + x] = bestH;
                alb[idx + 0] = ToByte(Math.Clamp(rCol, 0f, 1f));
                alb[idx + 1] = ToByte(Math.Clamp(gCol, 0f, 1f));
                alb[idx + 2] = ToByte(Math.Clamp(bCol, 0f, 1f));
                alb[idx + 3] = ToByte(Math.Clamp(alpha, 0f, 1f));

                ormh[idx + 0] = ToByte(Math.Clamp(0.68f + 0.32f * bestH, 0.60f, 1f));
                ormh[idx + 1] = ToByte(0.91f);
                ormh[idx + 2] = ToByte(0.08f);
                ormh[idx + 3] = ToByte(bestH);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.75f);
    }

    private PropPbrSet CreateWaterRipplesSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                float r1 = MathF.Sin((u * 4f + v * 3f) * MathF.Tau) * 0.25f;
                float r2 = MathF.Cos((u * -3f + v * 5f + 0.3f) * MathF.Tau) * 0.20f;
                float r3 = TileFbm(u, v, 8, 3, seed) - 0.5f;
                h[y * n + x] = Math.Clamp(0.5f + (r1 + r2) * 0.35f + r3 * 0.45f, 0f, 1f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = 255; alb[idx + 1] = 255; alb[idx + 2] = 255; alb[idx + 3] = 255;
                ormh[idx + 0] = 255; ormh[idx + 1] = 18; ormh[idx + 2] = 230; ormh[idx + 3] = ToByte(h[y * n + x]);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.15f);
    }

    private PropPbrSet CreateFountainWaterJetSet(int n, int seed)
    {
        var alb = new byte[n * n * 4];
        var ormh = new byte[n * n * 4];
        var h = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float v = y / (float)n;
            for (int x = 0; x < n; x++)
            {
                float u = x / (float)n;
                // Longitudinal aerated stream filaments + fine broken mist droplets along arc
                float streak = TileValueNoise(u * 4.5f, v * 0.35f, 16, seed);
                float fineSpray = TileValueNoise(u * 6.0f, v * 2.5f, 32, seed + 29);
                float mist = TileFbm(u * 2.0f, v * 2.0f, 8, 3, seed + 67);
                float aerated = SmoothStep(0.32f, 0.78f, streak * 0.55f + fineSpray * 0.30f + mist * 0.15f);
                float alpha = Math.Clamp(0.18f + 0.54f * aerated, 0.14f, 0.78f);
                float hv = Math.Clamp(0.35f + 0.50f * aerated + (fineSpray - 0.5f) * 0.18f, 0f, 1f);
                h[y * n + x] = hv;

                float lum = Math.Clamp(0.76f + 0.24f * aerated, 0.68f, 1.0f);
                int idx = (y * n + x) * 4;
                alb[idx + 0] = ToByte(lum * 0.94f);
                alb[idx + 1] = ToByte(lum * 0.98f);
                alb[idx + 2] = ToByte(lum);
                alb[idx + 3] = ToByte(alpha);

                ormh[idx + 0] = 255;
                ormh[idx + 1] = ToByte(Lerp(0.06f, 0.24f, aerated));
                ormh[idx + 2] = ToByte(0.88f);
                ormh[idx + 3] = ToByte(hv);
            }
        }
        return BuildSetFromHeight(n, alb, h, ormh, normalStrength: 1.55f);
    }

    private ImageTexture CreateGroundContactAoDiscTexture(int n)
    {
        var rgba = new byte[n * n * 4];
        for (int y = 0; y < n; y++)
        {
            float v = (y + 0.5f) / n * 2f - 1f;
            for (int x = 0; x < n; x++)
            {
                float u = (x + 0.5f) / n * 2f - 1f;
                float r = MathF.Sqrt(u * u + v * v);
                float falloff = 1.0f - SmoothStep(0.18f, 0.98f, r);
                float a = Math.Clamp(falloff * falloff * 0.84f, 0f, 0.88f);
                int idx = (y * n + x) * 4;
                rgba[idx + 0] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = ToByte(a);
            }
        }
        return RegisterTextureFromRgba(n, rgba, generateMipmaps: true);
    }

    private static float Hash2(int x, int y, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777215f;
        }
    }

    private static float TileValueNoise(float u, float v, int period, int seed)
    {
        float x = u * period;
        float y = v * period;
        int x0 = ((int)MathF.Floor(x)) % period;
        int y0 = ((int)MathF.Floor(y)) % period;
        if (x0 < 0) x0 += period;
        if (y0 < 0) y0 += period;
        int x1 = (x0 + 1) % period;
        int y1 = (y0 + 1) % period;
        float fx = x - MathF.Floor(x);
        float fy = y - MathF.Floor(y);
        float sx = fx * fx * (3f - 2f * fx);
        float sy = fy * fy * (3f - 2f * fy);
        float a = Hash2(x0, y0, seed);
        float b = Hash2(x1, y0, seed);
        float c = Hash2(x0, y1, seed);
        float d = Hash2(x1, y1, seed);
        return Lerp(Lerp(a, b, sx), Lerp(c, d, sx), sy);
    }

    private static float TileFbm(float u, float v, int basePeriod, int octaves, int seed)
    {
        float sum = 0f, amp = 0.5f, norm = 0f;
        int p = basePeriod;
        for (int i = 0; i < octaves; i++)
        {
            sum += amp * TileValueNoise(u, v, p, seed + i * 31);
            norm += amp;
            amp *= 0.5f;
            p *= 2;
        }
        return norm > 0f ? sum / norm : 0.5f;
    }

    private static float TileWorley(float u, float v, int cells, int seed)
    {
        float x = u * cells;
        float y = v * cells;
        int cx = (int)MathF.Floor(x);
        int cy = (int)MathF.Floor(y);
        float minD = 9f;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = ((cx + dx) % cells + cells) % cells;
                int ny = ((cy + dy) % cells + cells) % cells;
                float px = cx + dx + Hash2(nx, ny, seed);
                float py = cy + dy + Hash2(nx, ny, seed + 17);
                float ddx = px - x;
                float ddy = py - y;
                float d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                if (d < minD) minD = d;
            }
        }
        return Math.Clamp(minD, 0f, 1f);
    }

    private static float TileWorleyId(float u, float v, int cells, int seed)
    {
        float x = u * cells;
        float y = v * cells;
        int cx = (int)MathF.Floor(x);
        int cy = (int)MathF.Floor(y);
        float minD = 9f;
        float bestId = 0.5f;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = ((cx + dx) % cells + cells) % cells;
                int ny = ((cy + dy) % cells + cells) % cells;
                float px = cx + dx + Hash2(nx, ny, seed);
                float py = cy + dy + Hash2(nx, ny, seed + 17);
                float ddx = px - x;
                float ddy = py - y;
                float d = ddx * ddx + ddy * ddy;
                if (d < minD)
                {
                    minD = d;
                    bestId = Hash2(nx, ny, seed + 43);
                }
            }
        }
        return bestId;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);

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
