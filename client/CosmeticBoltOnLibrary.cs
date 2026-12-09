using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Owns procedural single-surface <c>mech_paint.gdshader</c>-compatible <see cref="ArrayMesh"/>
/// geometry for all 7 Cut 28a hull bolt-ons and the measured 15-chassis protected pivot anchor table.
/// Strictly visual-only: zero <c>Box3D</c> colliders, zero gameplay effects, positive-determinant transforms only.
/// </summary>
public static class CosmeticBoltOnLibrary
{
    public readonly record struct ChassisBoltOnProfile(
        string ChassisId,
        float Scale,
        string DorsalPivotKey,
        Vector3 DorsalLocalPos,
        string ShoulderPivotKey,
        Vector3 ShoulderRightLocalPos,
        float ShoulderYawDeg,
        float ShoulderRollDeg,
        float ShoulderPitchDeg = 0f);

    public readonly record struct BoltOnPlacement(
        string PivotKey,
        Transform3D LocalTransform,
        ArrayMesh Mesh,
        CosmeticSlot Slot,
        string CosmeticId);

    private static readonly Dictionary<string, ChassisBoltOnProfile> Profiles = BuildProfiles();
    private static readonly Dictionary<string, ArrayMesh> MeshCache = new(StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, ChassisBoltOnProfile> AllProfiles => Profiles;

    public static bool TryGetProfile(string chassisId, out ChassisBoltOnProfile profile) =>
        Profiles.TryGetValue(chassisId, out profile);

    public static ArrayMesh? GetOrBuildMesh(string cosmeticId)
    {
        if (string.IsNullOrWhiteSpace(cosmeticId))
        {
            return null;
        }
        if (MeshCache.TryGetValue(cosmeticId, out ArrayMesh? cached))
        {
            return cached;
        }

        ArrayMesh? built = cosmeticId switch
        {
            "bolton.imperial_halo" => BuildImperialHaloMesh(),
            "bolton.trophy_skull" => BuildTrophySkullMesh(),
            "bolton.salvage_pennant" => BuildSalvagePennantMesh(),
            "bolton.twin_stacks" => BuildTwinStacksMesh(),
            "bolton.pauldron_vanes" => BuildPauldronVanesMesh(),
            "bolton.flank_trophy_plates" => BuildFlankTrophyPlatesMesh(),
            "bolton.side_antennas" => BuildSideAntennasMesh(),
            _ => null
        };

        if (built is not null)
        {
            MeshCache[cosmeticId] = built;
        }
        return built;
    }

    public static void ResolvePlacements(
        string chassisId,
        CosmeticLoadout? loadout,
        List<BoltOnPlacement> dest)
    {
        dest.Clear();
        if (loadout is null || !Profiles.TryGetValue(chassisId, out ChassisBoltOnProfile prof))
        {
            return;
        }

        float s = MathF.Max(0.25f, prof.Scale);
        Basis scaleBasis = Basis.FromScale(new Vector3(s, s, s));

        if (!string.IsNullOrEmpty(loadout.DorsalBoltOnId) &&
            GetOrBuildMesh(loadout.DorsalBoltOnId) is { } dorsalMesh)
        {
            Transform3D dorsalXf = new(scaleBasis, prof.DorsalLocalPos);
            dest.Add(new BoltOnPlacement(
                prof.DorsalPivotKey,
                dorsalXf,
                dorsalMesh,
                CosmeticSlot.DorsalBoltOn,
                loadout.DorsalBoltOnId));
        }

        if (!string.IsNullOrEmpty(loadout.ShoulderBoltOnId) &&
            GetOrBuildMesh(loadout.ShoulderBoltOnId) is { } shoulderMesh)
        {
            float pitchRad = Mathf.DegToRad(prof.ShoulderPitchDeg);
            float yawRad = Mathf.DegToRad(prof.ShoulderYawDeg);
            float rollRad = Mathf.DegToRad(prof.ShoulderRollDeg);

            // Positive-determinant mirror rule: symmetric Euler rotations (pitch, +yaw, -roll) vs (pitch, -yaw, +roll).
            // Never use negative scale (mech_paint.gdshader uses render_mode cull_back).
            Basis rightBasis = Basis.FromEuler(new Vector3(pitchRad, +yawRad, -rollRad)) * scaleBasis;
            Basis leftBasis = Basis.FromEuler(new Vector3(pitchRad, -yawRad, +rollRad)) * scaleBasis;

            Vector3 rPos = prof.ShoulderRightLocalPos;
            Vector3 lPos = new(-rPos.X, rPos.Y, rPos.Z);

            dest.Add(new BoltOnPlacement(
                prof.ShoulderPivotKey,
                new Transform3D(rightBasis, rPos),
                shoulderMesh,
                CosmeticSlot.ShoulderBoltOn,
                loadout.ShoulderBoltOnId));
            dest.Add(new BoltOnPlacement(
                prof.ShoulderPivotKey,
                new Transform3D(leftBasis, lPos),
                shoulderMesh,
                CosmeticSlot.ShoulderBoltOn,
                loadout.ShoulderBoltOnId));
        }
    }

    private static Dictionary<string, ChassisBoltOnProfile> BuildProfiles()
    {
        var list = new ChassisBoltOnProfile[]
        {
            new("jackal",    0.85f, "Chassis",          new(0.00f, 1.48f, -0.78f), "Chassis",          new(0.72f, 0.92f, -0.60f), ShoulderYawDeg: 18f, ShoulderRollDeg:  0f),
            new("mule",      1.00f, "Chassis",          new(0.00f, 1.98f, -0.25f), "Chassis",          new(1.14f, 1.38f, -1.35f), ShoulderYawDeg: 12f, ShoulderRollDeg:  0f),
            new("ferret",    0.85f, "joint.turret_yaw", new(0.00f, 0.48f, -0.45f), "Chassis",          new(0.95f, 1.02f, -0.95f), ShoulderYawDeg:  0f, ShoulderRollDeg: 20f),
            new("ironclad",  0.95f, "joint.turret_yaw", new(0.00f, 0.60f, -0.78f), "Chassis",          new(1.35f, 1.24f, -1.25f), ShoulderYawDeg:  0f, ShoulderRollDeg: 18f),
            new("anvil",     1.15f, "joint.turret_yaw", new(0.00f, 0.72f, -0.98f), "joint.turret_yaw", new(0.96f, 0.42f, -0.45f), ShoulderYawDeg:  0f, ShoulderRollDeg: 24f),
            new("mammoth",   1.05f, "joint.turret_yaw", new(0.00f, 0.65f, -0.82f), "Chassis",          new(1.38f, 1.75f, -0.95f), ShoulderYawDeg:  0f, ShoulderRollDeg: 16f),
            new("hornet",    0.95f, "Chassis",          new(0.00f, 1.27f, -1.45f), "Chassis",          new(1.05f, 1.02f, -0.85f), ShoulderYawDeg:  0f, ShoulderRollDeg: 28f),
            new("condor",    1.05f, "Chassis",          new(0.00f, 1.89f, -1.55f), "Chassis",          new(1.42f, 1.48f, -0.20f), ShoulderYawDeg:  0f, ShoulderRollDeg: 24f),
            new("breaker",   1.55f, "joint.torso_yaw",  new(0.00f, 2.04f, -0.42f), "joint.torso_yaw",  new(1.98f, 2.05f, -0.35f), ShoulderYawDeg:  0f, ShoulderRollDeg: 22f),
            new("paladin",   2.25f, "joint.torso_yaw",  new(0.00f, 3.28f, -0.85f), "joint.torso_yaw",  new(3.65f, 3.35f, -0.20f), ShoulderYawDeg:  0f, ShoulderRollDeg: 20f),
            new("raptor",    1.65f, ".",                new(0.00f, 6.38f, -0.25f), ".",                new(1.22f, 6.35f, -0.60f), ShoulderYawDeg:  0f, ShoulderRollDeg: 25f),
            new("spectre",   1.95f, "joint.torso_yaw",  new(0.00f, 2.32f, -0.35f), "joint.torso_yaw",  new(2.65f, 2.45f, -0.55f), ShoulderYawDeg:  0f, ShoulderRollDeg: 22f),
            new("kestrel",   2.00f, "joint.torso_yaw",  new(0.00f, 2.62f, -0.95f), "joint.torso_yaw",  new(1.92f, 2.15f, -0.35f), ShoulderYawDeg:  0f, ShoulderRollDeg: 20f),
            new("manticore", 1.60f, "Hull",             new(0.00f, 1.70f,  1.20f), "Hull",             new(2.35f, 1.15f,  0.45f), ShoulderYawDeg:  0f, ShoulderRollDeg: 26f),
            new("bastion",   2.05f, "joint.turret_yaw", new(0.00f, 1.26f, -1.05f), "joint.turret_yaw", new(1.48f, 1.05f, -0.25f), ShoulderYawDeg:  0f, ShoulderRollDeg: 22f),
        };

        var dict = new Dictionary<string, ChassisBoltOnProfile>(list.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Length; i++)
        {
            dict.Add(list[i].ChassisId, list[i]);
        }
        return dict;
    }

    // ---------------- PROCEDURAL SINGLE-SURFACE MESH BUILDERS ----------------
    // mech_paint.gdshader vertex-material convention:
    //   UV  = (albedo_lin.R, albedo_lin.G)
    //   UV2 = (albedo_lin.B, band * 2.0 + rough)
    //   COLOR = (ao, edge, partTag, heightNorm)
    // Bands: 0=dark composite, 1=gunmetal alloy, 2=machined brass/steel, 3=role armor, 4=role accent, 5=emissive optic/beacon.

    private static readonly Color DarkIron = new(0.032f, 0.035f, 0.040f);
    private static readonly Color Gunmetal = new(0.070f, 0.076f, 0.084f);
    private static readonly Color BrassMetal = new(0.46f, 0.31f, 0.10f);
    private static readonly Color MachinedSteel = new(0.22f, 0.24f, 0.27f);
    private static readonly Color BeaconAmber = new(1.00f, 0.52f, 0.08f);
    private static readonly Color BeaconRuby = new(1.00f, 0.14f, 0.08f);
    private static readonly Color BeaconCyan = new(0.20f, 0.85f, 1.00f);

    private sealed class MeshBuilder
    {
        private readonly List<Vector3> _verts = new(256);
        private readonly List<Vector3> _norms = new(256);
        private readonly List<Vector2> _uvs = new(256);
        private readonly List<Vector2> _uv2s = new(256);
        private readonly List<Color> _cols = new(256);
        private readonly List<int> _indices = new(384);

        public void AddBox(
            Vector3 center,
            Vector3 size,
            Color albedo,
            int band,
            float rough,
            float ao = 0.86f,
            float edge = 0.72f,
            float partTag = 0.25f,
            Vector3? eulerDeg = null)
        {
            Basis rot = eulerDeg.HasValue
                ? Basis.FromEuler(new Vector3(
                    Mathf.DegToRad(eulerDeg.Value.X),
                    Mathf.DegToRad(eulerDeg.Value.Y),
                    Mathf.DegToRad(eulerDeg.Value.Z)))
                : Basis.Identity;

            Vector3 h = size * 0.5f;
            Vector2 uv0 = new(albedo.R, albedo.G);
            Vector2 uv1 = new(albedo.B, band * 2.0f + Math.Clamp(rough, 0.08f, 0.95f));
            float heightNorm = Math.Clamp((center.Y + 0.35f) / 1.4f, 0f, 1f);
            Color col = new(ao, edge, partTag, heightNorm);

            Vector3 P(float x, float y, float z) => center + rot * new Vector3(x, y, z);
            Vector3 N(Vector3 n) => (rot * n).Normalized();

            // +Z
            AddQuad(P(-h.X, -h.Y, h.Z), P(-h.X, h.Y, h.Z), P(h.X, h.Y, h.Z), P(h.X, -h.Y, h.Z), N(Vector3.Back), uv0, uv1, col);
            // -Z
            AddQuad(P(h.X, -h.Y, -h.Z), P(h.X, h.Y, -h.Z), P(-h.X, h.Y, -h.Z), P(-h.X, -h.Y, -h.Z), N(Vector3.Forward), uv0, uv1, col);
            // +X
            AddQuad(P(h.X, -h.Y, h.Z), P(h.X, h.Y, h.Z), P(h.X, h.Y, -h.Z), P(h.X, -h.Y, -h.Z), N(Vector3.Right), uv0, uv1, col);
            // -X
            AddQuad(P(-h.X, -h.Y, -h.Z), P(-h.X, h.Y, -h.Z), P(-h.X, h.Y, h.Z), P(-h.X, -h.Y, h.Z), N(Vector3.Left), uv0, uv1, col);
            // +Y
            AddQuad(P(-h.X, h.Y, h.Z), P(-h.X, h.Y, -h.Z), P(h.X, h.Y, -h.Z), P(h.X, h.Y, h.Z), N(Vector3.Up), uv0, uv1, col);
            // -Y
            AddQuad(P(-h.X, -h.Y, -h.Z), P(-h.X, -h.Y, h.Z), P(h.X, -h.Y, h.Z), P(h.X, -h.Y, -h.Z), N(Vector3.Down), uv0, uv1, col);
        }

        private void AddQuad(
            Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3,
            Vector3 normal, Vector2 uv0, Vector2 uv1, Color col)
        {
            int b = _verts.Count;
            _verts.Add(v0); _verts.Add(v1); _verts.Add(v2); _verts.Add(v3);
            _norms.Add(normal); _norms.Add(normal); _norms.Add(normal); _norms.Add(normal);
            _uvs.Add(uv0); _uvs.Add(uv0); _uvs.Add(uv0); _uvs.Add(uv0);
            _uv2s.Add(uv1); _uv2s.Add(uv1); _uv2s.Add(uv1); _uv2s.Add(uv1);
            _cols.Add(col); _cols.Add(col); _cols.Add(col); _cols.Add(col);

            _indices.Add(b); _indices.Add(b + 1); _indices.Add(b + 2);
            _indices.Add(b); _indices.Add(b + 2); _indices.Add(b + 3);
        }

        public ArrayMesh Build()
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _verts.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = _norms.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = _uvs.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV2] = _uv2s.ToArray();
            arrays[(int)Mesh.ArrayType.Color] = _cols.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = _indices.ToArray();

            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }

