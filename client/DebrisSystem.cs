using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Manages physically detached armor plates and sheared hardpoint gear as tumbling,
/// terrain-bouncing debris pieces submitted directly into <see cref="MultiMeshPartPool"/>
/// (zero per-piece Node3D/MeshInstance3D/StandardMaterial3D allocations).
/// </summary>
public partial class DebrisSystem : Node3D
{
    private const float Gravity = -20f;
    private const float CasingGravity = -18.5f;
    private const float DefaultLifetime = 4.5f;
    private const float FadeDuration = 1.2f;
    private const float EjectaFadeDuration = 0.65f;
    private const int MaxActiveDebris = 256;
    private const int MaxActiveEjecta = 256;

    private enum EjectaKind : byte
    {
        BrassCasing = 0,
        SabotPetal = 1
    }

    private sealed class EjectaPiece
    {
        public EjectaKind Kind;
        public Vector3 Position;
        public Basis Rotation;
        public Vector3 Scale;
        public Vector3 Velocity;
        public Vector3 AngularVelocity;
        public float HeatGlow;
        public float HeatDecayRate;
        public float FloorOffset;
        public float Age;
        public float Lifetime;
        public bool Settled;
    }

    private sealed class DebrisPiece
    {
        public required ArrayMesh Mesh;
        public Vector3 Position;
        public Basis Rotation;
        public Vector3 Scale;
        public Vector3 Velocity;
        public Vector3 AngularVelocity;
        public float RoleIndex;
        public float Scorch;
        public float HeatGlow;
        public float Age;
        public float Lifetime;
        public bool Settled;
    }

    private readonly List<DebrisPiece> _pieces = new();
    private readonly List<EjectaPiece> _ejecta = new();
    private ArrayMesh? _brassCasingMesh;
    private ArrayMesh? _sabotPetalMesh;
    private uint _rngState = 0x9E3779B9u;

    public int ActiveCount => _pieces.Count;
    public int ActiveEjectaCount => _ejecta.Count;

    public bool TryGetPiecePosition(int index, out Vector3 position)
    {
        if (index >= 0 && index < _pieces.Count)
        {
            position = _pieces[index].Position;
            return true;
        }
        position = Vector3.Zero;
        return false;
    }

    public void ClearAll()
    {
        _pieces.Clear();
        _ejecta.Clear();
    }

    public override void _ExitTree()
    {
        _brassCasingMesh?.Dispose();
        _brassCasingMesh = null;
        _sabotPetalMesh?.Dispose();
        _sabotPetalMesh = null;
        base._ExitTree();
    }

    /// <summary>
    /// Ejects a spinning hot brass shell casing from a weapon's breech transform with ground bounce physics.
    /// Batches into a single shared <see cref="MultiMeshPartPool"/> draw call (zero Node3D allocations).
    /// </summary>
    public void EmitBrassCasing(
        Transform3D breechWorld,
        Vector3 ejectDirWorld,
        Vector3 inheritedVelocity,
        float scale = 1.0f,
        float lifetime = 3.2f)
    {
        while (_ejecta.Count >= MaxActiveEjecta)
        {
            _ejecta.RemoveAt(0);
        }

        Vector3 dir = ejectDirWorld.LengthSquared() > 1e-4f ? ejectDirWorld.Normalized() : breechWorld.Basis.X.Normalized();
        float s = Math.Clamp(scale, 0.35f, 3.0f);
        float outSpeed = (3.4f + NextFloat() * 2.2f) * MathF.Sqrt(s);
        float upSpeed = 2.6f + NextFloat() * 1.9f;
        Vector3 spread = new(NextSigned() * 0.65f, NextSigned() * 0.45f, NextSigned() * 0.65f);
        Vector3 vel = inheritedVelocity * 0.85f + dir * outSpeed + Vector3.Up * upSpeed + spread;

        Vector3 spinAxis = breechWorld.Basis.X.LengthSquared() > 1e-4f ? breechWorld.Basis.X.Normalized() : Vector3.Right;
        Vector3 angVel = spinAxis * (18f + NextFloat() * 16f) + new Vector3(NextSigned() * 8f, NextSigned() * 10f, NextSigned() * 8f);

        _ejecta.Add(new EjectaPiece
        {
            Kind = EjectaKind.BrassCasing,
            Position = breechWorld.Origin,
            Rotation = breechWorld.Basis.Orthonormalized(),
            Scale = new Vector3(s, s, s),
            Velocity = vel,
            AngularVelocity = angVel,
            HeatGlow = 0.55f,
            HeatDecayRate = 1.55f,
            FloorOffset = 0.045f * s,
            Age = 0f,
            Lifetime = lifetime > 0.25f ? lifetime : 3.2f,
            Settled = false
        });
    }

