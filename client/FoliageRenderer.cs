using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// GPU-instanced MultiMesh + 6x6 octahedral impostor renderer for real Sion trees
/// baked via vendored cosmo_tree_gen (MIT) with hierarchical COLOR.rgba wind weights
/// bound to global <c>rtd_flow_field</c>.
/// </summary>
public partial class FoliageRenderer : Node3D
{
    private const float RebuildMoveThresholdSq = 8.0f * 8.0f;
    private const float RebuildTurnCosThreshold = 0.866f; // ~30 degrees
    private const float FrustumCullMinDistSq = 48.0f * 48.0f;
    private const float FrustumRearConeCosSq = 0.22f * 0.22f; // cull rear ~155 deg cone behind camera

    private TerrainQuality _terrainQuality = TerrainQuality.High;
    private WorldLodBudget _lodBudget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
    private float Lod0MaxDistanceM => _lodBudget.TreeLod0M;
    private float Lod1MaxDistanceM => _lodBudget.TreeLod1M;
    private float Lod2MaxDistanceM => _lodBudget.TreeLod2M;
    private float ImpostorMaxDistanceM => _lodBudget.TreeImpostorM;
    private float StumpMaxDistanceM => _lodBudget.TreeLod2M;

    private sealed class TreeArchetype
    {
        public int SpeciesId;
        public int Variant;
        public string Slug = string.Empty;
        public float CanonicalHeightM;
        public float ImpostorScale;
        public float ImpostorOffsetY;
        public int ImpostorFrames = 6;
        public ArrayMesh Lod0 = null!;
        public ArrayMesh Lod1 = null!;
        public ArrayMesh Lod2 = null!;
        public ArrayMesh SnappedStump = null!;
        public ArrayMesh CharredSkeleton = null!;
        public QuadMesh ImpostorQuad = null!;
        public ShaderMaterial BarkMaterial = null!;
        public ShaderMaterial LeafMaterial = null!;
        public ShaderMaterial ImpostorMaterial = null!;
        public Color LeafTint;

        public BucketState BucketLod0 = null!;
        public BucketState? BucketLod1;
        public BucketState? BucketLod2;
        public BucketState? BucketImpostor;
        public BucketState? BucketStump;
        public BucketState? BucketCharred;
        public int CanonicalArchIdx;
    }

    private sealed class BucketState
    {
        public MultiMesh MultiMesh = null!;
        public MultiMeshInstance3D Instance = null!;
        public readonly List<int> Indices = new(128);
        public float[]? StagingBuffer;
    }

    private struct PrecomputedTree
    {
        public int ArchetypeIdx;
        public Transform3D WorldXform;
        public Transform3D WorldXformCanon;
        public Vector3 Position;
        public Color CustomDataBase; // (0, phase, height, 1)
    }

    private readonly List<TreeArchetype> _archetypes = new(21);
    private readonly List<ShaderMaterial> _windMaterials = new(63);
    private Vector3 _lastWindDir = new(0.85f, 0.04f, -0.52f);
    private float _lastWindSpeed = 1.6f;
    private readonly int[,] _archetypeLookup = new int[10, 3];
    private readonly Dictionary<string, Texture2D> _textureCache = new(StringComparer.OrdinalIgnoreCase);
    private Shader _leavesShader = null!;
    private Shader _barkShader = null!;
    private Shader _impostorShader = null!;

    private SionTreeCatalog? _boundCatalog;
    private SionTreeDestructionState? _boundDestruction;
    private PrecomputedTree[] _precomputed = Array.Empty<PrecomputedTree>();
    private int _lastRenderVersion = -1;
    private long _lastVersionOnlyRebuildTicks;
    private Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
    private Vector2 _lastCamFwdXz = new(0f, 1f);
    private bool _lastCamConeActive;
    private bool _assetsLoaded;
    private bool _assetsLoadAttempted;
    private bool _standingOwnedByClod;

    public bool StandingOwnedByClod => _standingOwnedByClod;

    public void SetStandingOwnedByClod(bool owned)
    {
        if (_standingOwnedByClod == owned)
        {
            return;
        }
        _standingOwnedByClod = owned;
        if (owned)
        {
            for (int a = 0; a < _archetypes.Count; a++)
            {
                var arch = _archetypes[a];
                ClearBucketImmediate(arch.BucketLod0);
                if (arch.BucketLod1 is not null) ClearBucketImmediate(arch.BucketLod1);
                if (arch.BucketLod2 is not null) ClearBucketImmediate(arch.BucketLod2);
                if (arch.BucketImpostor is not null) ClearBucketImmediate(arch.BucketImpostor);
                if (arch.BucketCharred is not null) ClearBucketImmediate(arch.BucketCharred);
            }
            VisibleLod0Count = 0;
            VisibleLod1Count = 0;
            VisibleLod2Count = 0;
            VisibleImpostorCount = 0;
            VisibleCharredCount = 0;
        }
        Invalidate();
    }

    private static void ClearBucketImmediate(BucketState bucket)
    {
        bucket.Indices.Clear();
        if (bucket.MultiMesh is not null)
        {
            MultiMeshBufferHelper.Commit16(bucket.MultiMesh, ref bucket.StagingBuffer, 0);
        }
        if (bucket.Instance is not null)
        {
            bucket.Instance.Visible = false;
        }
    }

    private static float GetBacklightStrength(TerrainQuality quality) => quality switch
    {
        TerrainQuality.Ultra => 0.55f,
        TerrainQuality.High => 0.45f,
        _ => 0.30f,
    };