    // 1. Dorsal: Imperial Laurel Beacon (slanted arched ring + central telemetry spire + brass ribs + glowing crown optic)
    private static ArrayMesh BuildImperialHaloMesh()
    {
        var b = new MeshBuilder();
        // Welded base plinth (recessed slightly at Y=-0.04 so it seats flush on curved roofs)
        b.AddBox(new(0f, 0.02f, 0f), new(0.46f, 0.12f, 0.30f), Gunmetal, band: 1, rough: 0.42f, partTag: 0.12f);
        // Paintable armor collar
        b.AddBox(new(0f, 0.10f, 0f), new(0.36f, 0.08f, 0.22f), Gunmetal, band: 3, rough: 0.48f, partTag: 0.24f);
        // Central telemetry spire
        b.AddBox(new(0f, 0.36f, -0.02f), new(0.08f, 0.48f, 0.08f), MachinedSteel, band: 2, rough: 0.30f, partTag: 0.36f);
        // Glowing crown optic (band=5, respects custom livery glow override)
        b.AddBox(new(0f, 0.63f, -0.02f), new(0.11f, 0.11f, 0.11f), BeaconAmber, band: 5, rough: 0.14f, ao: 1f, edge: 0.4f, partTag: 0.88f);

        // Slanted segmented laurel arch (7 brass + accent segments)
        const int segs = 7;
        float radius = 0.42f;
        float centerY = 0.28f;
        for (int i = 0; i < segs; i++)
        {
            float t = i / (float)(segs - 1); // 0..1 across -72..+72 deg
            float deg = Mathf.Lerp(-72f, 72f, t);
            float rad = Mathf.DegToRad(deg);
            float x = MathF.Sin(rad) * radius;
            float y = centerY + MathF.Cos(rad) * radius * 0.88f;
            float z = -0.05f - MathF.Cos(rad) * 0.08f; // slight aft cant
            int segBand = (i % 2 == 0) ? 2 : 4; // alternating brass ribs & livery accent
            b.AddBox(
                new(x, y, z),
                new(0.14f, 0.07f, 0.09f),
                BrassMetal,
                band: segBand,
                rough: 0.28f,
                partTag: 0.45f + i * 0.05f,
                eulerDeg: new Vector3(-14f, 0f, -deg));
        }

        // Twin radial support struts connecting plinth to arch
        b.AddBox(new(-0.24f, 0.22f, -0.03f), new(0.06f, 0.30f, 0.07f), BrassMetal, band: 2, rough: 0.30f, partTag: 0.31f, eulerDeg: new(0f, 0f, 34f));
        b.AddBox(new(+0.24f, 0.22f, -0.03f), new(0.06f, 0.30f, 0.07f), BrassMetal, band: 2, rough: 0.30f, partTag: 0.32f, eulerDeg: new(0f, 0f, -34f));
        return b.Build();
    }

