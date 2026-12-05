using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Top-down orthographic SubViewport brush-to-tile PBR + displacement terrain baker.
/// Maintains an 8x8 grid of 192m x 192m terrain tiles covering [-768, +768] in X and Z.
/// Only tiles whose <see cref="TerrainField.TileVersions"/> changed are re-baked.
/// </summary>
public partial class TerrainRenderer : Node3D
{
    private const int ViewportSize = 256;
    private const float InnerTexelSpan = 253.0f; // texel 1 center (1.5) .. texel 254 center (254.5)
    private const float GutterCenterOffset = 1.5f;
    private const float PixelsPerMeter = InnerTexelSpan / TerrainField.TileSize;
    private const float HeightSpan = TerrainField.MaxWorldHeight - TerrainField.MinWorldHeight;
    private const float BaseHeightNorm = (0f - TerrainField.MinWorldHeight) / HeightSpan;

    private static readonly Color HeightClearColor = new(BaseHeightNorm, 0.88f, 0.0f, 1.0f);
    private static readonly Color AlbedoClearColor = new(0.69f, 0.50f, 0.31f, 1.0f);
    private static readonly Vector2[] BrushUv =
    {
        new(0f, 0f),
        new(1f, 0f),
        new(1f, 1f),
        new(0f, 1f)
    };
    private static readonly Vector2[] UnitQuadPoly =
    {
        new(-1f, -1f),
        new(1f, -1f),
        new(1f, 1f),
        new(-1f, 1f)
    };
    private static readonly Vector2[] ClearQuadPoly =
    {
        new(0f, 0f),
        new(ViewportSize, 0f),
        new(ViewportSize, ViewportSize),
        new(0f, ViewportSize)
    };

    private sealed class TileNode
    {
        public SubViewport HeightViewport = null!;
        public Node2D HeightCanvas = null!;
        public readonly List<Polygon2D> HeightQuads = new(64);
        public SubViewport AlbedoViewport = null!;
        public Node2D AlbedoCanvas = null!;
        public readonly List<Polygon2D> AlbedoQuads = new(48);
        public MeshInstance3D SurfaceMesh = null!;
        public int BakedVersion = -1;
    }

    private readonly TileNode[,] _tiles = new TileNode[TerrainField.TileGridCount, TerrainField.TileGridCount];
    private PlaneMesh _nearPlaneMesh = null!;
    private PlaneMesh _farPlaneMesh = null!;
    private ImageTexture _white1x1 = null!;
    private Shader _clearShader = null!;
    private Shader _brushAddShader = null!;
    private Shader _brushSubShader = null!;
    private Shader _brushAlbedoShader = null!;
    private Shader _surfaceShader = null!;
    private ShaderMaterial _heightClearMat = null!;
    private ShaderMaterial _albedoClearMat = null!;
    private readonly Dictionary<(Shader Shader, int Kind, float HeightDelta), ShaderMaterial> _heightBrushMatCache = new();
    private readonly Dictionary<(int Kind, float R, float G, float B, float HeightDelta), ShaderMaterial> _albedoBrushMatCache = new();
    private const int MaxDirtyRebakesPerSync = 2;
    private TerrainField? _lastTerrain;
    private int _rebakeCursor;

    public int BakedTileCount { get; private set; }
    public int DirtyRebakes { get; private set; }
    public static double PerfBakeTileMs;
    public static int PerfBakeTileCalls;

