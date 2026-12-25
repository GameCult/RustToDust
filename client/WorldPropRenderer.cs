using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Pooled frustum/distance-culled <see cref="MultiMeshInstance3D"/> renderer for Sion
/// Clavau vine trellises, PostAuto shelters, La Poste mailboxes, street lanterns, and
/// flow-animated 13-star Valais / 2-star Sion flags (<c>props_sion.rdpr</c>).
/// Zero per-instance materials or per-prop Node3Ds.
/// </summary>
public partial class WorldPropRenderer : Node3D
{
    public const float TrellisMaxDistM = 320f;
    public const float LanternMaxDistM = 500f;
    public const float CivicMaxDistM = 550f;
    public const float FlagMaxDistM = 900f;

    private const float RebuildMoveThresholdSq = 8.0f * 8.0f;
    private const float RebuildTurnCosThreshold = 0.866f;
    private const float FrustumCullMinDistSq = 48.0f * 48.0f;
    private const float FrustumRearConeCosSq = 0.35f * 0.35f;
    private const float LanternBaseHeightM = 5.2f;
    private static readonly Transform3D ZeroTransform = new(
        new Basis(Vector3.Zero, Vector3.Zero, Vector3.Zero),
        new Vector3(0f, -10000f, 0f));

    private sealed class PropBatch
    {
        public MultiMesh MultiMesh = null!;
        public MultiMeshInstance3D Instance = null!;
        public readonly List<int> Indices = new(256);
    }

    private struct PrecomputedProp
    {
        public SionPropKind Kind;
        public int LanternIndex;
        public float Scale;
        public Vector3 Position;
        public Transform3D WorldXform;
        public float Phase;
    }

    private readonly PropBatch[] _batches = new PropBatch[8]; // 0..5 props + 6 flagpoles + 7 shelter glass
    private SionCuratedPropsRenderer? _curated;
    private SionPropCatalog? _boundCatalog;
    private PrecomputedProp[] _precomputed = Array.Empty<PrecomputedProp>();
    private int[] _lanternPrecomputedIndices = Array.Empty<int>();
    private byte[] _lanternStates = Array.Empty<byte>();
    private int[] _lanternVisibleSlots = Array.Empty<int>();
    private SionCuratedPropDestructionState? _boundLanternDestruction;
    private int _syncedLanternRenderVersion = -1;
    private Shader? _flagShader;
    private StandardMaterial3D? _opaqueVertexMat;
    private StandardMaterial3D? _vineFoliageMat;
    private StandardMaterial3D? _lanternMat;
    private StandardMaterial3D? _glassMat;
    private WorldLodBudget _lodBudget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
    private bool _assetsBuilt;

    private Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
    private Vector2 _lastCamFwdXz = new(0f, 1f);
    private bool _lastCamConeActive;

    public bool IsBuilt => _assetsBuilt && _boundCatalog is not null;
    public int TotalPropCount => _boundCatalog?.Count ?? 0;
    public int VisiblePropCount { get; private set; }
    public int StreetLanternCount => _lanternStates.Length;
    public int DestroyedStreetLanternCount { get; private set; }
    public int CuratedPropCount => _curated?.TotalPropCount ?? 0;
    public int CuratedVisiblePropCount => _curated?.VisiblePropCount ?? 0;
    public int CuratedDestroyedPropCount => _curated?.DestroyedPropCount ?? 0;
    public int CuratedRebuildBatchesCount => _curated?.RebuildBatchesCount ?? 0;

    public void ApplyCuratedPropState(ushort propId, CuratedPropState state) =>
        _curated?.ApplyPropState(propId, state);

    public void SyncCuratedPropStates(SionCuratedPropDestructionState? state) =>
        _curated?.SyncAllStates(state);

    public void RepairAllCuratedProps() =>
        _curated?.RepairAll();

    public ArrayMesh? GetStreetLanternMesh()
    {
        EnsureAssetsBuilt();
        return _batches[3]?.MultiMesh?.Mesh as ArrayMesh;
    }

    public StandardMaterial3D? GetStreetLanternMaterial()
    {
        EnsureAssetsBuilt();
        return _lanternMat;
    }

    public bool TryGetStreetLanternTransform(int lanternIdx, out Transform3D worldXform, out float heightM)
    {
        if ((uint)lanternIdx < (uint)_lanternPrecomputedIndices.Length)
        {
            ref readonly var p = ref _precomputed[_lanternPrecomputedIndices[lanternIdx]];
            worldXform = p.WorldXform;
            heightM = LanternBaseHeightM * p.Scale;
            return true;
        }
        worldXform = Transform3D.Identity;
        heightM = LanternBaseHeightM;
        return false;
    }

    public void ApplyStreetLanternDestroyed(int lanternIdx)
    {
        if ((uint)lanternIdx >= (uint)_lanternStates.Length ||
            _lanternStates[lanternIdx] == (byte)CuratedPropState.Destroyed)
        {
            return;
        }

        _lanternStates[lanternIdx] = (byte)CuratedPropState.Destroyed;
        DestroyedStreetLanternCount++;

        int visSlot = _lanternVisibleSlots[lanternIdx];
        if (visSlot >= 0 && _batches[3]?.MultiMesh is { } mm && visSlot < mm.InstanceCount)
        {
            mm.SetInstanceTransform(visSlot, ZeroTransform);
        }
    }

    public void SyncStreetLanternStates(SionCuratedPropDestructionState? state)
    {
        if (_lanternStates.Length == 0)
        {
            return;
        }

        if (state is null)
        {
            if (_syncedLanternRenderVersion != -1 || _boundLanternDestruction is not null)
            {
                RepairAllStreetLanterns();
                _syncedLanternRenderVersion = -1;
                _boundLanternDestruction = null;
            }
            return;
        }

        if (ReferenceEquals(_boundLanternDestruction, state) && _syncedLanternRenderVersion == state.RenderVersion)
        {
            return;
        }

        int count = Math.Min(_lanternStates.Length, state.StreetLanternCount);
        int destroyed = 0;
        bool needsVisibilityRefresh = false;

        for (int i = 0; i < count; i++)
        {
            ushort propId = (ushort)(SionCuratedPropDestructionState.StreetLanternPropIdBase + i);
            CuratedPropState target = state.GetState(propId);
            byte next = (byte)target;
            if (target == CuratedPropState.Destroyed)
            {
                destroyed++;
            }

            if (_lanternStates[i] == next)
            {
                continue;
            }

            _lanternStates[i] = next;
            int visSlot = _lanternVisibleSlots[i];
            if (visSlot >= 0 && _batches[3]?.MultiMesh is { } mm && visSlot < mm.InstanceCount)
            {
                mm.SetInstanceTransform(
                    visSlot,
                    target == CuratedPropState.Destroyed
                        ? ZeroTransform
                        : _precomputed[_lanternPrecomputedIndices[i]].WorldXform);
            }
            else if (target == CuratedPropState.Intact)
            {
                needsVisibilityRefresh = true;
            }
        }

        DestroyedStreetLanternCount = destroyed;
        _boundLanternDestruction = state;
        _syncedLanternRenderVersion = state.RenderVersion;
        if (needsVisibilityRefresh)
        {
            Invalidate();
        }
    }