    // 2. Dorsal: Brokkr Brass Trophy Crest (faceted horned armored skull/crest on welded gunmetal plinth + glowing sockets)
    private static ArrayMesh BuildTrophySkullMesh()
    {
        var b = new MeshBuilder();
        // Welded gunmetal plinth
        b.AddBox(new(0f, 0.03f, 0f), new(0.42f, 0.14f, 0.36f), Gunmetal, band: 1, rough: 0.44f, partTag: 0.10f);
        b.AddBox(new(0f, 0.13f, -0.02f), new(0.28f, 0.10f, 0.24f), DarkIron, band: 0, rough: 0.56f, partTag: 0.18f);
        // Faceted armored cranium & brow visor (brass + livery accent crest)
        b.AddBox(new(0f, 0.36f, 0.02f), new(0.32f, 0.28f, 0.30f), BrassMetal, band: 2, rough: 0.28f, partTag: 0.30f);
        b.AddBox(new(0f, 0.49f, 0.00f), new(0.14f, 0.12f, 0.34f), BrassMetal, band: 4, rough: 0.32f, partTag: 0.42f);
        // Lower armored jaw / grill plate
        b.AddBox(new(0f, 0.21f, 0.09f), new(0.22f, 0.14f, 0.18f), MachinedSteel, band: 1, rough: 0.38f, partTag: 0.25f);
        // Glowing ruby eye sockets (band=5)
        b.AddBox(new(-0.08f, 0.35f, 0.16f), new(0.07f, 0.06f, 0.06f), BeaconRuby, band: 5, rough: 0.12f, ao: 1f, edge: 0.35f, partTag: 0.90f);
        b.AddBox(new(+0.08f, 0.35f, 0.16f), new(0.07f, 0.06f, 0.06f), BeaconRuby, band: 5, rough: 0.12f, ao: 1f, edge: 0.35f, partTag: 0.91f);
        // Swept twin forged horns (2 segments each side)
        b.AddBox(new(-0.24f, 0.43f, -0.02f), new(0.22f, 0.09f, 0.09f), BrassMetal, band: 2, rough: 0.26f, partTag: 0.55f, eulerDeg: new(0f, 16f, 28f));
        b.AddBox(new(-0.37f, 0.58f, -0.08f), new(0.18f, 0.07f, 0.07f), BrassMetal, band: 2, rough: 0.24f, partTag: 0.60f, eulerDeg: new(0f, 22f, 64f));
        b.AddBox(new(+0.24f, 0.43f, -0.02f), new(0.22f, 0.09f, 0.09f), BrassMetal, band: 2, rough: 0.26f, partTag: 0.56f, eulerDeg: new(0f, -16f, -28f));
        b.AddBox(new(+0.37f, 0.58f, -0.08f), new(0.18f, 0.07f, 0.07f), BrassMetal, band: 2, rough: 0.24f, partTag: 0.61f, eulerDeg: new(0f, -22f, -64f));
        return b.Build();
    }