    public override void _Ready()
    {
        var whiteImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        whiteImg.SetPixel(0, 0, Colors.White);
        _white1x1 = ImageTexture.CreateFromImage(whiteImg);

        _nearPlaneMesh = new PlaneMesh
        {
            Size = new Vector2(TerrainField.TileSize, TerrainField.TileSize),
            SubdivideWidth = 64,
            SubdivideDepth = 64
        };
        _farPlaneMesh = new PlaneMesh
        {
            Size = new Vector2(TerrainField.TileSize, TerrainField.TileSize),
            SubdivideWidth = 16,
            SubdivideDepth = 16
        };

        _clearShader = new Shader
        {
            Code = """
                   shader_type canvas_item;
                   render_mode blend_disabled;
                   uniform vec4 clear_vec = vec4(0.0, 0.0, 0.0, 1.0);
                   void fragment() {
                       COLOR = clear_vec;
                   }
                   """
        };
        _brushAddShader = GD.Load<Shader>("res://terrain_brush.gdshader");
        _brushSubShader = GD.Load<Shader>("res://terrain_brush_sub.gdshader");
        _brushAlbedoShader = GD.Load<Shader>("res://terrain_brush_albedo.gdshader");
        _surfaceShader = GD.Load<Shader>("res://terrain_surface.gdshader");

        _heightClearMat = new ShaderMaterial { Shader = _clearShader };
        _heightClearMat.SetShaderParameter("clear_vec", new Vector4(HeightClearColor.R, HeightClearColor.G, HeightClearColor.B, HeightClearColor.A));
        _albedoClearMat = new ShaderMaterial { Shader = _clearShader };
        _albedoClearMat.SetShaderParameter("clear_vec", new Vector4(AlbedoClearColor.R, AlbedoClearColor.G, AlbedoClearColor.B, AlbedoClearColor.A));

        BuildTileGrid();
    }

    public void InvalidateAll()
    {
        for (int tz = 0; tz < TerrainField.TileGridCount; tz++)
        {
            for (int tx = 0; tx < TerrainField.TileGridCount; tx++)
            {
                _tiles[tx, tz].BakedVersion = -1;
            }
        }
        BakedTileCount = 0;
        DirtyRebakes = 0;
        _lastTerrain = null;
    }

    public void Sync(TerrainField terrain)
    {
        if (!ReferenceEquals(_lastTerrain, terrain))
        {
            InvalidateAll();
            _lastTerrain = terrain;
        }

        const int totalTiles = TerrainField.TileGridCount * TerrainField.TileGridCount;

        // 1. Always bake uninitialized tiles and structural/crater dirty tiles immediately
        ulong structuralMask = terrain.StructuralDirtyTileMask;
        for (int tz = 0; tz < TerrainField.TileGridCount; tz++)
        {
            for (int tx = 0; tx < TerrainField.TileGridCount; tx++)
            {
                var tile = _tiles[tx, tz];
                int version = terrain.TileVersions[tx, tz];
                bool isUninitialized = tile.BakedVersion < 0 && tile.BakedVersion != version;
                ulong bit = 1UL << (tz * TerrainField.TileGridCount + tx);
                bool isStructuralDirty = (structuralMask & bit) != 0UL && tile.BakedVersion != version;
                if (isUninitialized || isStructuralDirty)
                {
                    BakeTile(tx, tz, tile, terrain);
                    if (isUninitialized)
                    {
                        BakedTileCount++;
                    }
                    else
                    {
                        DirtyRebakes++;
                    }
                    tile.BakedVersion = version;
                    terrain.ClearStructuralDirtyTile(tx, tz);
                }
            }
        }

        // 2. Budget remaining passive dynamic tile rebakes (tracks/scorch) to <= 2 per Sync in round-robin order
        int rebakedThisSync = 0;
        bool anyRemainingDirty = false;
        int startCursor = _rebakeCursor;
        for (int step = 0; step < totalTiles; step++)
        {
            int idx = (startCursor + step) % totalTiles;
            int tx = idx % TerrainField.TileGridCount;
            int tz = idx / TerrainField.TileGridCount;
            var tile = _tiles[tx, tz];
            int version = terrain.TileVersions[tx, tz];
            if (tile.BakedVersion != version)
            {
                if (rebakedThisSync < MaxDirtyRebakesPerSync)
                {
                    BakeTile(tx, tz, tile, terrain);
                    DirtyRebakes++;
                    tile.BakedVersion = version;
                    rebakedThisSync++;
                    _rebakeCursor = (idx + 1) % totalTiles;
                }
                else
                {
                    anyRemainingDirty = true;
                }
            }
        }

        if (!anyRemainingDirty)
        {
            terrain.ClearDirtyMask();
        }
    }