    public void RepairAllStreetLanterns()
    {
        if (_lanternStates.Length == 0)
        {
            return;
        }

        bool needsVisibilityRefresh = false;
        var mm = _batches[3]?.MultiMesh;
        for (int i = 0; i < _lanternStates.Length; i++)
        {
            if (_lanternStates[i] == (byte)CuratedPropState.Intact)
            {
                continue;
            }

            _lanternStates[i] = (byte)CuratedPropState.Intact;
            int visSlot = _lanternVisibleSlots[i];
            if (visSlot >= 0 && mm is not null && visSlot < mm.InstanceCount)
            {
                mm.SetInstanceTransform(visSlot, _precomputed[_lanternPrecomputedIndices[i]].WorldXform);
            }
            else
            {
                needsVisibilityRefresh = true;
            }
        }

        DestroyedStreetLanternCount = 0;
        if (needsVisibilityRefresh)
        {
            Invalidate();
        }
    }

    public bool TryGetCuratedPropToppleVisual(
        ushort propId,
        out ArrayMesh? mesh,
        out Transform3D worldXform,
        out float heightY,
        out float radiusXZ)
    {
        if (_curated is not null)
        {
            return _curated.TryGetToppleVisual(propId, out mesh, out worldXform, out heightY, out radiusXZ);
        }
        mesh = null;
        worldXform = Transform3D.Identity;
        heightY = 0f;
        radiusXZ = 0f;
        return false;
    }

    public bool TryGetCuratedPropMeta(ushort propId, out SionCuratedPropPlacement placement, out Vector3 worldPos)
    {
        if (_curated is not null)
        {
            return _curated.TryGetPropMeta(propId, out placement, out worldPos);
        }
        placement = default;
        worldPos = default;
        return false;
    }