    // 3. Dorsal: Welded Salvage Pennant (angled steel mast + twin-tailed notched armor pennant colored via band=3/4)
    private static ArrayMesh BuildSalvagePennantMesh()
    {
        var b = new MeshBuilder();
        // Welded base bracket
        b.AddBox(new(0f, 0.03f, 0f), new(0.24f, 0.12f, 0.26f), Gunmetal, band: 1, rough: 0.46f, partTag: 0.10f);
        // Raked steel mast
        b.AddBox(new(0f, 0.42f, -0.08f), new(0.06f, 0.84f, 0.06f), MachinedSteel, band: 2, rough: 0.32f, partTag: 0.22f, eulerDeg: new(-12f, 0f, 0f));
        // Mast finial + strobe tip
        b.AddBox(new(0f, 0.85f, -0.17f), new(0.08f, 0.08f, 0.08f), BeaconAmber, band: 5, rough: 0.16f, ao: 1f, edge: 0.35f, partTag: 0.92f);
        // Pennant crossbar spar
        b.AddBox(new(0f, 0.72f, -0.25f), new(0.06f, 0.05f, 0.28f), BrassMetal, band: 2, rough: 0.30f, partTag: 0.30f);
        // Main armored pennant body (band=3 armor + band=4 accent stripe)
        b.AddBox(new(0f, 0.58f, -0.34f), new(0.04f, 0.28f, 0.44f), Gunmetal, band: 3, rough: 0.48f, partTag: 0.48f);
        b.AddBox(new(0f, 0.58f, -0.32f), new(0.05f, 0.09f, 0.40f), BrassMetal, band: 4, rough: 0.36f, partTag: 0.58f);
        // Twin notched swallow-tails trailing aft
        b.AddBox(new(0f, 0.66f, -0.62f), new(0.035f, 0.10f, 0.24f), Gunmetal, band: 4, rough: 0.42f, partTag: 0.66f, eulerDeg: new(6f, 0f, 0f));
        b.AddBox(new(0f, 0.50f, -0.60f), new(0.035f, 0.10f, 0.22f), Gunmetal, band: 3, rough: 0.48f, partTag: 0.72f, eulerDeg: new(-6f, 0f, 0f));
        return b.Build();
    }