    public void UpdateTileLod(Vector3 camPos)
    {
        const float nearRadiusSq = 240f * 240f;
        const float shadowRadiusSq = 340f * 340f;
        for (int tz = 0; tz < TerrainField.TileGridCount; tz++)
        {
            for (int tx = 0; tx < TerrainField.TileGridCount; tx++)
            {
                var tile = _tiles[tx, tz];
                if (tile?.SurfaceMesh is null)
                {
                    continue;
                }
                Vector3 pos = tile.SurfaceMesh.Position;
                float dx = pos.X - camPos.X;
                float dz = pos.Z - camPos.Z;
                float d2 = dx * dx + dz * dz;
                PlaneMesh desired = d2 <= nearRadiusSq ? _nearPlaneMesh : _farPlaneMesh;
                if (!ReferenceEquals(tile.SurfaceMesh.Mesh, desired))
                {
                    tile.SurfaceMesh.Mesh = desired;
                }
                var desiredShadow = d2 <= shadowRadiusSq
                    ? GeometryInstance3D.ShadowCastingSetting.On
                    : GeometryInstance3D.ShadowCastingSetting.Off;
                if (tile.SurfaceMesh.CastShadow != desiredShadow)
                {
                    tile.SurfaceMesh.CastShadow = desiredShadow;
                }
            }
        }
    }

    public bool TryGetHeightImageFormat(out Image.Format format)
    {
        format = Image.Format.Max;
        var img = _tiles[0, 0]?.HeightViewport?.GetTexture()?.GetImage();
        if (img is null || img.IsEmpty())
        {
            return false;
        }
        format = img.GetFormat();
        return true;
    }

    public bool TrySampleBakedHeight(float wx, float wz, out float bakedHeight)
    {
        bakedHeight = 0f;
        float cx = Math.Clamp(wx, -TerrainField.HalfExtent, TerrainField.HalfExtent);
        float cz = Math.Clamp(wz, -TerrainField.HalfExtent, TerrainField.HalfExtent);
        TerrainField.WorldToTile(cx, cz, out int tx, out int tz);

        var tile = _tiles[tx, tz];
        var tex = tile?.HeightViewport?.GetTexture();
        var img = tex?.GetImage();
        if (img is null || img.IsEmpty() || img.GetWidth() < ViewportSize || img.GetHeight() < ViewportSize)
        {
            return false;
        }

        float tileMinX = -TerrainField.HalfExtent + tx * TerrainField.TileSize;
        float tileMinZ = -TerrainField.HalfExtent + tz * TerrainField.TileSize;
        float px = GutterCenterOffset + (cx - tileMinX) * PixelsPerMeter;
        float py = GutterCenterOffset + (cz - tileMinZ) * PixelsPerMeter;

        float fx = Math.Clamp(px - 0.5f, 0f, ViewportSize - 1.0001f);
        float fy = Math.Clamp(py - 0.5f, 0f, ViewportSize - 1.0001f);
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(x0 + 1, ViewportSize - 1);
        int y1 = Math.Min(y0 + 1, ViewportSize - 1);
        float txFrac = fx - x0;
        float tyFrac = fy - y0;

        var c00 = img.GetPixel(x0, y0);
        if (c00.A < 0.5f)
        {
            return false;
        }

        var c10 = img.GetPixel(x1, y0);
        var c01 = img.GetPixel(x0, y1);
        var c11 = img.GetPixel(x1, y1);

        float r = (c00.R * (1f - txFrac) + c10.R * txFrac) * (1f - tyFrac) +
                  (c01.R * (1f - txFrac) + c11.R * txFrac) * tyFrac;
        bakedHeight = TerrainField.MinWorldHeight + Math.Clamp(r, 0f, 1f) * HeightSpan;
        return true;
    }