    private static (Vector3 Cool, Vector3 Warm) GetSpeciesInstanceTints(int speciesId) => speciesId switch
    {
        // Conifers (Scots pine, Norway spruce, Giant sequoia): deep blue-green <-> sunlit olive
        0 or 5 or 7 => (new Vector3(0.84f, 0.94f, 0.94f), new Vector3(1.02f, 1.00f, 0.84f)),
        // Lebanon cedar: glaucous blue-sage <-> warm sage
        8 => (new Vector3(0.82f, 0.93f, 1.04f), new Vector3(0.98f, 0.99f, 0.90f)),
        // Silver birch: fresh lime <-> warm golden late-summer
        4 => (new Vector3(0.90f, 0.98f, 0.84f), new Vector3(1.06f, 1.00f, 0.72f)),
        // Downy oak: cool olive <-> warm Mediterranean gold-olive
        1 => (new Vector3(0.86f, 0.94f, 0.84f), new Vector3(1.04f, 0.98f, 0.74f)),
        // London plane, poplar, orchard: sunlit emerald <-> warm late-summer olive
        _ => (new Vector3(0.85f, 0.96f, 0.88f), new Vector3(1.04f, 0.99f, 0.76f)),
    };

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _terrainQuality = settings.TerrainQuality;
        _lodBudget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);
        float backlightStrength = GetBacklightStrength(_terrainQuality);
        var lod0Shadow = _lodBudget.TreeLod0Shadow
            ? GeometryInstance3D.ShadowCastingSetting.On
            : GeometryInstance3D.ShadowCastingSetting.Off;
        var charredShadow = _lodBudget.TreeCharredShadow
            ? GeometryInstance3D.ShadowCastingSetting.On
            : GeometryInstance3D.ShadowCastingSetting.Off;
        for (int i = 0; i < _archetypes.Count; i++)
        {
            var arch = _archetypes[i];
            arch.LeafMaterial.SetShaderParameter("backlight_strength", backlightStrength);
            arch.ImpostorMaterial?.SetShaderParameter("backlight_strength", backlightStrength);
            arch.BucketLod0.Instance.CastShadow = lod0Shadow;
            arch.BucketLod0.Instance.VisibilityRangeEnd = Lod0MaxDistanceM + 8f;
            if (arch.BucketLod1 is not null) arch.BucketLod1.Instance.VisibilityRangeEnd = Lod1MaxDistanceM + 10f;
            if (arch.BucketLod2 is not null) arch.BucketLod2.Instance.VisibilityRangeEnd = Lod2MaxDistanceM + 12f;
            if (arch.BucketImpostor is not null) arch.BucketImpostor.Instance.VisibilityRangeEnd = ImpostorMaxDistanceM + 20f;
            if (arch.BucketStump is not null) arch.BucketStump.Instance.VisibilityRangeEnd = StumpMaxDistanceM + 10f;
            if (arch.BucketCharred is not null)
            {
                arch.BucketCharred.Instance.CastShadow = charredShadow;
                arch.BucketCharred.Instance.VisibilityRangeEnd = Lod2MaxDistanceM + 12f;
            }
        }
        Invalidate();
    }

    public bool IsBuilt => _assetsLoaded && _boundCatalog is not null;
    public int ArchetypeCount => _archetypes.Count;
    public int TotalTreeCount => _boundCatalog?.Count ?? 0;
    public int VisibleLod0Count { get; private set; }
    public int VisibleLod1Count { get; private set; }
    public int VisibleLod2Count { get; private set; }
    public int VisibleImpostorCount { get; private set; }
    public int VisibleStumpCount { get; private set; }
    public int VisibleCharredCount { get; private set; }

    public override void _Ready()
    {
        InitArchetypeLookup();
    }

    private void InitArchetypeLookup()
    {
        if (_lookupInitialized)
        {
            return;
        }
        _lookupInitialized = true;
        for (int s = 0; s < 10; s++)
        {
            for (int v = 0; v < 3; v++)
            {
                _archetypeLookup[s, v] = -1;
            }
        }
    }

    private bool _lookupInitialized;

    public bool TryGetToppleVisual(
        byte species,
        byte variant,
        out ArrayMesh mesh,
        out ShaderMaterial barkMaterial,
        out ShaderMaterial leafMaterial,
        out float canonicalHeightM,
        out int resolvedVariant,
        string? sionDir = null)
    {
        InitArchetypeLookup();
        if (!_assetsLoaded && !string.IsNullOrWhiteSpace(sionDir))
        {
            EnsureAssetsLoaded(sionDir);
        }
        if (!_assetsLoaded || _archetypes.Count == 0)
        {
            mesh = null!;
            barkMaterial = null!;
            leafMaterial = null!;
            canonicalHeightM = 15f;
            resolvedVariant = 0;
            return false;
        }

        int sp = Math.Clamp((int)species, 0, 9);
        int vr = Math.Clamp((int)variant, 0, 2);
        int archIdx = _archetypeLookup[sp, vr];
        if (archIdx < 0)
        {
            archIdx = _archetypeLookup[sp, 0];
        }
        if (archIdx < 0)
        {
            archIdx = 0;
        }

        var arch = _archetypes[archIdx];
        mesh = arch.Lod1;
        barkMaterial = arch.BarkMaterial;
        leafMaterial = arch.LeafMaterial;
        canonicalHeightM = arch.CanonicalHeightM;
        resolvedVariant = arch.Variant;
        return mesh is not null;
    }

    public void SetWeatherWind(Vector3 windDir, float windSpeedMps)
    {
        Vector3 dir = windDir.LengthSquared() > 1e-5f ? windDir.Normalized() : new Vector3(0.85f, 0.04f, -0.52f);
        float swaySpeed = Math.Clamp(0.85f + windSpeedMps * 0.22f, 0.7f, 4.8f);
        if (dir.DistanceSquaredTo(_lastWindDir) < 1e-4f && MathF.Abs(swaySpeed - _lastWindSpeed) < 0.02f)
        {
            return;
        }
        _lastWindDir = dir;
        _lastWindSpeed = swaySpeed;
        for (int i = 0; i < _windMaterials.Count; i++)
        {
            ShaderMaterial mat = _windMaterials[i];
            mat.SetShaderParameter("ambient_wind_dir", dir);
            mat.SetShaderParameter("ambient_wind_speed", swaySpeed);
        }
    }

    public void Invalidate()
    {
        _lastRenderVersion = -1;
        _lastCamPos = new Vector3(float.NaN, float.NaN, float.NaN);
        _lastCamFwdXz = new Vector2(0f, 1f);
        _lastCamConeActive = false;
    }

    public bool TryGetArchetypeCalibration(
        int archetypeIndex,
        out string slug,
        out Color leafTint,
        out float leafAlbedoGain,
        out float impostorAlbedoGain,
        out bool hasBarkNormal)
    {
        if ((uint)archetypeIndex >= (uint)_archetypes.Count)
        {
            slug = string.Empty;
            leafTint = Colors.Black;
            leafAlbedoGain = 0f;
            impostorAlbedoGain = 0f;
            hasBarkNormal = false;
            return false;
        }
        var arch = _archetypes[archetypeIndex];
        slug = arch.Slug;
        leafTint = arch.LeafTint;
        leafAlbedoGain = arch.LeafMaterial.GetShaderParameter("leaf_albedo_gain").AsSingle();
        impostorAlbedoGain = arch.ImpostorMaterial.GetShaderParameter("albedo_gain").AsSingle();
        hasBarkNormal = arch.BarkMaterial.GetShaderParameter("normal_texture").AsGodotObject() is Texture2D;
        return true;
    }

    public bool VerifyAllLodsHaveVertexColor(out string error)
    {
        foreach (var arch in _archetypes)
        {
            ArrayMesh[] lods = { arch.Lod0, arch.Lod1, arch.Lod2 };
            for (int l = 0; l < lods.Length; l++)
            {
                var mesh = lods[l];
                if (mesh is null || mesh.GetSurfaceCount() == 0)
                {
                    error = $"{arch.Slug} LOD{l} missing mesh surfaces";
                    return false;
                }
                for (int s = 0; s < mesh.GetSurfaceCount(); s++)
                {
                    var arr = mesh.SurfaceGetArrays(s);
                    if (arr.Count <= (int)Mesh.ArrayType.Color ||
                        arr[(int)Mesh.ArrayType.Color].VariantType != Variant.Type.PackedColorArray)
                    {
                        error = $"{arch.Slug} LOD{l} surface {s} missing ARRAY_COLOR";
                        return false;
                    }
                    var colors = arr[(int)Mesh.ArrayType.Color].AsColorArray();
                    bool hasFlexGrad = false;
                    for (int k = 0; k < colors.Length; k++)
                    {
                        if (colors[k].G > 0.05f)
                        {
                            hasFlexGrad = true;
                            break;
                        }
                    }
                    if (!hasFlexGrad)
                    {
                        error = $"{arch.Slug} LOD{l} surface {s} has zero wind flex gradient in COLOR.G";
                        return false;
                    }
                }
            }
        }
        error = string.Empty;
        return _archetypes.Count >= 21;
    }

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.Trees.Count == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, state.SionTrees, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, Vector3 camPos)
    {
        if (sionMap.Trees.Count == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, null, camPos);
    }

    private void SyncInternal(SionMapData sionMap, SionTreeDestructionState? destruction, Vector3 camPos)
    {
        Visible = true;
        EnsureAssetsLoaded(sionMap.DirectoryPath);
        if (!_assetsLoaded)
        {
            return;
        }

        var catalog = sionMap.Trees;
        if (!ReferenceEquals(_boundCatalog, catalog))
        {
            BindCatalog(catalog);
        }

        int curVer = destruction?.RenderVersion ?? 0;
        bool destructionRefChanged = !ReferenceEquals(_boundDestruction, destruction);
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

        bool movedFar = !_lastCamPos.IsFinite() || _lastCamPos.DistanceSquaredTo(camPos) >= RebuildMoveThresholdSq;
        bool coneToggled = useCamCone != _lastCamConeActive;
        bool turnedFar = useCamCone && (_lastCamFwdXz.X * camFwdXz.X + _lastCamFwdXz.Y * camFwdXz.Y) < RebuildTurnCosThreshold;
        bool cameraDirty = movedFar || coneToggled || turnedFar;
        if (!cameraDirty && !destructionRefChanged && curVer == _lastRenderVersion)
        {
            return;
        }
        if (!cameraDirty && !destructionRefChanged && curVer != _lastRenderVersion && destruction is not null)
        {
            if (!destruction.HasRecentChangeWithin(_lastRenderVersion, camPos.X, camPos.Z, ImpostorMaxDistanceM))
            {
                _lastRenderVersion = curVer;
                return;
            }
            if (!destruction.HasRecentChangeWithin(_lastRenderVersion, camPos.X, camPos.Z, Lod0MaxDistanceM))
            {
                long nowTicks = Stopwatch.GetTimestamp();
                if (_lastVersionOnlyRebuildTicks != 0 &&
                    (nowTicks - _lastVersionOnlyRebuildTicks) < (long)(Stopwatch.Frequency * 0.10))
                {
                    return;
                }
                _lastVersionOnlyRebuildTicks = nowTicks;
            }
        }

        _lastCamPos = camPos;
        _lastCamConeActive = useCamCone;
        if (useCamCone)
        {
            _lastCamFwdXz = camFwdXz;
        }
        _boundDestruction = destruction;
        _lastRenderVersion = curVer;
        RebuildBuckets(destruction, camPos, useCamCone ? camFwdXz : null);
    }

    private void EnsureAssetsLoaded(string sionDir)
    {
        InitArchetypeLookup();
        if (_assetsLoadAttempted)
        {
            return;
        }
        _assetsLoadAttempted = true;

        string treesDir = Path.Combine(sionDir, "trees");
        string catalogPath = Path.Combine(treesDir, "trees_catalog.json");
        if (!File.Exists(catalogPath))
        {
            GD.PrintErr($"FoliageRenderer: missing tree catalog at '{catalogPath}'.");
            return;
        }

        _leavesShader = GD.Load<Shader>("res://tree_leaves.gdshader")
            ?? throw new InvalidOperationException("Missing res://tree_leaves.gdshader");
        _barkShader = GD.Load<Shader>("res://tree_bark.gdshader")
            ?? throw new InvalidOperationException("Missing res://tree_bark.gdshader");
        _impostorShader = GD.Load<Shader>("res://tree_impostor.gdshader")
            ?? throw new InvalidOperationException("Missing res://tree_impostor.gdshader");

        using var stream = File.OpenRead(catalogPath);
        using var doc = JsonDocument.Parse(stream);
        var arr = doc.RootElement.GetProperty("archetypes");

        // Pre-read unique bark/leaf/impostor PNG bytes in parallel before main-thread decode/upload.
        var pngPathsToRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr.EnumerateArray())
        {
            int sp = item.GetProperty("speciesId").GetInt32();
            string leafR = item.GetProperty("leafTexture").GetString() ?? "";
            string barkR = item.GetProperty("barkTexture").GetString() ?? "";
            string barkNrmR = item.TryGetProperty("barkNormalTexture", out var bnp)
                ? (bnp.GetString() ?? "textures/bark_furrow_normal.png")
                : "textures/bark_furrow_normal.png";
            string impAlbR = item.GetProperty("impostorAlbedo").GetString() ?? "";
            string impNrmR = item.GetProperty("impostorNormal").GetString() ?? "";

            static void AddIfExists(HashSet<string> set, string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    set.Add(path);
                }
            }

            AddIfExists(pngPathsToRead, Path.Combine(treesDir, barkR));
            AddIfExists(pngPathsToRead, Path.Combine(treesDir, leafR));
            AddIfExists(pngPathsToRead, Path.Combine(treesDir, barkNrmR));
            string impAlbP = Path.Combine(treesDir, impAlbR);
            string impNrmP = Path.Combine(treesDir, impNrmR);
            if (File.Exists(impAlbP) && File.Exists(impNrmP))
            {
                pngPathsToRead.Add(impAlbP);
                pngPathsToRead.Add(impNrmP);
            }
            else
            {
                string v0Prefix = sp switch
                {
                    0 => "pinus_sylvestris_v0",
                    1 => "quercus_pubescens_v0",
                    2 => "populus_nigra_v0",
                    5 => "picea_abies_v0",
                    _ => "pinus_sylvestris_v0",
                };
                AddIfExists(pngPathsToRead, Path.Combine(treesDir, v0Prefix + "_impostor_albedo.png"));
                AddIfExists(pngPathsToRead, Path.Combine(treesDir, v0Prefix + "_impostor_normal.png"));
            }
        }

        var preReadPngBytes = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (pngPathsToRead.Count > 0)
        {
            Parallel.ForEach(pngPathsToRead, path =>
            {
                preReadPngBytes[path] = File.ReadAllBytes(path);
            });
        }

        foreach (var item in arr.EnumerateArray())
        {
            int speciesId = item.GetProperty("speciesId").GetInt32();
            int variant = item.GetProperty("variant").GetInt32();
            string slug = item.GetProperty("slug").GetString() ?? "";
            string glbRel = item.GetProperty("glb").GetString() ?? "";
            string leafRel = item.GetProperty("leafTexture").GetString() ?? "";
            string barkRel = item.GetProperty("barkTexture").GetString() ?? "";
            string barkNrmRel = item.TryGetProperty("barkNormalTexture", out var bnProp)
                ? (bnProp.GetString() ?? "textures/bark_furrow_normal.png")
                : "textures/bark_furrow_normal.png";
            string impAlbRel = item.GetProperty("impostorAlbedo").GetString() ?? "";
            string impNrmRel = item.GetProperty("impostorNormal").GetString() ?? "";
            float canonH = item.GetProperty("canonicalHeightM").GetSingle();
            float impScale = item.GetProperty("impostorScale").GetSingle();
            float impOffsetY = item.GetProperty("impostorOffsetY").GetSingle();
            int impFrames = item.GetProperty("impostorFrames").GetInt32();
            Color barkTint = ReadColor3(item.GetProperty("barkTint"));
            Color leafTint = ReadColor3(item.GetProperty("leafTint"));

            var meshes = LoadArchetypeMeshes(Path.Combine(treesDir, glbRel));
            if (meshes is null)
            {
                continue;
            }

            Texture2D barkTex = LoadTextureCached(Path.Combine(treesDir, barkRel), preReadPngBytes);
            Texture2D leafTex = LoadTextureCached(Path.Combine(treesDir, leafRel), preReadPngBytes);
            string barkNrmPath = Path.Combine(treesDir, barkNrmRel);
            Texture2D? barkNrmTex = File.Exists(barkNrmPath) ? LoadTextureCached(barkNrmPath, preReadPngBytes) : null;

            int speciesBarkMode = speciesId switch
            {
                0 => 1,      // PinusSylvestris: warm terracotta peeling upper bark
                3 or 9 => 2, // Platanus: mottled exfoliating plane bark
                4 => 3,      // BetulaPendula: chalky silver bark + dark lenticels
                7 => 4,      // Sequoiadendron: deep cinnamon fibrous ridges
                _ => 0,      // Quercus / Populus / Picea / Malus / Cedrus: deep furrowed bark
            };

            var barkMat = new ShaderMaterial { Shader = _barkShader };
            barkMat.SetShaderParameter("albedo", barkTint);
            barkMat.SetShaderParameter("albedo_texture", barkTex);
            if (barkNrmTex is not null)
            {
                barkMat.SetShaderParameter("normal_texture", barkNrmTex);
            }
            barkMat.SetShaderParameter("species_bark_mode", speciesBarkMode);
            barkMat.SetShaderParameter("ambient_wind_dir", _lastWindDir);
            barkMat.SetShaderParameter("ambient_wind_speed", _lastWindSpeed);
            _windMaterials.Add(barkMat);

            bool isConifer = speciesId is 0 or 5 or 7 or 8;
            // Pass as Vector3/Vector4 (NOT Color) so Godot does NOT apply implicit sRGB->linear gamma conversion!
            Vector3 backlightCol = isConifer
                ? new Vector3(0.14f, 0.24f, 0.08f)
                : new Vector3(0.24f, 0.30f, 0.08f);

            var (instCool, instWarm) = GetSpeciesInstanceTints(speciesId);
            float backlightStrength = GetBacklightStrength(_terrainQuality);

            var leafMat = new ShaderMaterial { Shader = _leavesShader };
            leafMat.SetShaderParameter("leaf_tint_linear", new Vector4(leafTint.R, leafTint.G, leafTint.B, 1.0f));
            leafMat.SetShaderParameter("albedo_texture", leafTex);
            leafMat.SetShaderParameter("backlight", backlightCol);
            leafMat.SetShaderParameter("backlight_strength", backlightStrength);
            leafMat.SetShaderParameter("leaf_albedo_gain", 1.0f);
            leafMat.SetShaderParameter("inst_tint_cool", instCool);
            leafMat.SetShaderParameter("inst_tint_warm", instWarm);
            leafMat.SetShaderParameter("ambient_wind_dir", _lastWindDir);
            leafMat.SetShaderParameter("ambient_wind_speed", _lastWindSpeed);
            _windMaterials.Add(leafMat);

            ApplyTreeMaterials(meshes.Value.Lod0, barkMat, leafMat);
            ApplyTreeMaterials(meshes.Value.Lod1, barkMat, leafMat);
            ApplyTreeMaterials(meshes.Value.Lod2, barkMat, leafMat);
            ApplyTreeMaterials(meshes.Value.SnappedStump, barkMat, leafMat);
            ApplyTreeMaterials(meshes.Value.CharredSkeleton, barkMat, leafMat);

            var impMat = new ShaderMaterial { Shader = _impostorShader };
            string impAlbPath = Path.Combine(treesDir, impAlbRel);
            string impNrmPath = Path.Combine(treesDir, impNrmRel);
            if (!File.Exists(impAlbPath) || !File.Exists(impNrmPath))
            {
                string v0Prefix = speciesId switch
                {
                    0 => "pinus_sylvestris_v0",
                    1 => "quercus_pubescens_v0",
                    2 => "populus_nigra_v0",
                    5 => "picea_abies_v0",
                    _ => "pinus_sylvestris_v0",
                };
                GD.PushWarning($"FoliageRenderer: missing impostor PNGs for '{slug}' ({impAlbRel}), falling back to '{v0Prefix}'.");
                string fbAlb = Path.Combine(treesDir, v0Prefix + "_impostor_albedo.png");
                string fbNrm = Path.Combine(treesDir, v0Prefix + "_impostor_normal.png");
                if (File.Exists(fbAlb) && File.Exists(fbNrm))
                {
                    impAlbPath = fbAlb;
                    impNrmPath = fbNrm;
                }
            }
            if (File.Exists(impAlbPath) && File.Exists(impNrmPath))
            {
                impMat.SetShaderParameter("albedo_texture", LoadTextureCached(impAlbPath, preReadPngBytes));
                impMat.SetShaderParameter("normal_texture", LoadTextureCached(impNrmPath, preReadPngBytes));
            }
            impMat.SetShaderParameter("impostor_frames", new Vector2(impFrames, impFrames));
            impMat.SetShaderParameter("scale", impScale);
            impMat.SetShaderParameter("position_offset", new Vector3(0f, impOffsetY, 0f));
            impMat.SetShaderParameter("backlight", backlightCol);
            impMat.SetShaderParameter("backlight_strength", backlightStrength);
            impMat.SetShaderParameter("albedo_gain", 1.0f);
            impMat.SetShaderParameter("inst_tint_cool", instCool);
            impMat.SetShaderParameter("inst_tint_warm", instWarm);
            impMat.SetShaderParameter("ambient_wind_dir", _lastWindDir);
            impMat.SetShaderParameter("ambient_wind_speed", _lastWindSpeed);
            _windMaterials.Add(impMat);

            var impQuad = new QuadMesh { Size = Vector2.One, Material = impMat };

            var arch = new TreeArchetype
            {
                SpeciesId = speciesId,
                Variant = variant,
                Slug = slug,
                CanonicalHeightM = MathF.Max(1f, canonH),
                ImpostorScale = impScale,
                ImpostorOffsetY = impOffsetY,
                ImpostorFrames = impFrames,
                Lod0 = meshes.Value.Lod0,
                Lod1 = meshes.Value.Lod1,
                Lod2 = meshes.Value.Lod2,
                SnappedStump = meshes.Value.SnappedStump,
                CharredSkeleton = meshes.Value.CharredSkeleton,
                ImpostorQuad = impQuad,
                BarkMaterial = barkMat,
                LeafMaterial = leafMat,
                ImpostorMaterial = impMat,
                LeafTint = leafTint
            };

            arch.BucketLod0 = CreateBucket($"{slug}_LOD0", arch.Lod0, castShadows: _lodBudget.TreeLod0Shadow, visibilityEndM: Lod0MaxDistanceM + 8f);
            if (variant == 0 || variant == 2)
            {
                arch.BucketLod1 = CreateBucket($"{slug}_LOD1", arch.Lod1, castShadows: false, visibilityEndM: Lod1MaxDistanceM + 10f);
                arch.BucketLod2 = CreateBucket($"{slug}_LOD2", arch.Lod2, castShadows: false, visibilityEndM: Lod2MaxDistanceM + 12f);
                arch.BucketImpostor = CreateBucket($"{slug}_Impostor", arch.ImpostorQuad, castShadows: false, visibilityEndM: ImpostorMaxDistanceM + 20f);
                arch.BucketStump = CreateBucket($"{slug}_Stump", arch.SnappedStump, castShadows: false, visibilityEndM: StumpMaxDistanceM + 10f);
                arch.BucketCharred = CreateBucket($"{slug}_Charred", arch.CharredSkeleton, castShadows: _lodBudget.TreeCharredShadow, visibilityEndM: Lod2MaxDistanceM + 12f);
            }

            int idx = _archetypes.Count;
            _archetypes.Add(arch);
            if ((uint)speciesId < 10 && (uint)variant < 3)
            {
                _archetypeLookup[speciesId, variant] = idx;
            }
        }

        for (int a = 0; a < _archetypes.Count; a++)
        {
            var arch = _archetypes[a];
            int canon = _archetypeLookup[Math.Clamp(arch.SpeciesId, 0, 9), 0];
            arch.CanonicalArchIdx = (arch.Variant == 2) ? a : (canon >= 0 ? canon : a);
        }

        _assetsLoaded = _archetypes.Count > 0;
    }

    private BucketState CreateBucket(string name, Mesh mesh, bool castShadows, float visibilityEndM)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            Mesh = mesh,
            InstanceCount = 0,
            VisibleInstanceCount = 0
        };
        var mmi = new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            CastShadow = castShadows
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off,
            VisibilityRangeEnd = visibilityEndM,
            VisibilityRangeFadeMode = GeometryInstance3D.VisibilityRangeFadeModeEnum.Disabled,
            CustomAabb = new Aabb(new Vector3(-1600f, -60f, -1600f), new Vector3(3200f, 450f, 3200f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(mmi);
        return new BucketState { MultiMesh = mm, Instance = mmi };
    }

    private void BindCatalog(SionTreeCatalog catalog)
    {
        _boundCatalog = catalog;
        _lastRenderVersion = -1;
        _lastVersionOnlyRebuildTicks = 0;
        var trees = catalog.Trees;
        _precomputed = new PrecomputedTree[trees.Count];

        for (int i = 0; i < trees.Count; i++)
        {
            var t = trees[i];
            int sp = Math.Clamp((int)t.Species, 0, 9);
            int vr = Math.Clamp((int)t.Variant, 0, 2);
            int archIdx = _archetypeLookup[sp, vr];
            if (archIdx < 0)
            {
                archIdx = _archetypeLookup[sp, 0];
            }
            if (archIdx < 0)
            {
                archIdx = 0;
            }

            var arch = _archetypes[archIdx];
            var canonArch = _archetypes[arch.CanonicalArchIdx];
            Basis yawBasis = Basis.FromEuler(new Vector3(0f, t.Yaw, 0f));
            float scaleY = Math.Clamp(t.HeightM / arch.CanonicalHeightM, 0.35f, 2.2f);
            float scaleXZ = arch.Variant == 2 ? MathF.Max(scaleY, 0.72f) : scaleY;
            float canonScaleY = Math.Clamp(t.HeightM / canonArch.CanonicalHeightM, 0.35f, 2.2f);
            float canonScaleXZ = canonArch.Variant == 2 ? MathF.Max(canonScaleY, 0.72f) : canonScaleY;
            Basis rot = yawBasis.Scaled(new Vector3(scaleXZ, scaleY, scaleXZ));
            Basis canonRot = ReferenceEquals(arch, canonArch)
                ? rot
                : yawBasis.Scaled(new Vector3(canonScaleXZ, canonScaleY, canonScaleXZ));
            Vector3 pos = new(t.X, t.Y, t.Z);
            float phase = ((t.TreeId * 0x9E3779B9u) & 0xFFFFu) / 65536f;

            _precomputed[i] = new PrecomputedTree
            {
                ArchetypeIdx = archIdx,
                WorldXform = new Transform3D(rot, pos),
                WorldXformCanon = new Transform3D(canonRot, pos),
                Position = pos,
                CustomDataBase = new Color(0f, phase, t.HeightM, 1f)
            };
        }

        Invalidate();
    }

    private void RebuildBuckets(SionTreeDestructionState? destruction, Vector3 camPos, Vector2? camFwdXz)
    {
        for (int a = 0; a < _archetypes.Count; a++)
        {
            var arch = _archetypes[a];
            arch.BucketLod0.Indices.Clear();
            arch.BucketLod1?.Indices.Clear();
            arch.BucketLod2?.Indices.Clear();
            arch.BucketImpostor?.Indices.Clear();
            arch.BucketStump?.Indices.Clear();
            arch.BucketCharred?.Indices.Clear();
        }

        float lod0Sq = Lod0MaxDistanceM * Lod0MaxDistanceM;
        float lod1Sq = Lod1MaxDistanceM * Lod1MaxDistanceM;
        float lod2Sq = Lod2MaxDistanceM * Lod2MaxDistanceM;
        float impSq = ImpostorMaxDistanceM * ImpostorMaxDistanceM;
        float stumpSq = StumpMaxDistanceM * StumpMaxDistanceM;
        bool cullCone = camFwdXz.HasValue;
        Vector2 fwd = camFwdXz ?? default;

        for (int i = 0; i < _precomputed.Length; i++)
        {
            ref readonly var pt = ref _precomputed[i];
            float dx = pt.Position.X - camPos.X;
            float dz = pt.Position.Z - camPos.Z;
            float dSq = dx * dx + dz * dz;
            if (dSq > impSq)
            {
                continue;
            }
            if (cullCone && dSq > FrustumCullMinDistSq)
            {
                float dot = dx * fwd.X + dz * fwd.Y;
                if (dot < 0f && dot * dot > FrustumRearConeCosSq * dSq)
                {
                    continue;
                }
            }

            SionTreeState st = destruction is not null
                ? destruction.GetState((ushort)i)
                : SionTreeState.Intact;

            var arch = _archetypes[pt.ArchetypeIdx];
            var canonArch = _archetypes[arch.CanonicalArchIdx];
            if (st == SionTreeState.Snapped)
            {
                if (dSq <= stumpSq && canonArch.BucketStump is not null)
                {
                    canonArch.BucketStump.Indices.Add(i);
                }
            }
            else if (!_standingOwnedByClod)
            {
                if (st == SionTreeState.Charred)
                {
                    if (dSq <= lod2Sq && canonArch.BucketCharred is not null)
                    {
                        canonArch.BucketCharred.Indices.Add(i);
                    }
                    else if (canonArch.BucketImpostor is not null)
                    {
                        canonArch.BucketImpostor.Indices.Add(i);
                    }
                }
                else
                {
                    if (dSq <= lod0Sq)
                    {
                        arch.BucketLod0.Indices.Add(i);
                    }
                    else if (dSq <= lod1Sq && canonArch.BucketLod1 is not null)
                    {
                        canonArch.BucketLod1.Indices.Add(i);
                    }
                    else if (dSq <= lod2Sq && canonArch.BucketLod2 is not null)
                    {
                        canonArch.BucketLod2.Indices.Add(i);
                    }
                    else if (canonArch.BucketImpostor is not null)
                    {
                        canonArch.BucketImpostor.Indices.Add(i);
                    }
                }
            }
        }

        int c0 = 0, c1 = 0, c2 = 0, cImp = 0, cStump = 0, cChar = 0;
        for (int a = 0; a < _archetypes.Count; a++)
        {
            var arch = _archetypes[a];
            c0 += CommitBucket(arch.BucketLod0, destruction, forceCharred: false, useCanonXform: false);
            if (arch.BucketLod1 is not null) c1 += CommitBucket(arch.BucketLod1, destruction, forceCharred: false, useCanonXform: true);
            if (arch.BucketLod2 is not null) c2 += CommitBucket(arch.BucketLod2, destruction, forceCharred: false, useCanonXform: true);
            if (arch.BucketImpostor is not null) cImp += CommitBucket(arch.BucketImpostor, destruction, forceCharred: false, useCanonXform: true);
            if (arch.BucketStump is not null) cStump += CommitBucket(arch.BucketStump, destruction, forceCharred: false, useCanonXform: true);
            if (arch.BucketCharred is not null) cChar += CommitBucket(arch.BucketCharred, destruction, forceCharred: true, useCanonXform: true);
        }

        VisibleLod0Count = c0;
        VisibleLod1Count = c1;
        VisibleLod2Count = c2;
        VisibleImpostorCount = cImp;
        VisibleStumpCount = cStump;
        VisibleCharredCount = cChar;
    }

    private int CommitBucket(BucketState bucket, SionTreeDestructionState? destruction, bool forceCharred, bool useCanonXform)
    {
        int count = bucket.Indices.Count;
        if (count == 0)
        {
            MultiMeshBufferHelper.Commit16(bucket.MultiMesh, ref bucket.StagingBuffer, 0);
            bucket.Instance.Visible = false;
            return 0;
        }

        if (bucket.MultiMesh.InstanceCount < count)
        {
            int cap = Math.Max(16, (int)BitOperationsRoundUp((uint)count));
            bucket.MultiMesh.InstanceCount = cap;
        }
        float[] staging = MultiMeshBufferHelper.EnsureStagingBuffer16(bucket.MultiMesh, ref bucket.StagingBuffer);

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

        for (int k = 0; k < count; k++)
        {
            int treeIdx = bucket.Indices[k];
            ref readonly var pt = ref _precomputed[treeIdx];
            Transform3D xf = useCanonXform ? pt.WorldXformCanon : pt.WorldXform;

            Vector3 p = pt.Position;
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Z < minZ) minZ = p.Z;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (p.Z > maxZ) maxZ = p.Z;

            float isChar = forceCharred || (destruction is not null && destruction.GetState((ushort)treeIdx) == SionTreeState.Charred)
                ? 1f
                : 0f;
            Color c = pt.CustomDataBase;
            c.R = isChar;
            MultiMeshBufferHelper.WriteInstance16(staging, k, in xf, in c);
        }

        MultiMeshBufferHelper.Commit16(bucket.MultiMesh, ref bucket.StagingBuffer, count);
        bucket.Instance.Visible = true;

        var tightAabb = new Aabb(
            new Vector3(minX - 18f, minY - 2f, minZ - 18f),
            new Vector3((maxX - minX) + 36f, (maxY - minY) + 42f, (maxZ - minZ) + 36f));
        bucket.MultiMesh.CustomAabb = tightAabb;
        bucket.Instance.CustomAabb = tightAabb;

        return count;
    }

    private static uint BitOperationsRoundUp(uint v)
    {
        v--;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }

    private Texture2D LoadTextureCached(string absPath, ConcurrentDictionary<string, byte[]>? preReadBytes = null)
    {
        if (_textureCache.TryGetValue(absPath, out var tex))
        {
            return tex;
        }
        Image? img;
        if (preReadBytes is not null && preReadBytes.TryGetValue(absPath, out byte[]? rawBytes))
        {
            img = new Image();
            Error err = img.LoadPngFromBuffer(rawBytes);
            if (err != Error.Ok)
            {
                img.Dispose();
                throw new InvalidOperationException($"FoliageRenderer: failed to decode texture '{absPath}': {err}.");
            }
        }
        else
        {
            img = Image.LoadFromFile(absPath);
            if (img is null)
            {
                throw new InvalidOperationException($"FoliageRenderer: failed to load texture '{absPath}'.");
            }
        }
        GenerateMipmapsPreservingCoverage(img, alphaRef: 0.42f);
        var itex = ImageTexture.CreateFromImage(img);
        img.Dispose();
        _textureCache[absPath] = itex;
        return itex;
    }

    /// <summary>
    /// Castano alpha-coverage-preserving mipmap generation for RGBA8 cutout foliage & impostor atlases.
    /// Prevents standard box-filtered mipmaps from shrinking fine leaflet alpha below scissor threshold
    /// at mid/far distances.
    /// </summary>
    private static void GenerateMipmapsPreservingCoverage(Image img, float alphaRef)
    {
        bool hasAlpha = img.GetFormat() == Image.Format.Rgba8 && img.DetectAlpha() != Image.AlphaMode.None;
        img.GenerateMipmaps();
        if (!hasAlpha || !img.HasMipmaps())
        {
            return;
        }

        int baseW = img.GetWidth();
        int baseH = img.GetHeight();
        byte[] data = img.GetData();
        int refByte = Math.Clamp((int)MathF.Round(alphaRef * 255f), 1, 254);

        // Compute mip 0 target coverage ratio
        int mip0Bytes = baseW * baseH * 4;
        if (mip0Bytes <= 0 || data.Length <= mip0Bytes)
        {
            return;
        }
        int mip0Pixels = baseW * baseH;
        int mip0Pass = 0;
        for (int i = 3; i < mip0Bytes; i += 4)
        {
            if (data[i] >= refByte) mip0Pass++;
        }
        float targetCoverage = (float)mip0Pass / mip0Pixels;
        if (targetCoverage <= 0.001f || targetCoverage >= 0.999f)
        {
            return;
        }

        // Rescale each mip level >= 4x4 so alpha >= refByte matches mip 0 coverage
        int offset = mip0Bytes;
        int mw = Math.Max(1, baseW >> 1);
        int mh = Math.Max(1, baseH >> 1);
        while (offset < data.Length && (mw > 1 || mh > 1))
        {
            int mipPixels = mw * mh;
            int mipBytes = mipPixels * 4;
            if (offset + mipBytes > data.Length)
            {
                break;
            }
            if (mw >= 4 && mh >= 4)
            {
                float lo = 1.0f;
                float hi = 4.0f;
                int targetCount = (int)MathF.Round(targetCoverage * mipPixels);

                // Measure coverage at scale=1.0 first; skip if already full
                int basePass = 0;
                for (int p = 0; p < mipPixels; p++)
                {
                    if (data[offset + p * 4 + 3] >= refByte) basePass++;
                }
                if (basePass < targetCount)
                {
                    for (int iter = 0; iter < 8; iter++)
                    {
                        float mid = 0.5f * (lo + hi);
                        int cutoff = Math.Clamp((int)MathF.Ceiling(refByte / mid), 1, 255);
                        int pass = 0;
                        for (int p = 0; p < mipPixels; p++)
                        {
                            if (data[offset + p * 4 + 3] >= cutoff) pass++;
                        }
                        if (pass < targetCount) lo = mid;
                        else hi = mid;
                    }
                    float scale = 0.5f * (lo + hi);
                    for (int p = 0; p < mipPixels; p++)
                    {
                        int aIdx = offset + p * 4 + 3;
                        int scaled = (int)MathF.Round(data[aIdx] * scale);
                        data[aIdx] = (byte)(scaled > 255 ? 255 : scaled);
                    }
                }
            }

            offset += mipBytes;
            if (mw == 1 && mh == 1) break;
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        img.SetData(baseW, baseH, true, Image.Format.Rgba8, data);
    }

    private static Color ReadColor3(JsonElement arr) =>
        new(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), 1f);

    private static void ApplyTreeMaterials(ArrayMesh mesh, ShaderMaterial barkMat, ShaderMaterial leafMat)
    {
        for (int s = 0; s < mesh.GetSurfaceCount(); s++)
        {
            string sName = mesh.SurfaceGetName(s) ?? string.Empty;
            if (sName.Contains("foliage", StringComparison.OrdinalIgnoreCase) || s == 1)
            {
                mesh.SurfaceSetMaterial(s, leafMat);
            }
            else
            {
                mesh.SurfaceSetMaterial(s, barkMat);
            }
        }
    }

    private readonly record struct ArchetypeMeshes(
        ArrayMesh Lod0,
        ArrayMesh Lod1,
        ArrayMesh Lod2,
        ArrayMesh SnappedStump,
        ArrayMesh CharredSkeleton);

    private static ArchetypeMeshes? LoadArchetypeMeshes(string glbPath)
    {
        if (!File.Exists(glbPath))
        {
            GD.PrintErr($"FoliageRenderer: missing GLB '{glbPath}'.");
            return null;
        }

        var doc = new GltfDocument();
        var state = new GltfState();
        Error err = doc.AppendFromFile(glbPath, state, flags: 0, basePath: Path.GetDirectoryName(glbPath) ?? string.Empty);
        if (err != Error.Ok)
        {
            GD.PrintErr($"FoliageRenderer: GltfDocument failed on '{glbPath}': {err}");
            return null;
        }

        Node? root = doc.GenerateScene(state);
        if (root is null)
        {
            return null;
        }

        try
        {
            ArrayMesh? lod0 = null, lod1 = null, lod2 = null, stump = null, charred = null;
            var stack = new Stack<Node>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                Node n = stack.Pop();
                if (n is MeshInstance3D mi && mi.Mesh is ArrayMesh am)
                {
                    string name = mi.Name.ToString();
                    if (name.Contains("Intact_LOD0", StringComparison.OrdinalIgnoreCase)) lod0 = am;
                    else if (name.Contains("Intact_LOD1", StringComparison.OrdinalIgnoreCase)) lod1 = am;
                    else if (name.Contains("Intact_LOD2", StringComparison.OrdinalIgnoreCase)) lod2 = am;
                    else if (name.Contains("SnappedStump", StringComparison.OrdinalIgnoreCase)) stump = am;
                    else if (name.Contains("CharredSkeleton", StringComparison.OrdinalIgnoreCase)) charred = am;
                }
                for (int i = 0; i < n.GetChildCount(); i++)
                {
                    stack.Push(n.GetChild(i));
                }
            }

            if (lod0 is null || lod1 is null || lod2 is null || stump is null || charred is null)
            {
                GD.PrintErr($"FoliageRenderer: incomplete meshes in '{glbPath}'.");
                return null;
            }
            return new ArchetypeMeshes(lod0, lod1, lod2, stump, charred);
        }
        finally
        {
            root.Free();
        }
    }
}