    // 4. Dorsal: Twin-Stack Turbo Rig (angled dual diesel stacks with heat shrouds + cross-brace + ember slit)
    private static ArrayMesh BuildTwinStacksMesh()
    {
        var b = new MeshBuilder();
        // Manifold base housing
        b.AddBox(new(0f, 0.04f, 0f), new(0.56f, 0.14f, 0.28f), DarkIron, band: 0, rough: 0.58f, partTag: 0.12f);
        // Paintable manifold cross-brace
        b.AddBox(new(0f, 0.24f, -0.05f), new(0.54f, 0.09f, 0.14f), Gunmetal, band: 3, rough: 0.46f, partTag: 0.24f);
        // Left & right angled exhaust stacks
        for (int side = -1; side <= 1; side += 2)
        {
            float sx = side * 0.22f;
            b.AddBox(new(sx, 0.34f, -0.06f), new(0.13f, 0.64f, 0.13f), Gunmetal, band: 1, rough: 0.42f, partTag: 0.35f + side * 0.02f, eulerDeg: new(-14f, 0f, -side * 10f));
            // Perforated heat shroud sleeve (band=4 accent trim)
            b.AddBox(new(sx * 1.08f, 0.36f, -0.06f), new(0.16f, 0.32f, 0.16f), BrassMetal, band: 4, rough: 0.38f, partTag: 0.52f + side * 0.02f, eulerDeg: new(-14f, 0f, -side * 10f));
            // Angled flapper exhaust cap
            b.AddBox(new(sx * 1.24f, 0.66f, -0.15f), new(0.14f, 0.05f, 0.16f), MachinedSteel, band: 2, rough: 0.28f, partTag: 0.68f, eulerDeg: new(-28f, 0f, -side * 10f));
            // Ember vent slit (band=5)
            b.AddBox(new(sx * 1.18f, 0.59f, -0.12f), new(0.08f, 0.05f, 0.08f), BeaconAmber, band: 5, rough: 0.14f, ao: 1f, edge: 0.3f, partTag: 0.90f);
        }
        return b.Build();
    }