    public bool TryExtractPropComponentMeshes(ushort propId, out Mesh[] parts, out Transform3D baseTransform)
    {
        if (_curated is not null)
        {
            return _curated.TryExtractPropComponentMeshes(propId, out parts, out baseTransform);
        }
        parts = Array.Empty<Mesh>();
        baseTransform = Transform3D.Identity;
        return false;
    }
    public bool HasTransparentShelterGlass =>
        _glassMat is not null &&
        _glassMat.Transparency == BaseMaterial3D.TransparencyEnum.Alpha &&
        _batches[7]?.MultiMesh?.Mesh is not null;

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _lodBudget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);
        if (_assetsBuilt && _batches[2]?.Instance is { } shelterInst)
        {
            shelterInst.CastShadow = _lodBudget.ShelterShadow
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off;
        }
        _curated?.ApplyGraphicsSettings(settings);
    }

    public void Invalidate()
    {
        _lastCamPos = new Vector3(float.NaN, float.NaN, float.NaN);
        _lastCamFwdXz = new Vector2(0f, 1f);
        _lastCamConeActive = false;
        _curated?.Invalidate();
    }

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null)
        {
            _curated?.HideProps();
            Visible = false;
            return;
        }
        Visible = true;
        EnsureCuratedInitialized();
        _curated!.Sync(state.SionMap, camPos, state.SionCuratedProps);
        if (state.SionMap.Props.Count == 0)
        {
            return;
        }
        SyncInternal(state.SionMap.Props, camPos, state.SionCuratedProps);
    }

    public void SyncBackdrop(SionMapData sionMap, Vector3 camPos)
    {
        Visible = true;
        EnsureCuratedInitialized();
        _curated!.Sync(sionMap, camPos, null);
        if (sionMap.Props.Count == 0)
        {
            return;
        }
        SyncInternal(sionMap.Props, camPos, null);
    }

    private void EnsureCuratedInitialized()
    {
        if (_curated is not null)
        {
            return;
        }
        _curated = new SionCuratedPropsRenderer { Name = "CuratedProps" };
        AddChild(_curated);
        _curated.SetShadowsEnabled(_lodBudget.ShelterShadow);
    }

    private void SyncInternal(SionPropCatalog catalog, Vector3 camPos, SionCuratedPropDestructionState? destruction)
    {
        Visible = true;
        EnsureAssetsBuilt();

        if (!ReferenceEquals(_boundCatalog, catalog))
        {
            BindCatalog(catalog);
        }
        SyncStreetLanternStates(destruction);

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
        if (!movedFar && !coneToggled && !turnedFar)
        {
            return;
        }

        _lastCamPos = camPos;
        _lastCamConeActive = useCamCone;
        if (useCamCone)
        {
            _lastCamFwdXz = camFwdXz;
        }
        RebuildBatches(camPos, useCamCone ? camFwdXz : null);
    }

    private void EnsureAssetsBuilt()
    {
        if (_assetsBuilt)
        {
            return;
        }
        _assetsBuilt = true;

        _flagShader = GD.Load<Shader>("res://flag_cloth.gdshader")
            ?? throw new InvalidOperationException("Missing res://flag_cloth.gdshader");

        _opaqueVertexMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.84f,
            Metallic = 0.08f,
            CullMode = BaseMaterial3D.CullModeEnum.Back
        };
        _lanternMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.62f,
            Metallic = 0.30f,
            CullMode = BaseMaterial3D.CullModeEnum.Back
        };
        _glassMat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.56f, 0.71f, 0.78f, 0.34f),
            Roughness = 0.08f,
            Metallic = 0.06f,
            MetallicSpecular = 0.85f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };

        _vineFoliageMat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            AlbedoTexture = BuildGrapevineLeafTexture(256),
            Roughness = 0.90f,
            Metallic = 0.0f,
            MetallicSpecular = 0.05f,
            Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
            AlphaScissorThreshold = 0.38f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
        };

        var valaisMat = new ShaderMaterial { Shader = _flagShader };
        valaisMat.SetShaderParameter("flag_kind", 0);

        var sionMat = new ShaderMaterial { Shader = _flagShader };
        sionMat.SetShaderParameter("flag_kind", 1);

        _batches[0] = CreateBatch("Prop_VineTrellises", BuildVineTrellisMesh(_opaqueVertexMat, _vineFoliageMat), mat: null, useCustom: false, shadows: false);
        _batches[1] = CreateBatch("Prop_LaPosteMailboxes", BuildMailboxMesh(), _opaqueVertexMat, useCustom: false, shadows: false);
        _batches[2] = CreateBatch("Prop_PostAutoShelters", BuildShelterMesh(), _opaqueVertexMat, useCustom: false, shadows: _lodBudget.ShelterShadow);
        _batches[3] = CreateBatch("Prop_StreetLanterns", BuildLanternMesh(), _lanternMat, useCustom: false, shadows: false);
        _batches[4] = CreateBatch("Prop_ValaisFlags13", BuildFlagClothMesh(2.4f, 1.6f, 4.75f), valaisMat, useCustom: true, shadows: false);
        _batches[5] = CreateBatch("Prop_SionFlags2", BuildFlagClothMesh(2.4f, 1.6f, 4.75f), sionMat, useCustom: true, shadows: false);
        _batches[6] = CreateBatch("Prop_Flagpoles", BuildFlagpoleMesh(6.5f), _opaqueVertexMat, useCustom: false, shadows: false);
        _batches[7] = CreateBatch("Prop_PostAutoShelterGlass", BuildShelterGlassMesh(), _glassMat, useCustom: false, shadows: false);
    }

    private PropBatch CreateBatch(string name, ArrayMesh mesh, Material? mat, bool useCustom, bool shadows)
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = useCustom,
            Mesh = mesh
        };
        var mmi = new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = shadows ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(mmi);
        return new PropBatch { MultiMesh = mm, Instance = mmi };
    }

    private void BindCatalog(SionPropCatalog catalog)
    {
        _boundCatalog = catalog;
        var span = catalog.AsSpan();
        var filtered = new List<PrecomputedProp>(span.Length);
        var lanternPreIndices = new List<int>(800);
        for (int i = 0; i < span.Length; i++)
        {
            ref readonly var p = ref span[i];
            // Retire legacy blocky Prop_VineTrellises inside the Clavau Helium vineyard envelope
            // so only the high-craft Helium clavau_vineyards terraces render there.
            if (p.Kind == SionPropKind.VineTrellisRow4m &&
                p.X >= 160f && p.X <= 640f &&
                p.Z >= -740f && p.Z <= -370f)
            {
                continue;
            }
            float sc = (p.Scale > 0.01f && float.IsFinite(p.Scale)) ? p.Scale : 1f;
            var basis = new Basis(Vector3.Up, p.YawRad);
            if ((p.Kind is SionPropKind.ValaisFlag13Star or SionPropKind.SionFlag2Star) && (p.VariantFlags & 0x80) != 0)
            {
                basis *= new Basis(Vector3.Back, -0.22f);
            }
            basis *= Basis.FromScale(new Vector3(sc, sc, sc));
            var pos = new Vector3(p.X, p.Y, p.Z);
            int lanternIdx = -1;
            if (p.Kind == SionPropKind.StreetLantern)
            {
                lanternIdx = lanternPreIndices.Count;
                lanternPreIndices.Add(filtered.Count);
            }
            filtered.Add(new PrecomputedProp
            {
                Kind = p.Kind,
                LanternIndex = lanternIdx,
                Scale = sc,
                Position = pos,
                WorldXform = new Transform3D(basis, pos),
                Phase = ((p.VariantFlags * 73 + i * 19) & 255) / 255f
            });
        }
        _precomputed = filtered.ToArray();
        _lanternPrecomputedIndices = lanternPreIndices.ToArray();
        _lanternStates = new byte[_lanternPrecomputedIndices.Length];
        _lanternVisibleSlots = new int[_lanternPrecomputedIndices.Length];
        Array.Fill(_lanternVisibleSlots, -1);
        _boundLanternDestruction = null;
        _syncedLanternRenderVersion = -1;
        DestroyedStreetLanternCount = 0;
        Invalidate();
    }

    private void RebuildBatches(Vector3 camPos, Vector2? camFwdXz)
    {
        for (int b = 0; b < _batches.Length; b++)
        {
            _batches[b].Indices.Clear();
        }
        if (_lanternVisibleSlots.Length > 0)
        {
            Array.Fill(_lanternVisibleSlots, -1);
        }

        const float trellisSq = TrellisMaxDistM * TrellisMaxDistM;
        const float lanternSq = LanternMaxDistM * LanternMaxDistM;
        const float civicSq = CivicMaxDistM * CivicMaxDistM;
        const float flagSq = FlagMaxDistM * FlagMaxDistM;

        for (int i = 0; i < _precomputed.Length; i++)
        {
            ref readonly var p = ref _precomputed[i];
            if (p.Kind == SionPropKind.StreetLantern &&
                (uint)p.LanternIndex < (uint)_lanternStates.Length &&
                _lanternStates[p.LanternIndex] == (byte)CuratedPropState.Destroyed)
            {
                continue;
            }
            float dx = p.Position.X - camPos.X;
            float dz = p.Position.Z - camPos.Z;
            float d2 = dx * dx + dz * dz;

            float maxSq = p.Kind switch
            {
                SionPropKind.VineTrellisRow4m => trellisSq,
                SionPropKind.StreetLantern => lanternSq,
                SionPropKind.ValaisFlag13Star or SionPropKind.SionFlag2Star => flagSq,
                _ => civicSq
            };
            if (d2 > maxSq)
            {
                continue;
            }

            if (camFwdXz.HasValue && d2 > FrustumCullMinDistSq)
            {
                float dot = dx * camFwdXz.Value.X + dz * camFwdXz.Value.Y;
                if (dot < 0f && dot * dot > d2 * FrustumRearConeCosSq)
                {
                    continue;
                }
            }

            int bIdx = (int)p.Kind;
            _batches[bIdx].Indices.Add(i);
            if (p.Kind is SionPropKind.ValaisFlag13Star or SionPropKind.SionFlag2Star)
            {
                _batches[6].Indices.Add(i);
            }
            else if (p.Kind == SionPropKind.PostAutoShelter)
            {
                _batches[7].Indices.Add(i);
            }
        }

        int totalVis = 0;
        for (int b = 0; b < _batches.Length; b++)
        {
            var batch = _batches[b];
            int cnt = batch.Indices.Count;
            if (b < 6)
            {
                totalVis += cnt;
            }
            if (cnt == 0)
            {
                batch.MultiMesh.InstanceCount = 0;
                batch.Instance.Visible = false;
                continue;
            }
            batch.MultiMesh.InstanceCount = cnt;
            bool useCustom = batch.MultiMesh.UseCustomData;
            bool isLanternBatch = b == (int)SionPropKind.StreetLantern;
            for (int j = 0; j < cnt; j++)
            {
                ref readonly var pr = ref _precomputed[batch.Indices[j]];
                batch.MultiMesh.SetInstanceTransform(j, pr.WorldXform);
                if (isLanternBatch && (uint)pr.LanternIndex < (uint)_lanternVisibleSlots.Length)
                {
                    _lanternVisibleSlots[pr.LanternIndex] = j;
                }
                if (useCustom)
                {
                    batch.MultiMesh.SetInstanceCustomData(j, new Color(0f, pr.Phase, 0f, 1f));
                }
            }
            batch.Instance.Visible = true;
        }
        VisiblePropCount = totalVis;
    }

    // -----------------------------------------------------------------------
    // Compact Procedural Prop Meshes (CW Godot cull_back winding + vertex colors)
    // -----------------------------------------------------------------------
    private sealed class MeshBuilder
    {
        public readonly List<Vector3> Pos = new(128);
        public readonly List<Vector3> Norm = new(128);
        public readonly List<Vector2> Uv = new(128);
        public readonly List<Color> Col = new(128);
        public readonly List<int> Idx = new(256);

        public void AddBox(Vector3 center, Vector3 size, Color col)
        {
            Vector3 h = size * 0.5f;
            Vector3[] p =
            {
                center + new Vector3(-h.X, -h.Y, -h.Z),
                center + new Vector3(+h.X, -h.Y, -h.Z),
                center + new Vector3(+h.X, +h.Y, -h.Z),
                center + new Vector3(-h.X, +h.Y, -h.Z),
                center + new Vector3(-h.X, -h.Y, +h.Z),
                center + new Vector3(+h.X, -h.Y, +h.Z),
                center + new Vector3(+h.X, +h.Y, +h.Z),
                center + new Vector3(-h.X, +h.Y, +h.Z),
            };
            // CW outward faces for Godot cull_back
            AddQuad(p[3], p[2], p[6], p[7], Vector3.Up, col);      // +Y
            AddQuad(p[0], p[4], p[5], p[1], Vector3.Down, col);    // -Y
            AddQuad(p[4], p[7], p[6], p[5], Vector3.Back, col);    // +Z
            AddQuad(p[0], p[1], p[2], p[3], Vector3.Forward, col); // -Z
            AddQuad(p[1], p[5], p[6], p[2], Vector3.Right, col);   // +X
            AddQuad(p[0], p[3], p[7], p[4], Vector3.Left, col);    // -X
        }

        public void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Color col, Vector2? uva = null, Vector2? uvc = null)
        {
            // Ensure CW winding facing along +n: in Godot right-handed CW front, (c-a) x (b-a) points along +n
            Vector3 faceN = (c - a).Cross(b - a);
            int v0 = Pos.Count;
            Vector2 t0 = uva ?? Vector2.Zero;
            Vector2 t2 = uvc ?? Vector2.One;
            Vector2 t1 = new(t2.X, t0.Y);
            Vector2 t3 = new(t0.X, t2.Y);

            Pos.Add(a); Pos.Add(b); Pos.Add(c); Pos.Add(d);
            Norm.Add(n); Norm.Add(n); Norm.Add(n); Norm.Add(n);
            Uv.Add(t0); Uv.Add(t1); Uv.Add(t2); Uv.Add(t3);
            Col.Add(col); Col.Add(col); Col.Add(col); Col.Add(col);

            if (faceN.Dot(n) >= 0f)
            {
                Idx.Add(v0); Idx.Add(v0 + 1); Idx.Add(v0 + 2);
                Idx.Add(v0); Idx.Add(v0 + 2); Idx.Add(v0 + 3);
            }
            else
            {
                Idx.Add(v0); Idx.Add(v0 + 2); Idx.Add(v0 + 1);
                Idx.Add(v0); Idx.Add(v0 + 3); Idx.Add(v0 + 2);
            }
        }

        public void AddTaperedPrism(Vector3 baseCenter, float height, float rBot, float rTop, int sides, Color col)
        {
            float y0 = baseCenter.Y;
            float y1 = baseCenter.Y + height;
            for (int i = 0; i < sides; i++)
            {
                float a0 = i * (2f * MathF.PI / sides);
                float a1 = (i + 1) * (2f * MathF.PI / sides);
                float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
                float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);
                var p0 = new Vector3(baseCenter.X + c0 * rBot, y0, baseCenter.Z + s0 * rBot);
                var p1 = new Vector3(baseCenter.X + c1 * rBot, y0, baseCenter.Z + s1 * rBot);
                var p2 = new Vector3(baseCenter.X + c1 * rTop, y1, baseCenter.Z + s1 * rTop);
                var p3 = new Vector3(baseCenter.X + c0 * rTop, y1, baseCenter.Z + s0 * rTop);
                float am = 0.5f * (a0 + a1);
                var n = new Vector3(MathF.Cos(am), (rBot - rTop) / MathF.Max(0.1f, height), MathF.Sin(am)).Normalized();
                AddQuad(p0, p3, p2, p1, n, col);
            }
        }

        public void AddBeam(Vector3 start, Vector3 end, float width, float height, Color col)
        {
            Vector3 dir = end - start;
            if (dir.LengthSquared() < 1e-8f) return;
            Vector3 fwd = dir.Normalized();
            Vector3 right = fwd.Cross(Vector3.Up);
            if (right.LengthSquared() < 1e-6f) right = Vector3.Right;
            else right = right.Normalized();
            Vector3 up = right.Cross(fwd).Normalized();

            Vector3 rx = right * (width * 0.5f);
            Vector3 uy = up * (height * 0.5f);

            Vector3 sBL = start - rx - uy, sBR = start + rx - uy, sTR = start + rx + uy, sTL = start - rx + uy;
            Vector3 eBL = end - rx - uy, eBR = end + rx - uy, eTR = end + rx + uy, eTL = end - rx + uy;

            AddQuad(sTL, sTR, eTR, eTL, up, col);
            AddQuad(sBL, eBL, eBR, sBR, -up, col);
            AddQuad(sBR, eBR, eTR, sTR, right, col);
            AddQuad(sBL, sTL, eTL, eBL, -right, col);
            AddQuad(sBL, sBR, sTR, sTL, -fwd, col);
            AddQuad(eBL, eTL, eTR, eBR, fwd, col);
        }

        public ArrayMesh ToArrayMesh()
        {
            var arr = new Godot.Collections.Array();
            arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = Pos.ToArray();
            arr[(int)Mesh.ArrayType.Normal] = Norm.ToArray();
            arr[(int)Mesh.ArrayType.TexUV] = Uv.ToArray();
            arr[(int)Mesh.ArrayType.Color] = Col.ToArray();
            arr[(int)Mesh.ArrayType.Index] = Idx.ToArray();
            var m = new ArrayMesh();
            m.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            return m;
        }
    }

    private static float VineHash(int a, int b)
    {
        uint h = (uint)(a * 374761393 + b * 668265263);
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0x00FFFFFFu) / 16777215f;
    }

    /// <summary>
    /// Procedural alpha-scissored late-autumn Valais grapevine (<c>Vitis vinifera</c>) leaf-spray
    /// cluster texture: 28 overlapping broad palmate/lobed vine leaves around gnarled shoot stems.
    /// </summary>
    private static ImageTexture BuildGrapevineLeafTexture(int n)
    {
        var rgba = new byte[n * n * 4];
        const int LeafCount = 28;
        var lx = new float[LeafCount];
        var ly = new float[LeafCount];
        var lRad = new float[LeafCount];
        var lAng = new float[LeafCount];
        var lTone = new float[LeafCount];
        var lWarm = new float[LeafCount];

        float golden = 2.39996323f;
        for (int i = 0; i < LeafCount; i++)
        {
            float t = (i + 0.5f) / LeafCount;
            float r = 0.06f + 0.34f * MathF.Sqrt(t);
            float ang = i * golden + (VineHash(i, 3) - 0.5f) * 0.5f;
            lx[i] = 0.50f + MathF.Cos(ang) * r * 1.05f;
            ly[i] = 0.50f + MathF.Sin(ang) * r * 0.96f;
            lRad[i] = 0.082f + 0.046f * VineHash(i, 7);
            lAng[i] = ang + (VineHash(i, 11) - 0.5f) * 1.2f;
            lTone[i] = 0.66f + 0.38f * VineHash(i, 17);
            lWarm[i] = VineHash(i, 23);
        }

        for (int y = 0; y < n; y++)
        {
            float v = (y + 0.5f) / n;
            for (int x = 0; x < n; x++)
            {
                float u = (x + 0.5f) / n;
                int idx = (y * n + x) * 4;

                float alpha = 0f;
                float bestZ = -1f;
                // Mipmap-safe neutral olive-ochre background color
                float rCol = 0.78f, gCol = 0.80f, bCol = 0.58f;

                // Woody vine shoot cane running diagonally across cluster
                float caneDist = MathF.Abs((u - 0.50f) * 0.45f + (v - 0.54f) * 0.89f - MathF.Sin(u * 8f) * 0.025f);
                if (u > 0.14f && u < 0.86f && caneDist < 0.014f)
                {
                    alpha = 1f;
                    bestZ = 0.10f;
                    rCol = 0.44f; gCol = 0.34f; bCol = 0.24f;
                }

                for (int i = 0; i < LeafCount; i++)
                {
                    float dx = u - lx[i];
                    float dy = v - ly[i];
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist > lRad[i] * 1.28f) continue;

                    // 5-lobed palmate grapevine leaf silhouette modulation
                    float theta = MathF.Atan2(dy, dx) - lAng[i];
                    float lobes = 0.80f + 0.22f * MathF.Cos(theta * 5.0f) + 0.08f * MathF.Cos(theta * 3.0f);
                    float effR = lRad[i] * lobes;
                    float nr = dist / MathF.Max(1e-4f, effR);
                    if (nr < 1.0f)
                    {
                        float cov = Math.Clamp((1.0f - nr) * 4.5f, 0f, 1f);
                        float vein = MathF.Pow(MathF.Max(0f, MathF.Cos(theta * 5.0f)), 4f) * (1.0f - nr);
                        float z = 0.2f + i * 0.02f + (1.0f - nr) * 0.15f;
                        if (z > bestZ || cov > alpha)
                        {
                            alpha = MathF.Max(alpha, cov);
                            bestZ = z;
                            float tone = lTone[i] * (0.86f + 0.18f * (1.0f - nr)) * (1.0f + 0.08f * vein);
                            // Dappled sunlit olive-green to warm golden-ochre leaf variation
                            rCol = Math.Clamp(tone * (0.94f + 0.18f * lWarm[i]), 0f, 1f);
                            gCol = Math.Clamp(tone * (1.02f - 0.06f * lWarm[i]), 0f, 1f);
                            bCol = Math.Clamp(tone * (0.76f - 0.10f * lWarm[i]), 0f, 1f);
                        }
                    }
                }

                rgba[idx + 0] = (byte)Math.Clamp((int)(rCol * 255f + 0.5f), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)(gCol * 255f + 0.5f), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)(bCol * 255f + 0.5f), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp((int)(alpha * 255f + 0.5f), 0, 255);
            }
        }

        var img = Image.CreateFromData(n, n, false, Image.Format.Rgba8, rgba);
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    private static ArrayMesh BuildVineTrellisMesh(Material woodMat, Material foliageMat)
    {
        var wood = new MeshBuilder();
        var stakeCol = new Color(0.28f, 0.22f, 0.16f);
        var trunkCol = new Color(0.22f, 0.16f, 0.11f);
        var wireCol = new Color(0.36f, 0.37f, 0.38f);

        // Weathered wooden trellis stakes aligned along contour (+X), embedded 0.25m into slope
        foreach (float sx in new[] { -1.85f, 0.0f, +1.85f })
        {
            wood.AddBox(new Vector3(sx, 0.34f, 0f), new Vector3(0.055f, 1.18f, 0.055f), stakeCol);
        }
        // Galvanized Guyot training wires
        wood.AddBox(new Vector3(0f, 0.42f, 0f), new Vector3(3.75f, 0.018f, 0.018f), wireCol);
        wood.AddBox(new Vector3(0f, 0.76f, 0f), new Vector3(3.75f, 0.018f, 0.018f), wireCol);

        // 5 gnarled Valais vine stocks (woody trunk + horizontal Guyot fruiting cane)
        float[] stockX = { -1.44f, -0.72f, 0.0f, +0.72f, +1.44f };
        for (int s = 0; s < stockX.Length; s++)
        {
            float x = stockX[s];
            float leanZ = (VineHash(s, 5) - 0.5f) * 0.05f;
            wood.AddBox(new Vector3(x, 0.18f, leanZ), new Vector3(0.055f, 0.56f, 0.055f), trunkCol);
            wood.AddBox(new Vector3(x + 0.16f, 0.44f, leanZ * 0.5f), new Vector3(0.54f, 0.035f, 0.038f), trunkCol);
        }

        // Organic, sunlit late-autumn Valais grapevine leaf-spray canopy (Surface 1, alpha-scissored)
        var foliage = new MeshBuilder();
        Color[] autumnPalette =
        {
            new Color(0.38f, 0.45f, 0.19f), // sunlit Valais vine olive-green
            new Color(0.49f, 0.50f, 0.20f), // warm golden-olive
            new Color(0.60f, 0.48f, 0.19f), // late-autumn Valais amber-gold
            new Color(0.30f, 0.37f, 0.16f), // deep shaded vine leaf
            new Color(0.54f, 0.36f, 0.17f), // russet-bronze autumn accent
        };

        const int ClusterCount = 46;
        for (int i = 0; i < ClusterCount; i++)
        {
            float t = (i + 0.5f) / ClusterCount;
            float h1 = VineHash(i, 13);
            float h2 = VineHash(i, 29);
            float h3 = VineHash(i, 47);
            float h4 = VineHash(i, 71);

            float cx = -1.78f + t * 3.56f + (h1 - 0.5f) * 0.18f;
            // Undulating organic top profile peaking gently over the 5 vine stocks
            float stockWave = 0.5f + 0.5f * MathF.Cos(cx * 4.35f);
            float cy = 0.48f + h2 * (0.46f + 0.22f * stockWave);
            float cz = (h3 - 0.5f) * 0.38f;
            var center = new Vector3(cx, cy, cz);

            float sz = 0.40f + 0.26f * h4;
            float hw = sz * 0.55f;
            float hh = sz * 0.50f;

            // Alternate along-row, oblique, and sun-catching canopy orientations
            float yaw = (i % 3) switch
            {
                0 => (h1 - 0.5f) * 0.55f,             // facing front/back of terrace row
                1 => 1.5707963f + (h2 - 0.5f) * 0.7f, // cross-row depth fill
                _ => 0.78f + (h3 - 0.5f) * 1.1f       // oblique sunlit shoots
            };
            float pitch = (h4 - 0.45f) * 0.85f;
            var right = new Vector3(MathF.Cos(yaw), MathF.Sin(pitch) * 0.36f, MathF.Sin(yaw)).Normalized();
            var up = new Vector3(-MathF.Sin(yaw) * MathF.Sin(pitch) * 0.42f, MathF.Cos(pitch) * 0.86f + 0.22f, MathF.Cos(yaw) * MathF.Sin(pitch) * 0.42f).Normalized();

            // Upward + outward hemisphere-biased normal so alpine sun illuminates leaf clusters softly
            var outZ = cz >= 0f ? Vector3.Back : Vector3.Forward;
            var nBase = (Vector3.Up * 0.76f + outZ * 0.42f + right * ((h1 - 0.5f) * 0.25f)).Normalized();

            // Upper sunlit shoots lean warmer golden-amber; lower interior clusters stay richer olive
            int palIdx = cy > 0.86f
                ? (h3 > 0.58f ? 2 : (h3 > 0.22f ? 1 : 4))
                : (cy < 0.62f ? (h2 > 0.45f ? 3 : 0) : (h4 > 0.65f ? 1 : 0));
            var col = autumnPalette[palIdx];
            float shade = 0.84f + 0.26f * Math.Clamp((cy - 0.42f) / 0.72f, 0f, 1f);
            col = new Color(col.R * shade, col.G * shade, col.B * shade, 1f);

            float u0 = (i & 1) == 0 ? 0f : 1f;
            float u1 = 1f - u0;
            int vBase = foliage.Pos.Count;
            foliage.Pos.Add(center - right * hw - up * hh);
            foliage.Pos.Add(center + right * hw - up * hh);
            foliage.Pos.Add(center + right * hw + up * hh);
            foliage.Pos.Add(center - right * hw + up * hh);

            foliage.Norm.Add(nBase); foliage.Norm.Add(nBase); foliage.Norm.Add(nBase); foliage.Norm.Add(nBase);
            foliage.Uv.Add(new Vector2(u0, 1f));
            foliage.Uv.Add(new Vector2(u1, 1f));
            foliage.Uv.Add(new Vector2(u1, 0f));
            foliage.Uv.Add(new Vector2(u0, 0f));
            foliage.Col.Add(col); foliage.Col.Add(col); foliage.Col.Add(col); foliage.Col.Add(col);

            foliage.Idx.Add(vBase + 0); foliage.Idx.Add(vBase + 1); foliage.Idx.Add(vBase + 2);
            foliage.Idx.Add(vBase + 0); foliage.Idx.Add(vBase + 2); foliage.Idx.Add(vBase + 3);
        }

        var mesh = wood.ToArrayMesh();
        mesh.SurfaceSetMaterial(0, woodMat);

        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = foliage.Pos.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = foliage.Norm.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = foliage.Uv.ToArray();
        arr[(int)Mesh.ArrayType.Color] = foliage.Col.ToArray();
        arr[(int)Mesh.ArrayType.Index] = foliage.Idx.ToArray();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        mesh.SurfaceSetMaterial(1, foliageMat);
        return mesh;
    }

    private static ArrayMesh BuildMailboxMesh()
    {
        var mb = new MeshBuilder();
        var postDark = new Color(0.18f, 0.19f, 0.21f);
        var swissYellow = new Color(0.96f, 0.76f, 0.14f);
        mb.AddBox(new Vector3(0f, 0.22f, 0f), new Vector3(0.14f, 0.50f, 0.14f), postDark);
        mb.AddBox(new Vector3(0f, 0.82f, 0f), new Vector3(0.42f, 0.72f, 0.36f), swissYellow);
        mb.AddBox(new Vector3(0f, 1.02f, 0.19f), new Vector3(0.28f, 0.06f, 0.02f), postDark);
        return mb.ToArrayMesh();
    }

    private static ArrayMesh BuildShelterMesh()
    {
        var mb = new MeshBuilder();
        var concretePlinth = new Color(0.42f, 0.41f, 0.39f);
        var bronzeDark = new Color(0.17f, 0.16f, 0.15f);
        var kickBeige = new Color(0.56f, 0.52f, 0.45f);
        var roofTan = new Color(0.68f, 0.64f, 0.57f);
        var postYellow = new Color(0.95f, 0.74f, 0.10f);
        var totemBlack = new Color(0.11f, 0.12f, 0.14f);
        var paperLight = new Color(0.82f, 0.81f, 0.77f);
        var benchWood = new Color(0.46f, 0.30f, 0.17f);

        // Concrete curb plinth (embedded -0.10m into sidewalk so sloped grades stay grounded)
        mb.AddBox(new Vector3(0f, -0.01f, -0.02f), new Vector3(3.38f, 0.18f, 1.32f), concretePlinth);

        // Charcoal-bronze outer corner pillars + side-return front mullions + 2 rear intermediate mullions (3 rear bays)
        mb.AddBox(new Vector3(-1.58f, 1.24f, -0.58f), new Vector3(0.09f, 2.34f, 0.09f), bronzeDark);
        mb.AddBox(new Vector3(+1.58f, 1.24f, -0.58f), new Vector3(0.09f, 2.34f, 0.09f), bronzeDark);
        mb.AddBox(new Vector3(-1.58f, 1.24f, +0.34f), new Vector3(0.07f, 2.34f, 0.07f), bronzeDark);
        mb.AddBox(new Vector3(+1.58f, 1.24f, +0.34f), new Vector3(0.07f, 2.34f, 0.07f), bronzeDark);
        mb.AddBox(new Vector3(-0.52f, 1.24f, -0.58f), new Vector3(0.06f, 2.30f, 0.06f), bronzeDark);
        mb.AddBox(new Vector3(+0.52f, 1.24f, -0.58f), new Vector3(0.06f, 2.30f, 0.06f), bronzeDark);

        // Horizontal glazing transoms (top & kick-rail) and lower beige kick-panels (y=0.08..0.46)
        mb.AddBox(new Vector3(0f, 2.32f, -0.58f), new Vector3(3.20f, 0.07f, 0.07f), bronzeDark);
        mb.AddBox(new Vector3(0f, 0.46f, -0.58f), new Vector3(3.20f, 0.05f, 0.07f), bronzeDark);
        mb.AddBox(new Vector3(0f, 0.27f, -0.58f), new Vector3(3.10f, 0.36f, 0.05f), kickBeige);
        mb.AddBox(new Vector3(-1.58f, 0.27f, -0.12f), new Vector3(0.05f, 0.36f, 0.88f), kickBeige);
        mb.AddBox(new Vector3(+1.58f, 0.27f, -0.12f), new Vector3(0.05f, 0.36f, 0.88f), kickBeige);
        mb.AddBox(new Vector3(-1.58f, 0.46f, -0.12f), new Vector3(0.07f, 0.05f, 0.94f), bronzeDark);
        mb.AddBox(new Vector3(+1.58f, 0.46f, -0.12f), new Vector3(0.07f, 0.05f, 0.94f), bronzeDark);

        // PostAuto timetable vitrine mounted in left rear bay
        mb.AddBox(new Vector3(-1.05f, 1.36f, -0.53f), new Vector3(0.70f, 0.92f, 0.06f), bronzeDark);
        mb.AddBox(new Vector3(-1.05f, 1.32f, -0.495f), new Vector3(0.60f, 0.72f, 0.02f), paperLight);
        mb.AddBox(new Vector3(-1.05f, 1.72f, -0.495f), new Vector3(0.60f, 0.10f, 0.02f), postYellow);

        // Warm timber slatted bench (center-right) + bronze leg supports
        mb.AddBox(new Vector3(+0.30f, 0.48f, -0.34f), new Vector3(1.92f, 0.045f, 0.11f), benchWood);
        mb.AddBox(new Vector3(+0.30f, 0.48f, -0.20f), new Vector3(1.92f, 0.045f, 0.11f), benchWood);
        mb.AddBox(new Vector3(+0.30f, 0.48f, -0.06f), new Vector3(1.92f, 0.045f, 0.11f), benchWood);
        mb.AddBox(new Vector3(-0.35f, 0.28f, -0.20f), new Vector3(0.06f, 0.38f, 0.36f), bronzeDark);
        mb.AddBox(new Vector3(+0.95f, 0.28f, -0.20f), new Vector3(0.06f, 0.38f, 0.36f), bronzeDark);

        // Cantilevered bronze canopy fascia + ribbed light-tan underside + Swiss PostAuto yellow front header band
        mb.AddBox(new Vector3(0f, 2.41f, +0.04f), new Vector3(3.44f, 0.10f, 1.56f), bronzeDark);
        mb.AddBox(new Vector3(0f, 2.35f, +0.04f), new Vector3(3.26f, 0.03f, 1.40f), roofTan);
        mb.AddBox(new Vector3(0f, 2.42f, +0.83f), new Vector3(3.40f, 0.11f, 0.035f), postYellow);

        // Standing Swiss PostAuto / Bus Sion stop totem pole + yellow/black bus sign + timetable case
        mb.AddBox(new Vector3(+1.98f, 1.18f, +0.26f), new Vector3(0.08f, 2.56f, 0.08f), bronzeDark);
        mb.AddBox(new Vector3(+1.98f, 2.22f, +0.26f), new Vector3(0.42f, 0.48f, 0.05f), totemBlack);
        mb.AddBox(new Vector3(+1.98f, 2.18f, +0.29f), new Vector3(0.36f, 0.32f, 0.015f), postYellow);
        mb.AddBox(new Vector3(+1.98f, 2.18f, +0.23f), new Vector3(0.36f, 0.32f, 0.015f), postYellow);
        mb.AddBox(new Vector3(+1.98f, 1.40f, +0.26f), new Vector3(0.28f, 0.40f, 0.06f), bronzeDark);
        mb.AddBox(new Vector3(+1.98f, 1.40f, +0.295f), new Vector3(0.22f, 0.32f, 0.012f), paperLight);
        return mb.ToArrayMesh();
    }

    private static ArrayMesh BuildShelterGlassMesh()
    {
        var mb = new MeshBuilder();
        var white = Colors.White;

        // 3 clear tempered rear glass panes (between mullions at x=-1.58, -0.52, +0.52, +1.58; y=0.48..2.29)
        float[] bayX0 = { -1.53f, -0.49f, +0.55f };
        float[] bayX1 = { -0.55f, +0.49f, +1.53f };
        for (int b = 0; b < 3; b++)
        {
            mb.AddQuad(
                new Vector3(bayX0[b], 0.48f, -0.58f),
                new Vector3(bayX0[b], 2.29f, -0.58f),
                new Vector3(bayX1[b], 2.29f, -0.58f),
                new Vector3(bayX1[b], 0.48f, -0.58f),
                Vector3.Back,
                white);
        }

        // 2 narrow side-return clear glass panes (x=+/-1.58, z=-0.53..+0.30, y=0.48..2.29)
        mb.AddQuad(
            new Vector3(-1.58f, 0.48f, -0.53f),
            new Vector3(-1.58f, 2.29f, -0.53f),
            new Vector3(-1.58f, 2.29f, +0.30f),
            new Vector3(-1.58f, 0.48f, +0.30f),
            Vector3.Left,
            white);
        mb.AddQuad(
            new Vector3(+1.58f, 0.48f, +0.30f),
            new Vector3(+1.58f, 2.29f, +0.30f),
            new Vector3(+1.58f, 2.29f, -0.53f),
            new Vector3(+1.58f, 0.48f, -0.53f),
            Vector3.Right,
            white);

        return mb.ToArrayMesh();
    }

    private static ArrayMesh BuildLanternMesh()
    {
        var mb = new MeshBuilder();
        var ironDark = new Color(0.15f, 0.16f, 0.18f);
        var ironCollar = new Color(0.20f, 0.21f, 0.23f);
        var anodizedAlum = new Color(0.58f, 0.60f, 0.63f);
        // Abandoned Sion municipal lanterns remain unpowered frosted diffuser glass (clean daylight silhouette)
        var frostedDiffuser = new Color(0.72f, 0.76f, 0.80f);

        // Tapered octagonal architectural Sion streetlamp mast + base plinth collar + mast-head cap
        mb.AddTaperedPrism(new Vector3(0f, -0.15f, 0f), 0.70f, 0.105f, 0.085f, 8, ironCollar);
        mb.AddTaperedPrism(new Vector3(0f, 0.55f, 0f), 4.20f, 0.080f, 0.052f, 8, ironDark);
        mb.AddTaperedPrism(new Vector3(0f, 4.72f, 0f), 0.10f, 0.064f, 0.056f, 8, ironCollar);

        // Swept curved outreach arm (z=0..1.15 m, y=4.75..5.10 m, 0.09x0.10 m cross-section)
        mb.AddBeam(new Vector3(0f, 4.75f, 0.00f), new Vector3(0f, 4.91f, 0.38f), 0.09f, 0.10f, ironDark);
        mb.AddBeam(new Vector3(0f, 4.91f, 0.38f), new Vector3(0f, 5.03f, 0.78f), 0.09f, 0.10f, ironDark);
        mb.AddBeam(new Vector3(0f, 5.03f, 0.78f), new Vector3(0f, 5.10f, 1.15f), 0.09f, 0.10f, ironDark);

        // Dark mounting collar + sculpted Swiss cobrahead anodized-aluminum housing (0.38x0.16x0.72 m)
        mb.AddBox(new Vector3(0f, 5.10f, 1.12f), new Vector3(0.15f, 0.11f, 0.18f), ironCollar);
        mb.AddBox(new Vector3(0f, 5.08f, 1.44f), new Vector3(0.38f, 0.09f, 0.72f), anodizedAlum);
        mb.AddBox(new Vector3(0f, 5.145f, 1.45f), new Vector3(0.30f, 0.07f, 0.60f), anodizedAlum);

        // Visible frosted diffuser glass underside (0.30x0.06x0.54 m)
        mb.AddBox(new Vector3(0f, 5.025f, 1.46f), new Vector3(0.30f, 0.06f, 0.54f), frostedDiffuser);
        return mb.ToArrayMesh();
    }

    private static ArrayMesh BuildFlagpoleMesh(float heightM)
    {
        var mb = new MeshBuilder();
        var poleCol = new Color(0.76f, 0.78f, 0.82f);
        var finialCol = new Color(0.95f, 0.78f, 0.22f);
        mb.AddBox(new Vector3(0f, heightM * 0.5f - 0.15f, 0f), new Vector3(0.10f, heightM + 0.30f, 0.10f), poleCol);
        mb.AddBox(new Vector3(0f, heightM + 0.08f, 0f), new Vector3(0.18f, 0.18f, 0.18f), finialCol);
        return mb.ToArrayMesh();
    }

    private static ArrayMesh BuildFlagClothMesh(float widthM, float heightM, float baseY)
    {
        const int nx = 12;
        const int ny = 6;
        var pos = new List<Vector3>((nx + 1) * (ny + 1));
        var norm = new List<Vector3>((nx + 1) * (ny + 1));
        var uv = new List<Vector2>((nx + 1) * (ny + 1));
        var idx = new List<int>(nx * ny * 6);

        for (int iy = 0; iy <= ny; iy++)
        {
            float v = iy / (float)ny;
            float y = baseY + v * heightM;
            for (int ix = 0; ix <= nx; ix++)
            {
                float u = ix / (float)nx;
                float x = 0.05f + u * widthM;
                pos.Add(new Vector3(x, y, 0f));
                norm.Add(Vector3.Back);
                uv.Add(new Vector2(u, v));
            }
        }

        int stride = nx + 1;
        for (int iy = 0; iy < ny; iy++)
        {
            for (int ix = 0; ix < nx; ix++)
            {
                int i00 = iy * stride + ix;
                int i10 = i00 + 1;
                int i01 = i00 + stride;
                int i11 = i01 + 1;
                idx.Add(i00); idx.Add(i01); idx.Add(i11);
                idx.Add(i00); idx.Add(i11); idx.Add(i10);
            }
        }

        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var m = new ArrayMesh();
        m.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return m;
    }
}
