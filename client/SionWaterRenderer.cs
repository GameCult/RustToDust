using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders Sion's playable-arena alpine waterways (Rhone, La Sionne canal, and hillside bisses)
/// using sparse frustum-culled 8x8 (384m) <see cref="ArrayMesh"/> chunks built once per
/// <see cref="SionMapData.AssetFingerprint"/> and a single shared Forward+ <c>sion_water.gdshader</c>
/// material with Sierra Water-inspired optics, mipmapped procedural surface atlas (wave slopes +
/// multi-octave height + Voronoi bubble-edge distance), receiver-space Jacobian caustics, and
/// 12 analytic wading wake slots driven by <see cref="MatchState.IsContenderWadingInWater"/>.
/// Completely hidden (0 meshes, 0 draw calls) on Desert.
/// </summary>
public partial class SionWaterRenderer : Node3D
{
    public const int MaxWakes = 12;
    public const float MaxRenderDistanceM = 1650f;
    private const int AtlasSize = 256;

    private readonly List<MeshInstance3D> _chunkInstances = new(64);
    private readonly List<Aabb> _chunkBounds = new(64);
    private readonly Vector4[] _wakePosSpeed = new Vector4[MaxWakes];
    private readonly Vector4[] _wakeDirAge = new Vector4[MaxWakes];
    private readonly (int Index, float DistSq)[] _wakeCandidates = new (int, float)[MaxWakes];

    private Shader? _shader;
    private ShaderMaterial? _material;
    private ImageTexture? _surfaceAtlas;
    private AtmosphereSystem? _atmosphere;
    private string? _builtFingerprint;