    // 5. Shoulder: Reactive Aero Vanes (swept twin layered fin plates band=3/4 on machined brackets band=2)
    private static ArrayMesh BuildPauldronVanesMesh()
    {
        var b = new MeshBuilder();
        // Machined clamp bracket seated into shoulder/flank
        b.AddBox(new(0f, 0.02f, 0f), new(0.20f, 0.12f, 0.44f), MachinedSteel, band: 2, rough: 0.32f, partTag: 0.14f);
        // Primary swept armor vane (band=3)
        b.AddBox(new(0f, 0.28f, -0.04f), new(0.07f, 0.46f, 0.52f), Gunmetal, band: 3, rough: 0.46f, partTag: 0.34f, eulerDeg: new(-22f, 0f, 0f));
        // Secondary outer trim vane (band=4)
        b.AddBox(new(0f, 0.42f, -0.14f), new(0.11f, 0.28f, 0.36f), BrassMetal, band: 4, rough: 0.34f, partTag: 0.56f, eulerDeg: new(-28f, 0f, 0f));
        // Leading-edge machined rib
        b.AddBox(new(0f, 0.26f, 0.18f), new(0.09f, 0.42f, 0.06f), MachinedSteel, band: 2, rough: 0.26f, partTag: 0.72f, eulerDeg: new(-22f, 0f, 0f));
        return b.Build();
    }