    /// <summary>
    /// Ejects a spinning curved steel sabot petal wedge away from a carrier split/launch axis.
    /// Batches into a single shared <see cref="MultiMeshPartPool"/> draw call (zero Node3D allocations).
    /// </summary>
    public void EmitSabotPetal(
        Transform3D carrierWorld,
        Vector3 radialOutWorld,
        Vector3 inheritedVelocity,
        float scale = 1.0f,
        float lifetime = 3.6f)
    {
        while (_ejecta.Count >= MaxActiveEjecta)
        {
            _ejecta.RemoveAt(0);
        }

        Vector3 rad = radialOutWorld.LengthSquared() > 1e-4f ? radialOutWorld.Normalized() : carrierWorld.Basis.X.Normalized();
        float s = Math.Clamp(scale, 0.40f, 3.0f);
        float outSpeed = 4.6f + NextFloat() * 3.4f;
        Vector3 vel = inheritedVelocity * 0.72f + rad * outSpeed + Vector3.Up * (1.2f + NextFloat() * 1.4f);
        Vector3 angVel = new(NextSigned() * 18f, NextSigned() * 14f, NextSigned() * 18f);

        _ejecta.Add(new EjectaPiece
        {
            Kind = EjectaKind.SabotPetal,
            Position = carrierWorld.Origin + rad * (0.12f * s),
            Rotation = carrierWorld.Basis.Orthonormalized(),
            Scale = new Vector3(s, s, s),
            Velocity = vel,
            AngularVelocity = angVel,
            HeatGlow = 0.72f,
            HeatDecayRate = 1.10f,
            FloorOffset = 0.08f * s,
            Age = 0f,
            Lifetime = lifetime > 0.25f ? lifetime : 3.6f,
            Settled = false
        });
    }

    /// <summary>
    /// Registers a detached rigid part or sheared gear mesh at its world transform
    /// and launches it with an outward blast impulse and tumble.
    /// </summary>
    public void SpawnDetachedPart(
        ArrayMesh mesh,
        Transform3D worldXform,
        Vector3 blastOriginWorld,
        Vector3 inheritedVelocity,
        float roleIndex,
        float impulseScale = 1.0f,
        bool applyScorch = true,
        float lifetime = DefaultLifetime)
    {
        if (mesh is null || mesh.GetSurfaceCount() == 0)
        {
            return;
        }

        while (_pieces.Count >= MaxActiveDebris)
        {
            _pieces.RemoveAt(0);
        }

        Vector3 scale = worldXform.Basis.Scale;
        if (!scale.IsFinite() || scale.LengthSquared() < 1e-6f)
        {
            scale = Vector3.One;
        }
        Basis rot = worldXform.Basis.Orthonormalized();

        Vector3 outward = worldXform.Origin - blastOriginWorld;
        outward.Y = 0f;
        if (outward.LengthSquared() < 1e-4f)
        {
            float ang = NextFloat() * MathF.Tau;
            outward = new Vector3(MathF.Cos(ang), 0f, MathF.Sin(ang));
        }
        else
        {
            outward = outward.Normalized();
        }

        float horizSpeed = (4.2f + NextFloat() * 4.8f) * impulseScale;
        float upSpeed = (4.0f + NextFloat() * 4.5f) * impulseScale;
        Vector3 vel = inheritedVelocity * 0.45f + outward * horizSpeed + Vector3.Up * upSpeed;

        Vector3 angVel = new(
            (NextFloat() * 2f - 1f) * 7.5f,
            (NextFloat() * 2f - 1f) * 7.5f,
            (NextFloat() * 2f - 1f) * 7.5f);

        _pieces.Add(new DebrisPiece
        {
            Mesh = mesh,
            Position = worldXform.Origin,
            Rotation = rot,
            Scale = scale,
            Velocity = vel,
            AngularVelocity = angVel,
            RoleIndex = roleIndex,
            Scorch = applyScorch ? 0.85f : 0.15f,
            HeatGlow = applyScorch ? 0.45f : 0f,
            Age = 0f,
            Lifetime = lifetime > 0.2f ? lifetime : DefaultLifetime,
            Settled = false
        });
    }

