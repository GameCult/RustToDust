using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Procedural Forward+ renderer for Desert Recon Outpost compounds.
/// Consumes <see cref="MatchState.DesertOutpostPieces"/> (single authority shared with Ymir physics)
/// and emits strict Godot 4 CW outward-wound meshes shaded by <c>res://desert_outpost.gdshader</c>.
/// </summary>
public partial class DesertOutpostRenderer : Node3D
{
    private ShaderMaterial? _material;
    private TerrainPbrAssets? _pbrAssets;
    private MatchState? _builtForState;
    private int _compoundMeshCount;

    public int CompoundMeshCount => _compoundMeshCount;

    public void Rebuild(MatchState state)
    {
        if (ReferenceEquals(_builtForState, state))
        {
            return;
        }
        _builtForState = state;
        ClearChildren();

        if (state.MapKind != ArenaMapKind.Desert || state.DesertOutpostPieces.Count == 0)
        {
            Visible = false;
            return;
        }

        Visible = true;
        EnsureMaterial();

        var byOutpost = new Dictionary<int, List<DesertOutpostPiece>>();
        for (int i = 0; i < state.DesertOutpostPieces.Count; i++)
        {
            var piece = state.DesertOutpostPieces[i];
            if (!byOutpost.TryGetValue(piece.OutpostIndex, out var list))
            {
                list = new List<DesertOutpostPiece>(12);
                byOutpost[piece.OutpostIndex] = list;
            }
            list.Add(piece);
        }

        var builder = new OutpostMeshBuilder();
        foreach (var kvp in byOutpost)
        {
            builder.Clear();
            var pieces = kvp.Value;
            float compoundFloorY = float.MaxValue;
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].EmitsCoverBox)
                {
                    compoundFloorY = MathF.Min(compoundFloorY, pieces[i].Y - pieces[i].HalfY);
                }
            }
            if (compoundFloorY > 1e8f)
            {
                compoundFloorY = 0f;
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                AppendPiece(builder, pieces[i], compoundFloorY);
            }

            ArrayMesh? mesh = builder.Commit();
            if (mesh is null)
            {
                continue;
            }

            var mi = new MeshInstance3D
            {
                Name = $"DesertOutpost_{kvp.Key}",
                Mesh = mesh,
                MaterialOverride = _material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            AddChild(mi);
            _compoundMeshCount++;
        }
    }

    public void Clear()
    {
        _builtForState = null;
        ClearChildren();
        Visible = false;
    }

    private void ClearChildren()
    {
        _compoundMeshCount = 0;
        for (int i = GetChildCount() - 1; i >= 0; i--)
        {
            var child = GetChild(i);
            RemoveChild(child);
            child.QueueFree();
        }
    }

    private void EnsureMaterial()
    {
        if (_material is not null)
        {
            return;
        }

        Shader shader = GD.Load<Shader>("res://desert_outpost.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://desert_outpost.gdshader");
        _material = new ShaderMaterial { Shader = shader };

        _pbrAssets ??= TerrainPbrLibrary.LoadOrFallback();
        if (_pbrAssets is not null)
        {
            _material.SetShaderParameter("pbr_albedo_tex", _pbrAssets.AlbedoArray);
            _material.SetShaderParameter("pbr_normal_tex", _pbrAssets.NormalArray);
            _material.SetShaderParameter("pbr_ormh_tex", _pbrAssets.OrmhArray);
            _material.SetShaderParameter("pbr_layer_scales", _pbrAssets.LayerWorldScales);
            _material.SetShaderParameter("has_pbr_array", _pbrAssets.IsFallback ? 0.0f : 1.0f);
        }
    }

    private static void AppendPiece(OutpostMeshBuilder mb, DesertOutpostPiece p, float compoundFloorY)
    {
        int qTurns = ((int)MathF.Round(p.RotationRad / (MathF.PI * 0.5f)) % 4 + 4) % 4;
        bool swapAxes = (qTurns & 1) != 0;
        float hx = swapAxes ? p.HalfZ : p.HalfX;
        float hz = swapAxes ? p.HalfX : p.HalfZ;
        float h = p.HalfY * 2f;
        float baseY = p.Y - p.HalfY;

        float cosR = MathF.Cos(p.RotationRad);
        float sinR = MathF.Sin(p.RotationRad);
        mb.BeginTransform(p.X, baseY, p.Z, cosR, sinR, compoundFloorY);

        switch (p.Kind)
        {
            case OutpostPieceKind.CommsBunker:
                BuildCommsBunker(mb, hx, h, hz);
                break;
            case OutpostPieceKind.RadarMast:
                BuildRadarMast(mb, hx, h, hz);
                break;
            case OutpostPieceKind.BlastWall:
                BuildBlastWall(mb, hx, h, hz);
                break;
            case OutpostPieceKind.HescoBastion:
                BuildHescoBastion(mb, hx, h, hz);
                break;
            case OutpostPieceKind.SolarGeneratorShed:
                BuildSolarGeneratorShed(mb, hx, h, hz);
                break;
            case OutpostPieceKind.SupplyContainer:
                BuildSupplyContainer(mb, hx, h, hz, p.VariantSeed);
                break;
            case OutpostPieceKind.VehicleBarricade:
                BuildVehicleBarricade(mb, hx, h, hz);
                break;
        }

        mb.EndTransform();
    }

    private static void BuildCommsBunker(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatConcrete = 0.0f;
        const float MatSteel = 0.50f;
        const float MatVent = 1.0f;

        // Concrete foundation skirt & battered main bunker body
        float roofY = h - 0.65f;
        mb.AddBox(new Vector3(0f, 0.22f, 0f), new Vector3(hx * 2f, 0.44f, hz * 2f), MatConcrete, 0.72f, 0.35f);
        mb.AddFrustumBox(0.44f, roofY, hx * 0.98f, hz * 0.96f, hx * 0.92f, hz * 0.90f, MatConcrete, 0.90f, 0.60f);

        // Corner structural armor pilasters
        float px = hx * 0.90f;
        float pz = hz * 0.88f;
        for (int sx = -1; sx <= 1; sx += 2)
        {
            for (int sz = -1; sz <= 1; sz += 2)
            {
                mb.AddBox(new Vector3(sx * px, roofY * 0.5f, sz * pz), new Vector3(0.68f, roofY, 0.68f), MatConcrete, 0.82f, 0.75f);
            }
        }

        // Recessed firing-embrasure steel shutters along North (-Z) and South (+Z) walls
        for (int s = -1; s <= 1; s += 2)
        {
            float wz = s * (hz * 0.93f);
            mb.AddBox(new Vector3(0f, roofY * 0.54f, wz), new Vector3(hx * 1.18f, 0.42f, 0.18f), MatSteel, 0.52f, 0.40f);
            // Concrete visor brow above embrasure
            mb.AddBox(new Vector3(0f, roofY * 0.66f, wz + s * 0.10f), new Vector3(hx * 1.28f, 0.24f, 0.30f), MatConcrete, 0.88f, 0.82f);
        }

        // Armored steel airlock vestibule on +X face
        mb.AddBox(new Vector3(hx * 0.94f, 1.35f, 0f), new Vector3(0.36f, 2.30f, 1.45f), MatSteel, 0.65f, 0.55f);

        // Perimeter roof parapet curbs (4 segments)
        float parH = 0.65f;
        float parY = roofY + parH * 0.5f;
        float parX = hx * 0.92f;
        float parZ = hz * 0.90f;
        mb.AddBox(new Vector3(0f, parY, -parZ + 0.18f), new Vector3(parX * 2f, parH, 0.36f), MatConcrete, 0.95f, 0.85f);
        mb.AddBox(new Vector3(0f, parY,  parZ - 0.18f), new Vector3(parX * 2f, parH, 0.36f), MatConcrete, 0.95f, 0.85f);
        mb.AddBox(new Vector3(-parX + 0.18f, parY, 0f), new Vector3(0.36f, parH, (parZ - 0.36f) * 2f), MatConcrete, 0.95f, 0.85f);
        mb.AddBox(new Vector3( parX - 0.18f, parY, 0f), new Vector3(0.36f, parH, (parZ - 0.36f) * 2f), MatConcrete, 0.95f, 0.85f);

        // Roof armored hatch & twin louvered HVAC units
        mb.AddBox(new Vector3(-hx * 0.42f, roofY + 0.20f, 0f), new Vector3(1.45f, 0.40f, 1.20f), MatSteel, 0.85f, 0.70f);
        mb.AddBox(new Vector3(-hx * 0.05f, roofY + 0.26f, -hz * 0.36f), new Vector3(1.10f, 0.52f, 0.80f), MatVent, 0.78f, 0.85f);
        mb.AddBox(new Vector3(-hx * 0.05f, roofY + 0.26f,  hz * 0.36f), new Vector3(1.10f, 0.52f, 0.80f), MatVent, 0.78f, 0.85f);
    }

    private static void BuildRadarMast(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatSteel = 0.50f;
        const float MatDish = 1.0f;

        // Bolted equipment base + tapered lattice mast column
        mb.AddBox(new Vector3(0f, 0.25f, 0f), new Vector3(hx * 1.4f, 0.50f, hz * 1.4f), MatSteel, 0.75f, 0.55f);
        float mastH = h * 0.80f;
        mb.AddTaperedCylinder(new Vector3(0f, 0.50f, 0f), mastH, 0.28f, 0.12f, 8, MatSteel, 0.88f, 0.65f);

        // Structural collar rings
        mb.AddTaperedCylinder(new Vector3(0f, mastH * 0.42f, 0f), 0.14f, 0.36f, 0.36f, 8, MatSteel, 0.85f, 0.80f);
        mb.AddTaperedCylinder(new Vector3(0f, mastH * 0.78f, 0f), 0.14f, 0.28f, 0.28f, 8, MatSteel, 0.85f, 0.80f);

        // Upper sensor housing & slotted surveillance radar bar
        float topY = 0.50f + mastH;
        mb.AddBox(new Vector3(0f, topY + 0.22f, 0f), new Vector3(0.54f, 0.44f, 0.48f), MatSteel, 0.90f, 0.75f);
        mb.AddBox(new Vector3(0f, topY + 0.56f, 0.14f), new Vector3(1.45f, 0.36f, 0.22f), MatDish, 0.95f, 0.90f);
        // Twin comms whip stubs
        mb.AddTaperedCylinder(new Vector3(-0.36f, topY + 0.35f, -0.15f), 0.95f, 0.04f, 0.02f, 6, MatSteel, 0.95f, 0.90f);
        mb.AddTaperedCylinder(new Vector3( 0.36f, topY + 0.35f, -0.15f), 0.75f, 0.04f, 0.02f, 6, MatSteel, 0.95f, 0.90f);
    }

    private static void BuildBlastWall(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatConcrete = 0.0f;
        const float MatSteel = 0.50f;

        // T-wall footing, battered main barrier, and beveled top cap
        mb.AddBox(new Vector3(0f, 0.18f, 0f), new Vector3(hx * 2f, 0.36f, hz * 2f), MatConcrete, 0.70f, 0.30f);
        mb.AddFrustumBox(0.36f, h - 0.34f, hx * 0.99f, hz * 0.74f, hx * 0.98f, hz * 0.44f, MatConcrete, 0.92f, 0.65f);
        mb.AddBox(new Vector3(0f, h - 0.17f, 0f), new Vector3(hx * 1.98f, 0.34f, hz * 1.02f), MatConcrete, 0.98f, 0.90f);

        // 4 vertical concrete buttress ribs on both long faces + steel lifting lugs
        for (int i = 0; i < 4; i++)
        {
            float bx = -hx * 0.68f + i * (hx * 1.36f / 3f);
            mb.AddFrustumBox(0.36f, h - 0.45f, 0.24f, hz * 0.92f, 0.18f, hz * 0.54f, MatConcrete, 0.80f, 0.72f, offsetX: bx);
            mb.AddBox(new Vector3(bx, h - 0.48f, 0f), new Vector3(0.28f, 0.20f, hz * 1.08f), MatSteel, 0.84f, 0.60f);
        }
    }

    private static void BuildHescoBastion(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatHesco = 0.25f;
        const float MatSteel = 0.50f;

        int cells = Math.Max(3, (int)MathF.Round(hz / 1.55f));
        float cellSpanZ = (hz * 2f) / cells;
        float postH = h * 0.94f;

        for (int i = 0; i < cells; i++)
        {
            float cz = -hz + (i + 0.5f) * cellSpanZ;
            float cellHz = cellSpanZ * 0.46f;
            // Filled sandbag/earth gabion cell
            mb.AddBox(new Vector3(0f, postH * 0.46f, cz), new Vector3(hx * 1.88f, postH * 0.92f, cellHz * 2f), MatHesco, 0.88f, 0.55f);
            // Slightly crowned earth top
            mb.AddFrustumBox(postH * 0.92f, h, hx * 0.90f, cellHz * 0.94f, hx * 0.66f, cellHz * 0.72f, MatHesco, 0.95f, 0.75f, offsetZ: cz);
        }

        // Steel wire-frame vertical divider posts along cell joints
        for (int i = 0; i <= cells; i++)
        {
            float jz = -hz + i * cellSpanZ;
            float clampedZ = Math.Clamp(jz, -hz + 0.08f, hz - 0.08f);
            mb.AddBox(new Vector3(-hx * 0.94f, postH * 0.5f, clampedZ), new Vector3(0.10f, postH, 0.10f), MatSteel, 0.75f, 0.65f);
            mb.AddBox(new Vector3( hx * 0.94f, postH * 0.5f, clampedZ), new Vector3(0.10f, postH, 0.10f), MatSteel, 0.75f, 0.65f);
        }
    }

    private static void BuildSolarGeneratorShed(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatConcrete = 0.0f;
        const float MatSteel = 0.50f;
        const float MatBody = 0.75f;
        const float MatSolar = 1.0f;

        // Concrete equipment pad
        mb.AddBox(new Vector3(0f, 0.18f, 0f), new Vector3(hx * 2f, 0.36f, hz * 2f), MatConcrete, 0.76f, 0.40f);

        // Generator shed enclosure
        float bodyH = h * 0.66f;
        mb.AddBox(new Vector3(0f, 0.36f + bodyH * 0.5f, 0f), new Vector3(hx * 1.72f, bodyH, hz * 1.66f), MatBody, 0.88f, 0.35f);

        // Louvered exhaust/intake side grilles + rusted exhaust stack
        mb.AddBox(new Vector3(0f, 0.36f + bodyH * 0.52f, hz * 0.84f), new Vector3(hx * 1.10f, bodyH * 0.56f, 0.12f), MatSolar, 0.55f, 0.85f);
        mb.AddBox(new Vector3(0f, 0.36f + bodyH * 0.52f, -hz * 0.84f), new Vector3(hx * 1.10f, bodyH * 0.56f, 0.12f), MatSolar, 0.55f, 0.85f);
        mb.AddTaperedCylinder(new Vector3(-hx * 0.68f, 0.36f + bodyH, -hz * 0.42f), 1.05f, 0.16f, 0.13f, 8, MatSteel, 0.80f, 0.50f);

        // Steel solar rack struts + dual photovoltaic solar panel canopy
        float rackBase = 0.36f + bodyH;
        float rackTop = h - 0.18f;
        for (int sx = -1; sx <= 1; sx += 2)
        {
            for (int sz = -1; sz <= 1; sz += 2)
            {
                mb.AddBox(new Vector3(sx * hx * 0.66f, (rackBase + rackTop) * 0.5f, sz * hz * 0.58f), new Vector3(0.16f, rackTop - rackBase, 0.16f), MatSteel, 0.72f, 0.60f);
            }
        }
        mb.AddBox(new Vector3(-hx * 0.44f, rackTop, 0f), new Vector3(hx * 0.82f, 0.14f, hz * 1.76f), MatSolar, 0.96f, 0.95f);
        mb.AddBox(new Vector3( hx * 0.44f, rackTop, 0f), new Vector3(hx * 0.82f, 0.14f, hz * 1.76f), MatSolar, 0.96f, 0.95f);
    }

    private static void BuildSupplyContainer(OutpostMeshBuilder mb, float hx, float h, float hz, int variantSeed)
    {
        const float MatSteel = 0.50f;
        const float MatPaint = 0.75f;

        float paintAccent = ((variantSeed & 1) == 0) ? 0.20f : 0.80f;

        // Bottom frame rails + main ISO shell
        mb.AddBox(new Vector3(0f, 0.14f, 0f), new Vector3(hx * 1.98f, 0.28f, hz * 1.96f), MatSteel, 0.70f, 0.55f);
        mb.AddBox(new Vector3(0f, h * 0.52f, 0f), new Vector3(hx * 1.94f, h * 0.88f, hz * 1.84f), MatPaint, 0.90f, paintAccent);

        // Raised steel corner castings & end frame posts
        for (int sx = -1; sx <= 1; sx += 2)
        {
            for (int sz = -1; sz <= 1; sz += 2)
            {
                mb.AddBox(new Vector3(sx * hx * 0.96f, h * 0.5f, sz * hz * 0.92f), new Vector3(0.28f, h, 0.26f), MatSteel, 0.84f, 0.70f);
            }
        }

        // 7 vertical 3D corrugated wall ribs on both long sides
        for (int i = -3; i <= 3; i++)
        {
            float rx = i * (hx * 0.24f);
            mb.AddBox(new Vector3(rx, h * 0.52f, 0f), new Vector3(0.22f, h * 0.82f, hz * 1.98f), MatPaint, 0.82f, paintAccent * 0.95f);
        }

        // Heavy end-door locking bars on +X end
        mb.AddBox(new Vector3(hx * 0.98f, h * 0.50f, -hz * 0.32f), new Vector3(0.08f, h * 0.78f, 0.10f), MatSteel, 0.78f, 0.75f);
        mb.AddBox(new Vector3(hx * 0.98f, h * 0.50f,  hz * 0.32f), new Vector3(0.08f, h * 0.78f, 0.10f), MatSteel, 0.78f, 0.75f);
    }

    private static void BuildVehicleBarricade(OutpostMeshBuilder mb, float hx, float h, float hz)
    {
        const float MatConcrete = 0.0f;
        const float MatSteel = 0.50f;

        // Sloped Jersey barrier profile + steel end armor caps
        mb.AddBox(new Vector3(0f, 0.18f, 0f), new Vector3(hx * 2f, 0.36f, hz * 2f), MatConcrete, 0.72f, 0.35f);
        mb.AddFrustumBox(0.36f, h, hx * 0.96f, hz * 0.90f, hx * 0.92f, hz * 0.42f, MatConcrete, 0.92f, 0.75f);
        mb.AddBox(new Vector3(-hx * 0.92f, h * 0.52f, 0f), new Vector3(0.24f, h * 0.85f, hz * 1.12f), MatSteel, 0.82f, 0.65f);
        mb.AddBox(new Vector3( hx * 0.92f, h * 0.52f, 0f), new Vector3(0.24f, h * 0.85f, hz * 1.12f), MatSteel, 0.82f, 0.65f);
    }

    /// <summary>
    /// CW outward-wound mesh builder matching Godot 4 front-face convention:
    /// (c - a).Cross(b - a).Dot(n) >= 0f.
    /// </summary>
    private sealed class OutpostMeshBuilder
    {
        private readonly List<Vector3> _pos = new(512);
        private readonly List<Vector3> _norm = new(512);
        private readonly List<Vector2> _uv = new(512);
        private readonly List<Color> _col = new(512);
        private readonly List<int> _idx = new(1024);

        private float _ox, _oy, _oz;
        private float _cosR, _sinR;
        private float _compoundFloorY;

        public void Clear()
        {
            _pos.Clear();
            _norm.Clear();
            _uv.Clear();
            _col.Clear();
            _idx.Clear();
        }

        public void BeginTransform(float ox, float oy, float oz, float cosR, float sinR, float compoundFloorY)
        {
            _ox = ox;
            _oy = oy;
            _oz = oz;
            _cosR = cosR;
            _sinR = sinR;
            _compoundFloorY = compoundFloorY;
        }

        public void EndTransform()
        {
        }

        public void AddBox(Vector3 center, Vector3 size, float matId, float ao, float accent)
        {
            Vector3 h = size * 0.5f;
            AddFrustumBox(
                center.Y - h.Y,
                center.Y + h.Y,
                h.X, h.Z,
                h.X, h.Z,
                matId, ao, accent,
                center.X, center.Z);
        }

        public void AddFrustumBox(
            float y0,
            float y1,
            float botHx,
            float botHz,
            float topHx,
            float topHz,
            float matId,
            float ao,
            float accent,
            float offsetX = 0f,
            float offsetZ = 0f)
        {
            Vector3 b0 = new(offsetX - botHx, y0, offsetZ - botHz);
            Vector3 b1 = new(offsetX + botHx, y0, offsetZ - botHz);
            Vector3 b2 = new(offsetX + botHx, y0, offsetZ + botHz);
            Vector3 b3 = new(offsetX - botHx, y0, offsetZ + botHz);

            Vector3 t0 = new(offsetX - topHx, y1, offsetZ - topHz);
            Vector3 t1 = new(offsetX + topHx, y1, offsetZ - topHz);
            Vector3 t2 = new(offsetX + topHx, y1, offsetZ + topHz);
            Vector3 t3 = new(offsetX - topHx, y1, offsetZ + topHz);

            // Top (+Y), Bottom (-Y), +Z, -Z, +X, -X
            AddQuadLocal(t0, t1, t2, t3, Vector3.Up, matId, ao, accent);
            AddQuadLocal(b0, b3, b2, b1, Vector3.Down, matId, ao * 0.7f, accent);
            AddQuadLocal(b3, t3, t2, b2, ComputeFaceNormal(b3, t3, b2), matId, ao, accent);
            AddQuadLocal(b1, t1, t0, b0, ComputeFaceNormal(b1, t1, b0), matId, ao, accent);
            AddQuadLocal(b2, t2, t1, b1, ComputeFaceNormal(b2, t2, b1), matId, ao, accent);
            AddQuadLocal(b0, t0, t3, b3, ComputeFaceNormal(b0, t0, b3), matId, ao, accent);
        }

        public void AddTaperedCylinder(
            Vector3 baseCenter,
            float height,
            float rBot,
            float rTop,
            int sides,
            float matId,
            float ao,
            float accent)
        {
            float y0 = baseCenter.Y;
            float y1 = baseCenter.Y + height;
            for (int i = 0; i < sides; i++)
            {
                float a0 = i * (MathF.Tau / sides);
                float a1 = (i + 1) * (MathF.Tau / sides);
                float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
                float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

                Vector3 p0 = new(baseCenter.X + c0 * rBot, y0, baseCenter.Z + s0 * rBot);
                Vector3 p1 = new(baseCenter.X + c1 * rBot, y0, baseCenter.Z + s1 * rBot);
                Vector3 p2 = new(baseCenter.X + c1 * rTop, y1, baseCenter.Z + s1 * rTop);
                Vector3 p3 = new(baseCenter.X + c0 * rTop, y1, baseCenter.Z + s0 * rTop);
                float midA = 0.5f * (a0 + a1);
                Vector3 radial = new Vector3(MathF.Cos(midA), 0f, MathF.Sin(midA)).Normalized();
                AddQuadLocal(p0, p3, p2, p1, radial, matId, ao, accent);

                Vector3 capCenterTop = new(baseCenter.X, y1, baseCenter.Z);
                AddTriangleLocal(capCenterTop, p2, p3, Vector3.Up, matId, ao, accent);
            }
        }

        private static Vector3 ComputeFaceNormal(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 n = (c - a).Cross(b - a);
            float len = n.Length();
            return len > 1e-6f ? n / len : Vector3.Up;
        }

        private Vector3 TransformPos(Vector3 l)
        {
            return new Vector3(
                _ox + (l.X * _cosR - l.Z * _sinR),
                _oy + l.Y,
                _oz + (l.X * _sinR + l.Z * _cosR));
        }

        private Vector3 TransformNorm(Vector3 n)
        {
            return new Vector3(
                n.X * _cosR - n.Z * _sinR,
                n.Y,
                n.X * _sinR + n.Z * _cosR).Normalized();
        }

        private Color MakeVertexColor(Vector3 worldPos, float matId, float ao, float accent)
        {
            float heightNorm = Math.Clamp((worldPos.Y - _compoundFloorY) / 6.0f, 0f, 1f);
            return new Color(matId, heightNorm, ao, accent);
        }

        private void AddQuadLocal(Vector3 la, Vector3 lb, Vector3 lc, Vector3 ld, Vector3 ln, float matId, float ao, float accent)
        {
            Vector3 a = TransformPos(la);
            Vector3 b = TransformPos(lb);
            Vector3 c = TransformPos(lc);
            Vector3 d = TransformPos(ld);
            Vector3 n = TransformNorm(ln);

            int v0 = _pos.Count;
            _pos.Add(a); _pos.Add(b); _pos.Add(c); _pos.Add(d);
            _norm.Add(n); _norm.Add(n); _norm.Add(n); _norm.Add(n);
            _uv.Add(Vector2.Zero); _uv.Add(new Vector2(1f, 0f)); _uv.Add(Vector2.One); _uv.Add(new Vector2(0f, 1f));
            _col.Add(MakeVertexColor(a, matId, ao, accent));
            _col.Add(MakeVertexColor(b, matId, ao, accent));
            _col.Add(MakeVertexColor(c, matId, ao, accent));
            _col.Add(MakeVertexColor(d, matId, ao, accent));

            // Strict Godot 4 CW outward winding guard
            Vector3 faceN = (c - a).Cross(b - a);
            if (faceN.Dot(n) >= 0f)
            {
                _idx.Add(v0); _idx.Add(v0 + 1); _idx.Add(v0 + 2);
                _idx.Add(v0); _idx.Add(v0 + 2); _idx.Add(v0 + 3);
            }
            else
            {
                _idx.Add(v0); _idx.Add(v0 + 2); _idx.Add(v0 + 1);
                _idx.Add(v0); _idx.Add(v0 + 3); _idx.Add(v0 + 2);
            }
        }

        private void AddTriangleLocal(Vector3 la, Vector3 lb, Vector3 lc, Vector3 ln, float matId, float ao, float accent)
        {
            Vector3 a = TransformPos(la);
            Vector3 b = TransformPos(lb);
            Vector3 c = TransformPos(lc);
            Vector3 n = TransformNorm(ln);

            int v0 = _pos.Count;
            _pos.Add(a); _pos.Add(b); _pos.Add(c);
            _norm.Add(n); _norm.Add(n); _norm.Add(n);
            _uv.Add(Vector2.Zero); _uv.Add(new Vector2(1f, 0f)); _uv.Add(Vector2.One);
            _col.Add(MakeVertexColor(a, matId, ao, accent));
            _col.Add(MakeVertexColor(b, matId, ao, accent));
            _col.Add(MakeVertexColor(c, matId, ao, accent));

            Vector3 faceN = (c - a).Cross(b - a);
            if (faceN.Dot(n) >= 0f)
            {
                _idx.Add(v0); _idx.Add(v0 + 1); _idx.Add(v0 + 2);
            }
            else
            {
                _idx.Add(v0); _idx.Add(v0 + 2); _idx.Add(v0 + 1);
            }
        }

        public ArrayMesh? Commit()
        {
            if (_pos.Count == 0 || _idx.Count == 0)
            {
                return null;
            }
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _pos.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = _norm.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = _uv.ToArray();
            arrays[(int)Mesh.ArrayType.Color] = _col.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = _idx.ToArray();

            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }
}