    public int ChunkCount => _chunkInstances.Count;
    public int TriangleCount { get; private set; }
    public int ActiveWakeCount { get; private set; }
    public string? BuiltFingerprint => _builtFingerprint;
    public ShaderMaterial? WaterMaterial => _material;

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null)
        {
            HideWater();
            return;
        }

        EnsureBuilt(state.SionMap);
        if (_chunkInstances.Count == 0 || _material is null)
        {
            Visible = false;
            return;
        }

        Visible = true;
        UpdateAtmosphereUniforms();
        UpdateChunkVisibility(camPos);
        UpdateWakesFromMatchState(state, camPos);
    }

    public void SyncBackdrop(SionMapData? sionMap, Vector3 camPos)
    {
        if (sionMap is null)
        {
            HideWater();
            return;
        }

        EnsureBuilt(sionMap);
        if (_chunkInstances.Count == 0 || _material is null)
        {
            Visible = false;
            return;
        }

        Visible = true;
        UpdateAtmosphereUniforms();
        UpdateChunkVisibility(camPos);
        if (ActiveWakeCount != 0)
        {
            ActiveWakeCount = 0;
            _material.SetShaderParameter("wake_count", 0);
        }
    }

    public void HideWater()
    {
        Visible = false;
        ActiveWakeCount = 0;
    }

    private void UpdateAtmosphereUniforms()
    {
        if (_material is null)
        {
            return;
        }

        if (_atmosphere is null || !GodotObject.IsInstanceValid(_atmosphere))
        {
            _atmosphere = GetParent()?.GetNodeOrNull<AtmosphereSystem>("AtmosphereSystem");
        }

        if (_atmosphere is not null)
        {
            Vector3 sunDir = _atmosphere.LiveSunDirection;
            if (sunDir.LengthSquared() > 1e-6f)
            {
                sunDir = sunDir.Normalized();
            }
            else
            {
                sunDir = new Vector3(0.41f, 0.59f, 0.69f).Normalized();
            }
            _material.SetShaderParameter("u_sun_dir", sunDir);
            _material.SetShaderParameter("u_sun_color", _atmosphere.LiveSunColor);
            _material.SetShaderParameter("u_sun_energy", _atmosphere.LiveSunEnergy);
            _material.SetShaderParameter("u_haze_color", _atmosphere.LiveHazeColor);
        }
    }

    private void EnsureBuilt(SionMapData sionMap)
    {
        if (string.Equals(_builtFingerprint, sionMap.AssetFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        ClearChunks();
        _builtFingerprint = sionMap.AssetFingerprint;

        IReadOnlyList<SionWaterChunkData> chunks = SionWaterMeshBuilder.Build(sionMap);
        if (chunks.Count == 0)
        {
            return;
        }

        _surfaceAtlas ??= BuildSurfaceAtlas();
        _shader ??= GD.Load<Shader>("res://sion_water.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sion_water.gdshader");
        _material ??= new ShaderMaterial { Shader = _shader };
        _material.SetShaderParameter("u_atlas", _surfaceAtlas);

        int totalTris = 0;
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);

        for (int i = 0; i < chunks.Count; i++)
        {
            SionWaterChunkData chunk = chunks[i];
            int vertCount = chunk.Positions.Length;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var cols = new Color[vertCount];

            for (int v = 0; v < vertCount; v++)
            {
                System.Numerics.Vector3 p = chunk.Positions[v];
                System.Numerics.Vector3 n = chunk.Normals[v];
                System.Numerics.Vector2 uv = chunk.FlowUv[v];
                System.Numerics.Vector4 c = chunk.FlowColor[v];
                verts[v] = new Vector3(p.X, p.Y, p.Z);
                norms[v] = new Vector3(n.X, n.Y, n.Z);
                uvs[v] = new Vector2(uv.X, uv.Y);
                cols[v] = new Color(c.X, c.Y, c.Z, c.W);
            }

            arrays[(int)Mesh.ArrayType.Vertex] = verts;
            arrays[(int)Mesh.ArrayType.Normal] = norms;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Color] = cols;
            arrays[(int)Mesh.ArrayType.Index] = chunk.Indices;

            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            totalTris += chunk.Indices.Length / 3;

            Vector3 bMin = new(chunk.BoundsMin.X - 0.5f, chunk.BoundsMin.Y - 0.5f, chunk.BoundsMin.Z - 0.5f);
            Vector3 bMax = new(chunk.BoundsMax.X + 0.5f, chunk.BoundsMax.Y + 0.5f, chunk.BoundsMax.Z + 0.5f);
            var aabb = new Aabb(bMin, bMax - bMin);
            var mi = new MeshInstance3D
            {
                Name = $"WaterChunk_{chunk.ChunkX}_{chunk.ChunkZ}",
                Mesh = mesh,
                MaterialOverride = _material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                CustomAabb = aabb
            };
            AddChild(mi);
            _chunkInstances.Add(mi);
            _chunkBounds.Add(aabb);
        }

        TriangleCount = totalTris;
        _material.SetShaderParameter("wake_count", 0);
        _material.SetShaderParameter("wake_pos_speed", _wakePosSpeed);
        _material.SetShaderParameter("wake_dir_age", _wakeDirAge);
    }

    /// <summary>
    /// Builds a single periodic 256x256 mipmapped RGBA8 surface atlas once at map load:
    ///   RG = central-difference wave slopes (0.5 neutral)
    ///   B  = multi-octave warped wave height / intensity
    ///   A  = Voronoi cellular bubble-edge distance (d2 - d1) for lacy Alpine foam
    /// Ported from Sierra Water (MIT, Rehan Sheikh &amp; contributors, src/water.js surfaceAtlas).
    /// </summary>
    private static ImageTexture BuildSurfaceAtlas()
    {
        const int n = AtlasSize;
        const int m = n - 1;
        const int size = n * n;

        uint seed = 0x719cada;
        float NextRand()
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            return seed / 4294967296f;
        }

        float[] random = new float[size];
        float[] foamX = new float[256];
        float[] foamY = new float[256];
        for (int i = 0; i < size; i++) random[i] = NextRand();
        for (int i = 0; i < 256; i++) foamX[i] = NextRand();
        for (int i = 0; i < 256; i++) foamY[i] = NextRand();

        float Tile(float x, float y, int cells, int offset)
        {
            x *= cells;
            y *= cells;
            int ix = (int)MathF.Floor(x);
            int iy = (int)MathF.Floor(y);
            int wrap = cells - 1;
            int a = ((ix & wrap) + offset) & m;
            int b = (((ix + 1) & wrap) + offset) & m;
            int c = (iy & wrap) * n;
            int d = ((iy + 1) & wrap) * n;
            float fx = x - ix;
            float fy = y - iy;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            float r0 = random[c + a] * (1f - fx) + random[c + b] * fx;
            float r1 = random[d + a] * (1f - fx) + random[d + b] * fx;
            return r0 * (1f - fy) + r1 * fy;
        }

        float BubbleEdge(float x, float y)
        {
            x *= 16f;
            y *= 16f;
            int ix = (int)MathF.Floor(x);
            int iy = (int)MathF.Floor(y);
            float d1 = 10f;
            float d2 = 10f;
            for (int j = iy - 1; j <= iy + 1; j++)
            {
                int jw = (j & 15) * 16;
                for (int i = ix - 1; i <= ix + 1; i++)
                {
                    int p = (i & 15) + jw;
                    float dx = i + foamX[p] - x;
                    float dy = j + foamY[p] - y;
                    float distSq = dx * dx + dy * dy;
                    if (distSq < d1)
                    {
                        d2 = d1;
                        d1 = distSq;
                    }
                    else if (distSq < d2)
                    {
                        d2 = distSq;
                    }
                }
            }
            return MathF.Sqrt(d2) - MathF.Sqrt(d1);
        }

        static byte PackByte(float v) => (byte)Math.Clamp((int)MathF.Round(255f * v), 0, 255);

        byte[] data = new byte[size * 4];
        float[] height = new float[size];
        for (int i = 0; i < size; i++)
        {
            float u = (i & m) / (float)n;
            float v = (i >> 8) / (float)n;
            float x = u + 0.066f * Tile(u, v, 8, 0) + 0.012f * Tile(u, v, 16, 16);
            float y = v + 0.065f * Tile(u, v, 8, 32) + 0.012f * Tile(u, v, 16, 48);
            float a = Tile(x, y, 4, 60);
            float b = Tile(x, y, 8, 64);
            float c = Tile(x, y, 16, 72);
            float d = Tile(x, y, 32, 88);
            float e = Tile(x, y, 64, 120);
            height[i] = 0.43f * b + 0.33f * c + 0.17f * d + 0.07f * e;
            data[4 * i + 2] = PackByte(a * 0.41f + b * 0.29f + c * 0.19f + d * 0.18f + e * 0.13f - 0.1f);
            data[4 * i + 3] = PackByte(BubbleEdge(x, y) * 1.64f);
        }

        for (int i = 0; i < size; i++)
        {
            int row = i & ~m;
            float dx = height[row + ((i + 1) & m)] - height[row + ((i - 1) & m)];
            float dz = height[(i + n) & (size - 1)] - height[(i - n) & (size - 1)];
            data[4 * i] = PackByte(0.5f - dx * 3.6f);
            data[4 * i + 1] = PackByte(0.5f - dz * 3.6f);
        }

        Image img = Image.CreateFromData(n, n, false, Image.Format.Rgba8, data);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    private void UpdateWakesFromMatchState(MatchState state, Vector3 camPos)
    {
        if (_material is null)
        {
            return;
        }

        int chosen = 0;
        var contenders = state.Contenders;
        for (int i = 0; i < contenders.Count; i++)
        {
            ContenderState c = contenders[i];
            if (!state.IsContenderWadingInWater(c))
            {
                continue;
            }

            float dx = c.X - camPos.X;
            float dz = c.Z - camPos.Z;
            float distSq = dx * dx + dz * dz;
            if (distSq > 220f * 220f)
            {
                continue;
            }
            if (chosen < MaxWakes)
            {
                _wakeCandidates[chosen++] = (i, distSq);
            }
            else
            {
                int worstSlot = 0;
                float worstDistSq = _wakeCandidates[0].DistSq;
                for (int s = 1; s < MaxWakes; s++)
                {
                    if (_wakeCandidates[s].DistSq > worstDistSq)
                    {
                        worstDistSq = _wakeCandidates[s].DistSq;
                        worstSlot = s;
                    }
                }
                if (distSq < worstDistSq)
                {
                    _wakeCandidates[worstSlot] = (i, distSq);
                }
            }
        }

        for (int k = 0; k < chosen; k++)
        {
            ContenderState c = contenders[_wakeCandidates[k].Index];
            float speed = MathF.Max(0.05f, MathF.Abs(c.Speed));
            float dirX = MathF.Sin(c.Yaw);
            float dirZ = MathF.Cos(c.Yaw);
            if (c.Speed < -0.15f)
            {
                dirX = -dirX;
                dirZ = -dirZ;
            }
            float hullRadius = Math.Clamp(MathF.Max(c.Grid.Spec.HalfWidth, c.Grid.Spec.HalfLength) * 0.85f, 1.15f, 3.2f);
            float phase = c.Id * 1.37f;

            _wakePosSpeed[k] = new Vector4(c.X, c.Y, c.Z, speed);
            _wakeDirAge[k] = new Vector4(dirX, dirZ, phase, hullRadius);
        }

        for (int k = chosen; k < MaxWakes; k++)
        {
            _wakePosSpeed[k] = Vector4.Zero;
            _wakeDirAge[k] = Vector4.Zero;
        }

        ActiveWakeCount = chosen;
        _material.SetShaderParameter("wake_count", chosen);
        if (chosen > 0)
        {
            _material.SetShaderParameter("wake_pos_speed", _wakePosSpeed);
            _material.SetShaderParameter("wake_dir_age", _wakeDirAge);
        }
    }

    private void UpdateChunkVisibility(Vector3 camPos)
    {
        Camera3D? cam = GetViewport()?.GetCamera3D();
        Vector2 camFwdXz = Vector2.Zero;
        bool hasCamFwd = false;
        if (cam is not null)
        {
            Vector3 fwd = -cam.GlobalTransform.Basis.Z;
            Vector2 fXz = new(fwd.X, fwd.Z);
            float lenSq = fXz.LengthSquared();
            if (lenSq > 1e-4f)
            {
                camFwdXz = fXz / MathF.Sqrt(lenSq);
                hasCamFwd = true;
            }
        }

        float maxDistSq = MaxRenderDistanceM * MaxRenderDistanceM;
        for (int i = 0; i < _chunkInstances.Count; i++)
        {
            Aabb b = _chunkBounds[i];
            float cx = Math.Clamp(camPos.X, b.Position.X, b.End.X);
            float cz = Math.Clamp(camPos.Z, b.Position.Z, b.End.Z);
            float dx = cx - camPos.X;
            float dz = cz - camPos.Z;
            float distSq = dx * dx + dz * dz;
            bool vis = distSq <= maxDistSq;
            if (vis && hasCamFwd && distSq > 40f * 40f)
            {
                Vector3 center = b.Position + b.Size * 0.5f;
                float r = b.Size.Length() * 0.5f;
                float toCenterX = center.X - camPos.X;
                float toCenterZ = center.Z - camPos.Z;
                float along = toCenterX * camFwdXz.X + toCenterZ * camFwdXz.Y;
                if (along < -r - 20f)
                {
                    vis = false;
                }
            }
            _chunkInstances[i].Visible = vis;
        }
    }

    private void ClearChunks()
    {
        for (int i = 0; i < _chunkInstances.Count; i++)
        {
            MeshInstance3D mi = _chunkInstances[i];
            RemoveChild(mi);
            mi.QueueFree();
        }
        _chunkInstances.Clear();
        _chunkBounds.Clear();
        TriangleCount = 0;
        ActiveWakeCount = 0;
    }
}