    private void BuildTileGrid()
    {
        for (int tz = 0; tz < TerrainField.TileGridCount; tz++)
        {
            for (int tx = 0; tx < TerrainField.TileGridCount; tx++)
            {
                var tile = new TileNode();

                tile.HeightViewport = CreateOrthoViewport($"Tile_{tx}_{tz}_Height", useHdr: true, out var heightCanvas);
                tile.HeightCanvas = heightCanvas;
                heightCanvas.AddChild(CreateClearQuad(_heightClearMat, _white1x1));
                AddChild(tile.HeightViewport);

                tile.AlbedoViewport = CreateOrthoViewport($"Tile_{tx}_{tz}_Albedo", useHdr: false, out var albedoCanvas);
                tile.AlbedoCanvas = albedoCanvas;
                albedoCanvas.AddChild(CreateClearQuad(_albedoClearMat, _white1x1));
                AddChild(tile.AlbedoViewport);

                var mat = new ShaderMaterial { Shader = _surfaceShader };
                mat.SetShaderParameter("height_tex", tile.HeightViewport.GetTexture());
                mat.SetShaderParameter("albedo_tex", tile.AlbedoViewport.GetTexture());
                mat.SetShaderParameter("height_min", TerrainField.MinWorldHeight);
                mat.SetShaderParameter("height_max", TerrainField.MaxWorldHeight);
                mat.SetShaderParameter("tile_size", TerrainField.TileSize);
                mat.SetShaderParameter("inner_span", InnerTexelSpan);
                mat.SetShaderParameter("tex_size", (float)ViewportSize);
                mat.SetShaderParameter("gutter_offset", GutterCenterOffset);

                float centerX = -TerrainField.HalfExtent + (tx + 0.5f) * TerrainField.TileSize;
                float centerZ = -TerrainField.HalfExtent + (tz + 0.5f) * TerrainField.TileSize;

                tile.SurfaceMesh = new MeshInstance3D
                {
                    Name = $"Tile_{tx}_{tz}_Mesh",
                    Mesh = _nearPlaneMesh,
                    MaterialOverride = mat,
                    Position = new Vector3(centerX, 0f, centerZ),
                    CustomAabb = new Aabb(
                        new Vector3(-TerrainField.TileSize * 0.5f, TerrainField.MinWorldHeight - 2f, -TerrainField.TileSize * 0.5f),
                        new Vector3(TerrainField.TileSize, HeightSpan + 4f, TerrainField.TileSize))
                };
                AddChild(tile.SurfaceMesh);

                _tiles[tx, tz] = tile;
            }
        }
    }

    private static SubViewport CreateOrthoViewport(string name, bool useHdr, out Node2D canvas)
    {
        var vp = new SubViewport
        {
            Name = name,
            Size = new Vector2I(ViewportSize, ViewportSize),
            Disable3D = true,
            UseHdr2D = useHdr,
            TransparentBg = false,
            Snap2DTransformsToPixel = false,
            Snap2DVerticesToPixel = false,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled
        };

        var cam = new Camera2D
        {
            AnchorMode = Camera2D.AnchorModeEnum.FixedTopLeft,
            Position = Vector2.Zero,
            Enabled = true,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ProcessCallback = Camera2D.Camera2DProcessCallback.Physics
        };
        vp.AddChild(cam);

        canvas = new Node2D { Name = "Canvas" };
        vp.AddChild(canvas);
        return vp;
    }