    public void Step(float dt, TerrainField terrain)
    {
        if (dt <= 0f || !float.IsFinite(dt))
        {
            return;
        }
        float stepDt = Math.Clamp(dt, 0f, 0.05f);

        for (int i = _pieces.Count - 1; i >= 0; i--)
        {
            DebrisPiece p = _pieces[i];
            p.Age += stepDt;
            if (p.Age >= p.Lifetime)
            {
                _pieces.RemoveAt(i);
                continue;
            }

            if (p.HeatGlow > 0f)
            {
                p.HeatGlow = MathF.Max(0f, p.HeatGlow - stepDt * 0.22f);
            }

            if (!p.Settled)
            {
                p.Velocity += new Vector3(0f, Gravity * stepDt, 0f);
                Vector3 pos = p.Position + p.Velocity * stepDt;

                Basis rot = p.Rotation;
                float spinLen = p.AngularVelocity.Length();
                if (spinLen > 1e-4f)
                {
                    rot = (new Basis(p.AngularVelocity / spinLen, spinLen * stepDt) * rot).Orthonormalized();
                }

                float floorY = terrain.SampleHeight(pos.X, pos.Z) + 0.10f;
                if (pos.Y <= floorY)
                {
                    pos.Y = floorY;
                    if (p.Velocity.Y < -1.4f)
                    {
                        p.Velocity = new Vector3(
                            p.Velocity.X * 0.62f,
                            -p.Velocity.Y * 0.32f,
                            p.Velocity.Z * 0.62f);
                        p.AngularVelocity *= 0.55f;
                    }
                    else
                    {
                        p.Velocity = Vector3.Zero;
                        p.AngularVelocity = Vector3.Zero;
                        p.Settled = true;
                    }
                }

                p.Position = pos;
                p.Rotation = rot;
            }
        }

        float petalDrag = MathF.Exp(-stepDt * 1.15f);
        for (int i = _ejecta.Count - 1; i >= 0; i--)
        {
            EjectaPiece e = _ejecta[i];
            e.Age += stepDt;
            if (e.Age >= e.Lifetime)
            {
                _ejecta.RemoveAt(i);
                continue;
            }

            if (e.HeatGlow > 0f)
            {
                e.HeatGlow = MathF.Max(0f, e.HeatGlow * MathF.Exp(-stepDt * e.HeatDecayRate));
            }

            if (!e.Settled)
            {
                if (e.Kind == EjectaKind.SabotPetal)
                {
                    e.Velocity *= petalDrag;
                }
                e.Velocity += new Vector3(0f, CasingGravity * stepDt, 0f);
                Vector3 pos = e.Position + e.Velocity * stepDt;

                Basis rot = e.Rotation;
                float spinLen = e.AngularVelocity.Length();
                if (spinLen > 1e-4f)
                {
                    rot = (new Basis(e.AngularVelocity / spinLen, spinLen * stepDt) * rot).Orthonormalized();
                }

                float floorY = terrain.SampleHeight(pos.X, pos.Z) + e.FloorOffset;
                if (pos.Y <= floorY)
                {
                    pos.Y = floorY;
                    bool isBrass = e.Kind == EjectaKind.BrassCasing;
                    if (e.Velocity.Y < -0.95f)
                    {
                        float restitution = isBrass ? 0.46f : 0.28f;
                        float friction = isBrass ? 0.68f : 0.55f;
                        e.Velocity = new Vector3(
                            e.Velocity.X * friction + NextSigned() * 0.45f,
                            -e.Velocity.Y * restitution,
                            e.Velocity.Z * friction + NextSigned() * 0.45f);
                        e.AngularVelocity = e.AngularVelocity * (isBrass ? 0.66f : 0.52f)
                            + new Vector3(NextSigned() * 4.5f, NextSigned() * 4.5f, NextSigned() * 4.5f);
                    }
                    else
                    {
                        e.Velocity = Vector3.Zero;
                        e.AngularVelocity = Vector3.Zero;
                        e.Settled = true;
                    }
                }

                e.Position = pos;
                e.Rotation = rot;
            }
        }
    }

