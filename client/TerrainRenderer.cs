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

    private sealed class TileNode
    {
        public SubViewport HeightViewport = null!;
        public Node2D HeightCanvas = null!;
        public SubViewport AlbedoViewport = null!;
        public Node2D AlbedoCanvas = null!;
        public MeshInstance3D SurfaceMesh = null!;
        public int BakedVersion = -1;
    }

    private readonly TileNode[,] _tiles = new TileNode[TerrainField.TileGridCount, TerrainField.TileGridCount];
    private ImageTexture _white1x1 = null!;
    private Shader _clearShader = null!;
    private Shader _brushAddShader = null!;
    private Shader _brushSubShader = null!;
    private Shader _brushAlbedoShader = null!;
    private Shader _surfaceShader = null!;
    private TerrainField? _lastTerrain;

    public int BakedTileCount { get; private set; }
    public int DirtyRebakes { get; private set; }

    public override void _Ready()
    {
        var whiteImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        whiteImg.SetPixel(0, 0, Colors.White);
        _white1x1 = ImageTexture.CreateFromImage(whiteImg);

        _clearShader = new Shader
        {
            Code = """
                   shader_type canvas_item;
                   render_mode blend_disabled;
                   uniform vec4 clear_color = vec4(0.0, 0.0, 0.0, 1.0);
                   void fragment() {
                       COLOR = clear_color;
                   }
                   """
        };
        _brushAddShader = GD.Load<Shader>("res://terrain_brush.gdshader");
        _brushSubShader = GD.Load<Shader>("res://terrain_brush_sub.gdshader");
        _brushAlbedoShader = GD.Load<Shader>("res://terrain_brush_albedo.gdshader");
        _surfaceShader = GD.Load<Shader>("res://terrain_surface.gdshader");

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

        for (int tz = 0; tz < TerrainField.TileGridCount; tz++)
        {
            for (int tx = 0; tx < TerrainField.TileGridCount; tx++)
            {
                var tile = _tiles[tx, tz];
                int version = terrain.TileVersions[tx, tz];
                if (tile.BakedVersion != version)
                {
                    BakeTile(tx, tz, tile, terrain);
                    if (tile.BakedVersion < 0)
                    {
                        BakedTileCount++;
                    }
                    else
                    {
                        DirtyRebakes++;
                    }
                    tile.BakedVersion = version;
                }
            }
        }
        terrain.ClearDirtyMask();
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
                AddChild(tile.HeightViewport);

                tile.AlbedoViewport = CreateOrthoViewport($"Tile_{tx}_{tz}_Albedo", useHdr: false, out var albedoCanvas);
                tile.AlbedoCanvas = albedoCanvas;
                AddChild(tile.AlbedoViewport);

                var plane = new PlaneMesh
                {
                    Size = new Vector2(TerrainField.TileSize, TerrainField.TileSize),
                    SubdivideWidth = 64,
                    SubdivideDepth = 64
                };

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
                    Mesh = plane,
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
        ClearCanvasChildren(tile.HeightCanvas);
        ClearCanvasChildren(tile.AlbedoCanvas);

        // Full-tile base clear quads (Polygon2D avoids GUI pixel snapping)
        tile.HeightCanvas.AddChild(CreateClearQuad(HeightClearColor, _clearShader, _white1x1));
        tile.AlbedoCanvas.AddChild(CreateClearQuad(AlbedoClearColor, _clearShader, _white1x1));

        float tileMinX = -TerrainField.HalfExtent + tx * TerrainField.TileSize;
        float tileMinZ = -TerrainField.HalfExtent + tz * TerrainField.TileSize;
        IReadOnlyList<int> indices = terrain.GetTileBrushIndices(tx, tz);
        var brushes = terrain.Brushes;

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
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushSubShader, kindInt, b.HeightDelta, _white1x1));
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushAddShader, kindInt, b.HeightDelta, _white1x1));
            }
            else if (b.Kind == TerrainBrushKind.Track)
            {
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushSubShader, kindInt, b.HeightDelta, _white1x1));
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushAddShader, kindInt, b.HeightDelta, _white1x1));
            }
            else if (b.Kind == TerrainBrushKind.Road || b.HeightDelta < 0f)
            {
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushSubShader, kindInt, b.HeightDelta, _white1x1));
            }
            else
            {
                tile.HeightCanvas.AddChild(CreateBrushQuad(px, py, rxPx, rzPx, b.RotationRad, _brushAddShader, kindInt, b.HeightDelta, _white1x1));
            }

            // 2. Albedo brush pass
            var albedoQuad = CreateOrientedQuad(px, py, rxPx, rzPx, b.RotationRad, _white1x1);
            var albedoMat = new ShaderMaterial { Shader = _brushAlbedoShader };
            albedoMat.SetShaderParameter("brush_kind", kindInt);
            albedoMat.SetShaderParameter("brush_albedo", new Vector3(b.AlbedoR, b.AlbedoG, b.AlbedoB));
            albedoMat.SetShaderParameter("height_delta", b.HeightDelta);
            albedoQuad.Material = albedoMat;
            tile.AlbedoCanvas.AddChild(albedoQuad);
        }

        tile.HeightViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        tile.AlbedoViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
    }

    private static Polygon2D CreateClearQuad(Color color, Shader clearShader, ImageTexture whiteTex)
    {
        var mat = new ShaderMaterial { Shader = clearShader };
        mat.SetShaderParameter("clear_color", color);
        return new Polygon2D
        {
            Polygon = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(ViewportSize, 0f),
                new Vector2(ViewportSize, ViewportSize),
                new Vector2(0f, ViewportSize)
            },
            UV = BrushUv,
            Texture = whiteTex,
            Material = mat
        };
    }

    private static Polygon2D CreateOrientedQuad(
        float px, float py,
        float rxPx, float rzPx,
        float rotationRad,
        ImageTexture whiteTex)
    {
        return new Polygon2D
        {
            Position = new Vector2(px, py),
            Rotation = rotationRad,
            Polygon = new[]
            {
                new Vector2(-rxPx, -rzPx),
                new Vector2(rxPx, -rzPx),
                new Vector2(rxPx, rzPx),
                new Vector2(-rxPx, rzPx)
            },
            UV = BrushUv,
            Texture = whiteTex
        };
    }

    private static Polygon2D CreateBrushQuad(
        float px, float py,
        float rxPx, float rzPx,
        float rotationRad,
        Shader shader,
        int kindInt,
        float heightDelta,
        ImageTexture whiteTex)
    {
        var quad = CreateOrientedQuad(px, py, rxPx, rzPx, rotationRad, whiteTex);
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("brush_kind", kindInt);
        mat.SetShaderParameter("height_delta", heightDelta);
        mat.SetShaderParameter("height_span", HeightSpan);
        quad.Material = mat;
        return quad;
    }

    private static void ClearCanvasChildren(Node2D canvas)
    {
        for (int i = canvas.GetChildCount() - 1; i >= 0; i--)
        {
            var child = canvas.GetChild(i);
            canvas.RemoveChild(child);
            child.QueueFree();
        }
    }
}
