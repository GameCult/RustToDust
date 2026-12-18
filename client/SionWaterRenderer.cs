using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders Sion's playable-arena alpine waterways (Rhone, La Sionne canal, and hillside bisses)
/// using sparse frustum-culled 8x8 (384m) <see cref="ArrayMesh"/> chunks built once per
/// <see cref="SionMapData.AssetFingerprint"/> and a single shared Forward+ <c>sion_water.gdshader</c>
/// material with 12 analytic wading wake slots driven by <see cref="MatchState.IsContenderWadingInWater"/>.
/// Completely hidden (0 meshes, 0 draw calls) on Desert.
/// </summary>
public partial class SionWaterRenderer : Node3D
{
    public const int MaxWakes = 12;
    public const float MaxRenderDistanceM = 1650f;

    private readonly List<MeshInstance3D> _chunkInstances = new(64);
    private readonly List<Aabb> _chunkBounds = new(64);
    private readonly Vector4[] _wakePosSpeed = new Vector4[MaxWakes];
    private readonly Vector4[] _wakeDirAge = new Vector4[MaxWakes];
    private readonly (int Index, float DistSq)[] _wakeCandidates = new (int, float)[MaxWakes];

    private Shader? _shader;
    private ShaderMaterial? _material;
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

        _shader ??= GD.Load<Shader>("res://sion_water.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sion_water.gdshader");
        _material ??= new ShaderMaterial { Shader = _shader };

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
