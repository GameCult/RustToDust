using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// World-snapped GPU MultiMesh grass-tuft &amp; alpine scrub ring (Cut 13f-2).
/// Renders ~5.6k 4-blade tufts in 1 draw call around the camera (0..65 m),
/// strictly masked by terrain_surface_mask.png and a baked 1024x1024 building footprint exclusion map.
/// </summary>
public partial class GroundCoverRenderer : Node3D
{
    private const int RingGridSide = 75; // 75 x 75 = 5,625 instances
    private const float GridSpacingMeters = 1.15f;
    private const int ExclTexSize = 1024;

    private MultiMeshInstance3D? _mmi;
    private ShaderMaterial? _material;
    private ImageTexture? _bldgExclTex;
    private ImageTexture? _zeroDemTex;
    private string? _builtForDir;

    public int InstanceCount => RingGridSide * RingGridSide;

    public override void _Ready()
    {
        EnsureResources();
    }

    public void Sync(TerrainRenderer terrain, SionMapData? sionMap, Vector3 camPos)
    {
        EnsureResources();
        if (_mmi is null || _material is null)
        {
            return;
        }

        if (sionMap is null ||
            terrain.SionSurfaceTex is null ||
            terrain.SionMaskTex is null)
        {
            Visible = false;
            return;
        }

        Visible = true;
        EnsureBuildingExclusionMask(sionMap);

        float snapX = MathF.Floor(camPos.X / GridSpacingMeters) * GridSpacingMeters;
        float snapZ = MathF.Floor(camPos.Z / GridSpacingMeters) * GridSpacingMeters;
        _mmi.GlobalPosition = new Vector3(snapX, 0f, snapZ);

        float minY = terrain.MapMinHeight - 4f;
        float spanY = MathF.Max(16f, (terrain.MapMaxHeight - terrain.MapMinHeight) + 8f);
        _mmi.CustomAabb = new Aabb(new Vector3(-72f, minY, -72f), new Vector3(144f, spanY, 144f));

        _material.SetShaderParameter("base_dem_tex", terrain.SionDemTex ?? _zeroDemTex!);
        _material.SetShaderParameter("base_surface_tex", terrain.SionSurfaceTex);
        _material.SetShaderParameter("base_mask_tex", terrain.SionMaskTex);
        if (_bldgExclTex is not null)
        {
            _material.SetShaderParameter("bldg_excl_tex", _bldgExclTex);
        }
        _material.SetShaderParameter("dem_min_y", terrain.SionDemMinY);
        _material.SetShaderParameter("dem_scale_span", terrain.SionDemScaleSpan);
        _material.SetShaderParameter("dem_grid_res", terrain.SionDemGridRes);
        _material.SetShaderParameter("map_size", terrain.MapSizeMeters);

        bool hasDelta = terrain.TryGetTileDeltaHeight(camPos.X, camPos.Z, out Texture deltaTex, out float ox, out float oz, out float tileSize);
        _material.SetShaderParameter("has_delta_tex", hasDelta ? 1f : 0f);
        _material.SetShaderParameter("delta_height_tex", deltaTex);
        _material.SetShaderParameter("tile_origin_x", ox);
        _material.SetShaderParameter("tile_origin_z", oz);
        _material.SetShaderParameter("tile_size", tileSize);
        _material.SetShaderParameter("inner_span", TerrainRenderer.InnerTexelSpan);
        _material.SetShaderParameter("tex_size", (float)TerrainRenderer.DeltaTexSize);
        _material.SetShaderParameter("gutter_center", TerrainRenderer.GutterCenterOffset);
    }

    private void EnsureResources()
    {
        if (_mmi is not null)
        {
            return;
        }

        Shader shader = GD.Load<Shader>("res://ground_cover.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://ground_cover.gdshader");
        _material = new ShaderMaterial { Shader = shader };

        var blankExcl = Image.CreateEmpty(1, 1, false, Image.Format.R8);
        blankExcl.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _bldgExclTex = ImageTexture.CreateFromImage(blankExcl);
        _material.SetShaderParameter("bldg_excl_tex", _bldgExclTex);

        var zeroDem = Image.CreateEmpty(1, 1, false, Image.Format.Rh);
        zeroDem.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _zeroDemTex = ImageTexture.CreateFromImage(zeroDem);

        ArrayMesh tuftMesh = BuildFourBladeTuftMesh();
        int total = RingGridSide * RingGridSide;
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = false,
            Mesh = tuftMesh,
            InstanceCount = total
        };

        int half = RingGridSide / 2;
        int idx = 0;
        for (int iz = 0; iz < RingGridSide; iz++)
        {
            float oz = (iz - half) * GridSpacingMeters;
            for (int ix = 0; ix < RingGridSide; ix++)
            {
                float ox = (ix - half) * GridSpacingMeters;
                mm.SetInstanceTransform(idx++, new Transform3D(Basis.Identity, new Vector3(ox, 0f, oz)));
            }
        }

        _mmi = new MultiMeshInstance3D
        {
            Name = "AlpineGroundCoverRing",
            Multimesh = mm,
            MaterialOverride = _material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        AddChild(_mmi);
    }

