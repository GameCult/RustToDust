using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Streams 16x16 curbed Swiss street, plaza, SBB rail, and Stade pitch marking tiles
/// from <c>streets_sion.rstr</c> (&lt;= 900m render distance, 1 MeshInstance3D per visible tile,
/// <c>cull_back</c>), binding <see cref="TerrainRenderer"/>'s per-tile delta textures so
/// combat craters deform and scorch urban pavement cleanly.
/// </summary>
public partial class StreetRenderer : Node3D
{
    public const float RenderDistanceM = 460f;
    private const float FrustumCullMinDistSq = 130f * 130f;
    private const float FrustumRearConeCosSq = 0.22f * 0.22f;

    private sealed class StreetTileEntry
    {
        public int Tx;
        public int Tz;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public MeshInstance3D Instance = null!;
        public ShaderMaterial Material = null!;
        public ArrayMesh? Mesh;
        public Texture2D? BoundDeltaHeight;
        public Texture2D? BoundDeltaAlbedo;
        public bool UniformsInitialized;
    }

    private readonly List<StreetTileEntry> _tiles = new(240);
    private readonly Godot.Collections.Array _reusableArrays = CreateSurfaceTemplate();
    private Shader? _shader;
    private TerrainPbrAssets? _pbrAssets;
    private string? _builtForDir;
    private Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
    private Vector2 _lastCamFwdXz = new(0f, 1f);
    private bool _lastCamConeActive;
    private int _lastSyncedDirtyRebakes = -1;

    public bool IsBuilt { get; private set; }
    public bool HasStreetPbr => _pbrAssets is not null && !_pbrAssets.IsFallback;
    public int StreetTileCount => _tiles.Count;
    public int ActiveTileCount { get; private set; }

    private static Godot.Collections.Array CreateSurfaceTemplate()
    {
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        return arr;
    }

    public void Sync(MatchState state, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, terrainRenderer, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (sionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, terrainRenderer, camPos);
    }

    private void SyncInternal(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        _shader ??= GD.Load<Shader>("res://urban_street.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://urban_street.gdshader");
        _pbrAssets ??= TerrainPbrLibrary.LoadOrFallback();

        Visible = true;
        if (!IsBuilt || !string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            BuildTileEntries(sionMap);
            _lastCamPos = new Vector3(float.NaN, float.NaN, float.NaN);
            _lastSyncedDirtyRebakes = -1;
        }

        const float cullSq = RenderDistanceM * RenderDistanceM;
        Vector2 camFwdXz = new(0f, 1f);
        bool useCamCone = false;
        var cam = GetViewport()?.GetCamera3D();
        if (cam is not null)
        {
            Vector3 fwd = -cam.GlobalTransform.Basis.Z;
            if (MathF.Abs(fwd.Y) <= 0.50f)
            {
                float lenSq = fwd.X * fwd.X + fwd.Z * fwd.Z;
                if (lenSq > 1e-4f)
                {
                    float inv = 1f / MathF.Sqrt(lenSq);
                    camFwdXz = new Vector2(fwd.X * inv, fwd.Z * inv);
                    useCamCone = true;
                }
            }
        }

        int dirtyRebakes = terrainRenderer.DirtyRebakes + terrainRenderer.BakedTileCount;
        bool moved = !_lastCamPos.IsFinite() || _lastCamPos.DistanceSquaredTo(camPos) >= 1.0f;
        bool coneChanged = useCamCone != _lastCamConeActive;
        bool turned = useCamCone && (_lastCamFwdXz.X * camFwdXz.X + _lastCamFwdXz.Y * camFwdXz.Y) < 0.9994f;
        if (!moved && !coneChanged && !turned && dirtyRebakes == _lastSyncedDirtyRebakes)
        {
            return;
        }
        _lastCamPos = camPos;
        _lastCamConeActive = useCamCone;
        _lastCamFwdXz = camFwdXz;
        _lastSyncedDirtyRebakes = dirtyRebakes;

        int active = 0;
        const float halfTile = SionStreetCatalog.TileSizeMeters * 0.5f;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            float d2 = DistanceSqXzToTile(camPos.X, camPos.Z, t.Tx, t.Tz);
            bool culled = d2 > cullSq;
            if (!culled && useCamCone && d2 > FrustumCullMinDistSq)
            {
                float cx = -SionStreetCatalog.ArenaHalfExtent + t.Tx * SionStreetCatalog.TileSizeMeters + halfTile;
                float cz = -SionStreetCatalog.ArenaHalfExtent + t.Tz * SionStreetCatalog.TileSizeMeters + halfTile;
                float dx = cx - camPos.X;
                float dz = cz - camPos.Z;
                float cDistSq = dx * dx + dz * dz;
                float dot = dx * camFwdXz.X + dz * camFwdXz.Y;
                if (dot < 0f && dot * dot > cDistSq * FrustumRearConeCosSq)
                {
                    culled = true;
                }
            }
            if (culled)
            {
                if (t.Instance.Visible)
                {
                    t.Instance.Visible = false;
                }
                continue;
            }

            if (t.Mesh is null)
            {
                if (!sionMap.Streets.TryGetTile(t.Tx, t.Tz, out var unpacked) || unpacked is null)
                {
                    t.Instance.Visible = false;
                    continue;
                }
                t.Mesh = BuildArrayMesh(unpacked);
                t.BoundsMin = new Vector3(unpacked.BoundsMin.X, unpacked.BoundsMin.Y, unpacked.BoundsMin.Z);
                t.BoundsMax = new Vector3(unpacked.BoundsMax.X, unpacked.BoundsMax.Y, unpacked.BoundsMax.Z);
                t.Instance.Mesh = t.Mesh;
                t.Instance.CustomAabb = new Aabb(
                    t.BoundsMin - new Vector3(0.5f, 4.0f, 0.5f),
                    (t.BoundsMax - t.BoundsMin) + new Vector3(1.0f, 8.0f, 1.0f));
            }

            terrainRenderer.TryGetTileDeltaTextures(
                t.Tx, t.Tz,
                out Texture2D dhTex, out Texture2D daTex,
                out float ox, out float oz, out float tileSize);

            if (!t.UniformsInitialized)
            {
                t.Material.SetShaderParameter("tile_origin_x", ox);
                t.Material.SetShaderParameter("tile_origin_z", oz);
                t.Material.SetShaderParameter("tile_size", tileSize);
                t.Material.SetShaderParameter("inner_span", TerrainRenderer.InnerTexelSpan);
                t.Material.SetShaderParameter("tex_size", (float)TerrainRenderer.DeltaTexSize);
                t.Material.SetShaderParameter("gutter_center", TerrainRenderer.GutterCenterOffset);
                t.UniformsInitialized = true;
            }

            if (!ReferenceEquals(t.BoundDeltaHeight, dhTex))
            {
                t.Material.SetShaderParameter("delta_height_tex", dhTex);
                t.BoundDeltaHeight = dhTex;
            }
            if (!ReferenceEquals(t.BoundDeltaAlbedo, daTex))
            {
                t.Material.SetShaderParameter("delta_albedo_tex", daTex);
                t.BoundDeltaAlbedo = daTex;
            }

            if (!t.Instance.Visible)
            {
                t.Instance.Visible = true;
            }
            active++;
        }