    public void SubmitToPool(MultiMeshPartPool pool)
    {
        for (int i = 0; i < _pieces.Count; i++)
        {
            DebrisPiece p = _pieces[i];
            float remaining = p.Lifetime - p.Age;
            float alpha = remaining < FadeDuration
                ? Math.Clamp(remaining / FadeDuration, 0.02f, 1f)
                : 1f;
            float sinkY = remaining < FadeDuration ? (1f - alpha) * 0.65f : 0f;
            Vector3 scale = p.Scale * (remaining < FadeDuration ? (0.35f + 0.65f * alpha) : 1f);
            Transform3D xf = new(p.Rotation * Basis.FromScale(scale), p.Position - new Vector3(0f, sinkY, 0f));
            Color custom = new(p.Scorch, p.HeatGlow, p.RoleIndex, alpha);
            pool.Submit(p.Mesh, in xf, in custom, wantsShadow: false);
        }

        if (_ejecta.Count == 0)
        {
            return;
        }

        ArrayMesh brassMesh = _brassCasingMesh ??= BuildBrassCasingMesh();
        ArrayMesh sabotMesh = _sabotPetalMesh ??= BuildSabotPetalMesh();
        for (int i = 0; i < _ejecta.Count; i++)
        {
            EjectaPiece e = _ejecta[i];
            float remaining = e.Lifetime - e.Age;
            float alpha = remaining < EjectaFadeDuration
                ? Math.Clamp(remaining / EjectaFadeDuration, 0.02f, 1f)
                : 1f;
            float sinkY = remaining < EjectaFadeDuration ? (1f - alpha) * 0.14f : 0f;
            Transform3D xf = new(e.Rotation * Basis.FromScale(e.Scale), e.Position - new Vector3(0f, sinkY, 0f));
            float scorch = e.Kind == EjectaKind.BrassCasing ? 0.08f : 0.42f;
            Color custom = new(scorch, e.HeatGlow, 0f, alpha);
            pool.Submit(e.Kind == EjectaKind.BrassCasing ? brassMesh : sabotMesh, in xf, in custom, wantsShadow: false);
        }
    }

    private static ArrayMesh BuildBrassCasingMesh()
    {
        // Closed bottle-necked rimmed autocannon shell casing aligned along +Z (rim at -Z, neck at +Z).
        // Vertex UV/UV2 encode mech_paint.gdshader bare-metal brass (band=2 -> metallic 0.85, roughness 0.24).
        const int Sides = 10;
        ReadOnlySpan<(float Z, float R)> profile =
        [
            (-0.085f, 0.000f),
            (-0.085f, 0.048f), // extractor rim back
            (-0.070f, 0.048f),
            (-0.068f, 0.040f), // groove
            (-0.056f, 0.043f), // body base
            ( 0.036f, 0.039f), // tapered body
            ( 0.062f, 0.027f), // shoulder
            ( 0.085f, 0.026f), // case mouth
            ( 0.085f, 0.000f)
        ];

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var uv = new Vector2(0.84f, 0.58f);       // linear warm brass RG
        var uv2 = new Vector2(0.16f, 4.24f);      // linear brass B, band=2 (4.0) + roughness 0.24
        var vCol = new Color(0.92f, 0.35f, 0.40f, 0.50f);

        for (int s = 0; s < profile.Length - 1; s++)
        {
            var (z0, r0) = profile[s];
            var (z1, r1) = profile[s + 1];
            for (int k = 0; k < Sides; k++)
            {
                float a0 = (k / (float)Sides) * MathF.Tau;
                float a1 = ((k + 1) / (float)Sides) * MathF.Tau;
                float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
                float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

                Vector3 p00 = new(c0 * r0, s0 * r0, z0);
                Vector3 p01 = new(c1 * r0, s1 * r0, z0);
                Vector3 p10 = new(c0 * r1, s0 * r1, z1);
                Vector3 p11 = new(c1 * r1, s1 * r1, z1);

                if (r0 > 1e-4f)
                {
                    AddTri(st, p00, p11, p01, uv, uv2, vCol);
                }
                if (r1 > 1e-4f)
                {
                    AddTri(st, p00, p10, p11, uv, uv2, vCol);
                }
            }
        }
        return st.Commit();
    }