    // 6. Shoulder: Siege Tally Plaques (sloped riveted cosmetic shield rib + tally bars band=1/4 + micro strobe band=5)
    private static ArrayMesh BuildFlankTrophyPlatesMesh()
    {
        var b = new MeshBuilder();
        // Heavy welded mount cleat
        b.AddBox(new(0f, 0.02f, 0f), new(0.22f, 0.12f, 0.48f), Gunmetal, band: 1, rough: 0.44f, partTag: 0.12f);
        // Main sloped armored shield plaque (band=3)
        b.AddBox(new(0f, 0.24f, 0f), new(0.10f, 0.38f, 0.54f), Gunmetal, band: 3, rough: 0.48f, partTag: 0.32f);
        // Raised top & bottom brass guard rails
        b.AddBox(new(0f, 0.43f, 0f), new(0.13f, 0.05f, 0.56f), BrassMetal, band: 2, rough: 0.28f, partTag: 0.44f);
        b.AddBox(new(0f, 0.08f, 0f), new(0.13f, 0.05f, 0.56f), BrassMetal, band: 2, rough: 0.28f, partTag: 0.46f);
        // Three kill-tally accent bars (band=4)
        b.AddBox(new(0f, 0.25f, -0.14f), new(0.14f, 0.22f, 0.06f), BrassMetal, band: 4, rough: 0.34f, partTag: 0.62f);
        b.AddBox(new(0f, 0.25f,  0.00f), new(0.14f, 0.22f, 0.06f), BrassMetal, band: 4, rough: 0.34f, partTag: 0.64f);
        b.AddBox(new(0f, 0.25f, +0.14f), new(0.14f, 0.22f, 0.06f), BrassMetal, band: 4, rough: 0.34f, partTag: 0.66f);
        // Micro strobe pip (band=5)
        b.AddBox(new(0f, 0.47f, +0.18f), new(0.08f, 0.06f, 0.08f), BeaconAmber, band: 5, rough: 0.14f, ao: 1f, edge: 0.35f, partTag: 0.90f);
        return b.Build();
    }

    // 7. Shoulder: Command Whip & Nav Pods (compact chamfered radio pod + vertical antenna whip band=2 + beacon tip band=5)
    private static ArrayMesh BuildSideAntennasMesh()
    {
        var b = new MeshBuilder();
        // Compact chamfered radio housing (band=3 armor + band=4 trim)
        b.AddBox(new(0f, 0.06f, 0f), new(0.22f, 0.18f, 0.32f), Gunmetal, band: 3, rough: 0.48f, partTag: 0.18f);
        b.AddBox(new(0f, 0.16f, 0f), new(0.18f, 0.06f, 0.24f), BrassMetal, band: 4, rough: 0.36f, partTag: 0.34f);
        // Spring coil collar
        b.AddBox(new(0f, 0.22f, -0.05f), new(0.08f, 0.08f, 0.08f), DarkIron, band: 0, rough: 0.54f, partTag: 0.44f);
        // Vertical telemetry antenna whip (raked slightly aft)
        b.AddBox(new(0f, 0.56f, -0.09f), new(0.035f, 0.66f, 0.035f), MachinedSteel, band: 2, rough: 0.28f, partTag: 0.62f, eulerDeg: new(-8f, 0f, 0f));
        // Secondary shorter nav stub
        b.AddBox(new(0f, 0.32f, +0.08f), new(0.045f, 0.26f, 0.045f), MachinedSteel, band: 2, rough: 0.30f, partTag: 0.70f, eulerDeg: new(6f, 0f, 0f));
        // Nav beacon tip (band=5)
        b.AddBox(new(0f, 0.90f, -0.14f), new(0.07f, 0.07f, 0.07f), BeaconCyan, band: 5, rough: 0.12f, ao: 1f, edge: 0.35f, partTag: 0.92f);
        return b.Build();
    }
}