        ActiveTileCount = active;
    }

    private void BuildTileEntries(SionMapData sionMap)
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (IsInstanceValid(_tiles[i].Instance))
            {
                _tiles[i].Instance.QueueFree();
            }
        }
        _tiles.Clear();

        var streets = sionMap.Streets;
        for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
            {
                if (!streets.HasTile(tx, tz))
                {
                    continue;
                }
                var mat = new ShaderMaterial { Shader = _shader };
                ApplyTerrainPbrParams(mat);
                var mi = new MeshInstance3D
                {
                    Name = $"StreetTile_{tx}_{tz}",
                    MaterialOverride = mat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    Visible = false
                };
                AddChild(mi);
                _tiles.Add(new StreetTileEntry
                {
                    Tx = tx,
                    Tz = tz,
                    Instance = mi,
                    Material = mat
                });
            }
        }

        _builtForDir = sionMap.DirectoryPath;
        IsBuilt = true;
    }

    private void ApplyTerrainPbrParams(ShaderMaterial mat)
    {
        if (_pbrAssets is null)
        {
            mat.SetShaderParameter("has_pbr_array", 0f);
            return;
        }
        mat.SetShaderParameter("pbr_albedo_tex", _pbrAssets.AlbedoArray);
        mat.SetShaderParameter("pbr_normal_tex", _pbrAssets.NormalArray);
        mat.SetShaderParameter("pbr_ormh_tex", _pbrAssets.OrmhArray);
        mat.SetShaderParameter("pbr_layer_means", _pbrAssets.LayerMeanLinearRgb);
        mat.SetShaderParameter("pbr_layer_scales", _pbrAssets.LayerWorldScales);
        mat.SetShaderParameter("has_pbr_array", 1f);
    }

    private ArrayMesh BuildArrayMesh(UnpackedStreetTile tile)
    {
        int n = tile.Positions.Length;
        var verts = new Vector3[n];
        var norms = new Vector3[n];
        var uvs = new Vector2[n];
        var cols = new Color[n];

        for (int i = 0; i < n; i++)
        {
            var p = tile.Positions[i];
            var nr = tile.Normals[i];
            var uv = tile.Uvs[i];
            var c = tile.ColorsRgba[i];
            verts[i] = new Vector3(p.X, p.Y, p.Z);
            norms[i] = new Vector3(nr.X, nr.Y, nr.Z);
            uvs[i] = new Vector2(uv.X, uv.Y);
            cols[i] = new Color(c.X, c.Y, c.Z, c.W);
        }

        _reusableArrays[(int)Mesh.ArrayType.Vertex] = verts;
        _reusableArrays[(int)Mesh.ArrayType.Normal] = norms;
        _reusableArrays[(int)Mesh.ArrayType.TexUV] = uvs;
        _reusableArrays[(int)Mesh.ArrayType.Color] = cols;
        _reusableArrays[(int)Mesh.ArrayType.Index] = tile.CwRenderIndices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableArrays);
        return mesh;
    }

    private static float DistanceSqXzToTile(float x, float z, int tx, int tz)
    {
        float minX = -SionStreetCatalog.ArenaHalfExtent + tx * SionStreetCatalog.TileSizeMeters;
        float maxX = minX + SionStreetCatalog.TileSizeMeters;
        float minZ = -SionStreetCatalog.ArenaHalfExtent + tz * SionStreetCatalog.TileSizeMeters;
        float maxZ = minZ + SionStreetCatalog.TileSizeMeters;
        float dx = x < minX ? minX - x : (x > maxX ? x - maxX : 0f);
        float dz = z < minZ ? minZ - z : (z > maxZ ? z - maxZ : 0f);
        return dx * dx + dz * dz;
    }
}