    private void EnsureBuildingExclusionMask(SionMapData sionMap)
    {
        if (string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _builtForDir = sionMap.DirectoryPath;

        var catalog = sionMap.CityCatalog;
        if (catalog is null)
        {
            return;
        }

        byte[] maskBytes = new byte[ExclTexSize * ExclTexSize];
        float mapSize = sionMap.Metadata.SizeMeters;
        float halfMap = mapSize * 0.5f;
        float pxPerMeter = ExclTexSize / mapSize;
        const float marginMeters = 1.0f;

        var buildings = catalog.Buildings;
        for (int bi = 0; bi < buildings.Count; bi++)
        {
            var zones = catalog.GetZonesForBuilding(buildings[bi].BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                {
                    continue;
                }
                if (zm.Kind == CgaZoneKind.RoofSegment || zm.Kind == CgaZoneKind.InteriorCore)
                {
                    continue;
                }
                int x0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.X - marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int x1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.X + marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int z0 = Math.Clamp((int)MathF.Floor((zm.BoundsMin.Z - marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                int z1 = Math.Clamp((int)MathF.Ceiling((zm.BoundsMax.Z + marginMeters + halfMap) * pxPerMeter), 0, ExclTexSize - 1);
                for (int pz = z0; pz <= z1; pz++)
                {
                    int rowOff = pz * ExclTexSize;
                    for (int px = x0; px <= x1; px++)
                    {
                        maskBytes[rowOff + px] = 255;
                    }
                }
            }
        }

        var img = Image.CreateFromData(ExclTexSize, ExclTexSize, false, Image.Format.R8, maskBytes);
        _bldgExclTex = ImageTexture.CreateFromImage(img);
        _material?.SetShaderParameter("bldg_excl_tex", _bldgExclTex);
    }

    private static ArrayMesh BuildFourBladeTuftMesh()
    {
        // 8 slender curved grass blades (2 triangles/blade = 16 tris/tuft) spread across a 0.75m clump
        const int bladeCount = 8;
        var pos = new Vector3[bladeCount * 4];
        var norm = new Vector3[bladeCount * 4];
        var col = new Color[bladeCount * 4];
        var idx = new int[bladeCount * 6];

        float[] angles = { 0.00f, 0.79f, 1.57f, 2.36f, 0.39f, 1.18f, 1.96f, 2.75f };
        float[] heights = { 0.52f, 0.38f, 0.60f, 0.44f, 0.55f, 0.36f, 0.48f, 0.42f };
        float[] widths = { 0.055f, 0.048f, 0.058f, 0.050f, 0.052f, 0.045f, 0.054f, 0.048f };
        float[] leans = { 0.18f, -0.15f, 0.21f, -0.17f, 0.16f, -0.14f, 0.19f, -0.16f };
        float[] radOff = { 0.00f, 0.24f, -0.26f, 0.34f, -0.35f, 0.18f, -0.16f, 0.30f };
        float[] tanOff = { 0.00f, -0.20f, 0.22f, 0.26f, -0.25f, 0.34f, -0.32f, -0.12f };

        for (int b = 0; b < bladeCount; b++)
        {
            float a = angles[b];
            float ca = MathF.Cos(a);
            float sa = MathF.Sin(a);
            float hw = widths[b] * 0.5f;
            float h = heights[b];
            float lean = leans[b];

            Vector3 tx = new(ca, 0f, sa);
            Vector3 tz = new(-sa, 0f, ca);
            Vector3 center = new(radOff[b], 0f, tanOff[b]);

            int v0 = b * 4;
            pos[v0 + 0] = center - tx * hw;
            pos[v0 + 1] = center + tx * hw;
            pos[v0 + 2] = center - tx * (hw * 0.45f) + tz * (lean * 0.42f) + new Vector3(0f, h * 0.56f, 0f);
            pos[v0 + 3] = center + tz * lean + new Vector3(0f, h, 0f);

            Vector3 n0 = (Vector3.Up * 0.78f + tz * (lean >= 0f ? 0.42f : -0.42f)).Normalized();
            norm[v0 + 0] = n0;
            norm[v0 + 1] = n0;
            norm[v0 + 2] = n0;
            norm[v0 + 3] = Vector3.Up;

            float phase = b / (float)bladeCount;
            col[v0 + 0] = new Color(0f, phase, 0f, 1f);
            col[v0 + 1] = new Color(0f, phase, 0f, 1f);
            col[v0 + 2] = new Color(0.56f, phase, 0f, 1f);
            col[v0 + 3] = new Color(1f, phase, 0f, 1f);

            int i0 = b * 6;
            idx[i0 + 0] = v0 + 0;
            idx[i0 + 1] = v0 + 1;
            idx[i0 + 2] = v0 + 2;
            idx[i0 + 3] = v0 + 1;
            idx[i0 + 4] = v0 + 3;
            idx[i0 + 5] = v0 + 2;
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = pos;
        arrays[(int)Mesh.ArrayType.Normal] = norm;
        arrays[(int)Mesh.ArrayType.Color] = col;
        arrays[(int)Mesh.ArrayType.Index] = idx;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }
}