    private static ArrayMesh BuildSabotPetalMesh()
    {
        // Closed curved 110-degree tungsten/steel sabot wedge shell petal aligned along +Z.
        // Vertex UV/UV2 encode mech_paint.gdshader bare-metal steel (band=2 -> metallic 0.85, roughness 0.34).
        const int Segs = 5;
        const float HalfLen = 0.18f;
        const float RIn = 0.085f;
        const float ROut = 0.125f;
        const float HalfArc = 0.96f; // ~110 deg total

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var uv = new Vector2(0.36f, 0.38f);       // linear steel RG
        var uv2 = new Vector2(0.42f, 4.34f);      // linear steel B, band=2 (4.0) + roughness 0.34
        var vCol = new Color(0.85f, 0.55f, 0.65f, 0.50f);

        for (int k = 0; k < Segs; k++)
        {
            float a0 = Mathf.Lerp(-HalfArc, HalfArc, k / (float)Segs);
            float a1 = Mathf.Lerp(-HalfArc, HalfArc, (k + 1) / (float)Segs);
            float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
            float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

            Vector3 o0B = new(c0 * ROut, s0 * ROut, -HalfLen);
            Vector3 o1B = new(c1 * ROut, s1 * ROut, -HalfLen);
            Vector3 o0F = new(c0 * ROut, s0 * ROut,  HalfLen);
            Vector3 o1F = new(c1 * ROut, s1 * ROut,  HalfLen);

            Vector3 i0B = new(c0 * RIn, s0 * RIn, -HalfLen);
            Vector3 i1B = new(c1 * RIn, s1 * RIn, -HalfLen);
            Vector3 i0F = new(c0 * RIn, s0 * RIn,  HalfLen);
            Vector3 i1F = new(c1 * RIn, s1 * RIn,  HalfLen);

            // Outer curved face (CW outward)
            AddQuad(st, o0B, o0F, o1F, o1B, uv, uv2, vCol);
            // Inner curved face (CW outward)
            AddQuad(st, i0B, i1B, i1F, i0F, uv, uv2, vCol);
            // Front cap (+Z, CW outward)
            AddQuad(st, o0F, i0F, i1F, o1F, uv, uv2, vCol);
            // Back cap (-Z, CW outward)
            AddQuad(st, o0B, o1B, i1B, i0B, uv, uv2, vCol);

            if (k == 0)
            {
                AddQuad(st, i0B, i0F, o0F, o0B, uv, uv2, vCol);
            }
            if (k == Segs - 1)
            {
                AddQuad(st, i1B, o1B, o1F, i1F, uv, uv2, vCol);
            }
        }
        return st.Commit();
    }

    private static void AddQuad(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 uv, Vector2 uv2, Color col)
    {
        AddTri(st, a, b, c, uv, uv2, col);
        AddTri(st, a, c, d, uv, uv2, col);
    }

    private static void AddTri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector2 uv, Vector2 uv2, Color col)
    {
        Vector3 n = (c - a).Cross(b - a);
        if (n.LengthSquared() < 1e-10f)
        {
            return;
        }
        n = n.Normalized();
        st.SetNormal(n);
        st.SetUV(uv);
        st.SetUV2(uv2);
        st.SetColor(col);
        st.AddVertex(a);

        st.SetNormal(n);
        st.SetUV(uv);
        st.SetUV2(uv2);
        st.SetColor(col);
        st.AddVertex(b);

        st.SetNormal(n);
        st.SetUV(uv);
        st.SetUV2(uv2);
        st.SetColor(col);
        st.AddVertex(c);
    }

    private float NextSigned() => NextFloat() * 2f - 1f;

    private float NextFloat()
    {
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }
}