    private void BakeTile(int tx, int tz, TileNode tile, TerrainField terrain)
    {
        long t0 = RustToDust.Ymir.ArenaSession.PerfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        float tileMinX = -TerrainField.HalfExtent + tx * TerrainField.TileSize;
        float tileMinZ = -TerrainField.HalfExtent + tz * TerrainField.TileSize;
        IReadOnlyList<int> indices = terrain.GetTileBrushIndices(tx, tz);
        var brushes = terrain.Brushes;

        int hCount = 0;
        int aCount = 0;

        for (int i = 0; i < indices.Count; i++)
        {
            var b = brushes[indices[i]];
            if (b.RadiusX <= 0.05f || b.RadiusZ <= 0.05f)
            {
                continue;
            }

            float px = GutterCenterOffset + (b.X - tileMinX) * PixelsPerMeter;
            float py = GutterCenterOffset + (b.Z - tileMinZ) * PixelsPerMeter;
            float rxPx = b.RadiusX * PixelsPerMeter;
            float rzPx = b.RadiusZ * PixelsPerMeter;
            int kindInt = (int)b.Kind;

            // 1. Height+Material brush pass(es)
            if (b.Kind == TerrainBrushKind.Crater)
            {
                // Crater uses subtractive pit + additive ejecta rim/scorch
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushSubShader, kindInt, b.HeightDelta), _white1x1);
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushAddShader, kindInt, b.HeightDelta), _white1x1);
            }
            else if (b.Kind == TerrainBrushKind.Track)
            {
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushSubShader, kindInt, b.HeightDelta), _white1x1);
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushAddShader, kindInt, b.HeightDelta), _white1x1);
            }
            else if (b.Kind == TerrainBrushKind.Road || b.HeightDelta < 0f)
            {
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushSubShader, kindInt, b.HeightDelta), _white1x1);
            }
            else
            {
                SetQuad(tile.HeightCanvas, tile.HeightQuads, ref hCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateHeightBrushMat(_brushAddShader, kindInt, b.HeightDelta), _white1x1);
            }

            // 2. Albedo brush pass
            SetQuad(tile.AlbedoCanvas, tile.AlbedoQuads, ref aCount, px, py, rxPx, rzPx, b.RotationRad, GetOrCreateAlbedoBrushMat(kindInt, b.AlbedoR, b.AlbedoG, b.AlbedoB, b.HeightDelta), _white1x1);
        }

        HideUnusedQuads(tile.HeightQuads, hCount);
        HideUnusedQuads(tile.AlbedoQuads, aCount);

        tile.HeightViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        tile.AlbedoViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        if (t0 != 0)
        {
            PerfBakeTileMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            PerfBakeTileCalls++;
        }
    }

    private ShaderMaterial GetOrCreateHeightBrushMat(Shader shader, int kindInt, float heightDelta)
    {
        var key = (shader, kindInt, heightDelta);
        if (!_heightBrushMatCache.TryGetValue(key, out var mat))
        {
            mat = new ShaderMaterial { Shader = shader };
            mat.SetShaderParameter("brush_kind", kindInt);
            mat.SetShaderParameter("height_delta", heightDelta);
            mat.SetShaderParameter("height_span", HeightSpan);
            _heightBrushMatCache[key] = mat;
        }
        return mat;
    }

    private ShaderMaterial GetOrCreateAlbedoBrushMat(int kindInt, float r, float g, float b, float heightDelta)
    {
        var key = (kindInt, r, g, b, heightDelta);
        if (!_albedoBrushMatCache.TryGetValue(key, out var mat))
        {
            mat = new ShaderMaterial { Shader = _brushAlbedoShader };
            mat.SetShaderParameter("brush_kind", kindInt);
            mat.SetShaderParameter("brush_albedo", new Vector3(r, g, b));
            mat.SetShaderParameter("height_delta", heightDelta);
            _albedoBrushMatCache[key] = mat;
        }
        return mat;
    }

    private static Polygon2D CreateClearQuad(ShaderMaterial mat, ImageTexture whiteTex)
    {
        return new Polygon2D
        {
            Polygon = ClearQuadPoly,
            UV = BrushUv,
            Texture = whiteTex,
            Material = mat
        };
    }

    private static void SetQuad(
        Node2D canvas,
        List<Polygon2D> pool,
        ref int index,
        float px, float py,
        float rxPx, float rzPx,
        float rotationRad,
        ShaderMaterial mat,
        ImageTexture whiteTex)
    {
        Polygon2D quad;
        if (index < pool.Count)
        {
            quad = pool[index];
            quad.Position = new Vector2(px, py);
            quad.Rotation = rotationRad;
            quad.Scale = new Vector2(rxPx, rzPx);
            quad.Material = mat;
            if (!quad.Visible)
            {
                quad.Visible = true;
            }
        }
        else
        {
            quad = new Polygon2D
            {
                Position = new Vector2(px, py),
                Rotation = rotationRad,
                Scale = new Vector2(rxPx, rzPx),
                Polygon = UnitQuadPoly,
                UV = BrushUv,
                Texture = whiteTex,
                Material = mat
            };
            pool.Add(quad);
            canvas.AddChild(quad);
        }
        index++;
    }

    private static void HideUnusedQuads(List<Polygon2D> pool, int usedCount)
    {
        for (int i = usedCount; i < pool.Count; i++)
        {
            if (pool[i].Visible)
            {
                pool[i].Visible = false;
            }
        }
    }
}
