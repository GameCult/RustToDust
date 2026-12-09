using System;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Live 3D hangar turntable preview active ONLY while on <see cref="ClientScreenMode.MainMenu"/>
/// with <see cref="MainMenu.IsCustomizePanelOpen"/> == <c>true</c>.
/// Shares <see cref="ArenaRenderer.AssetCache"/> (0 extra GLB loads) and renders the selected
/// chassis, equipped dorsal/shoulder bolt-ons, livery, and half-scale drop pod into one
/// lightweight <see cref="MultiMeshPartPool"/>.
/// </summary>
public sealed partial class CosmeticPreviewRig : Node3D
{
    private const float TurntableYawSpeedRad = 0.42f;
    private const float DefaultStartYawRad = 0.62f;

    private VehicleAssetCache? _assetCache;
    private MultiMeshPartPool _partPool = null!;
    private Node3D _rigRoot = null!;
    private OmniLight3D _keyLight = null!;
    private VehicleVisualInstance? _activeVisual;
    private string _activeChassisId = string.Empty;
    private CosmeticLoadout _cosmetics = CosmeticLoadout.Default;
    private float _yawRad = DefaultStartYawRad;
    private bool _active;

    public MultiMeshPartPool PartPool => _partPool;
    public VehicleVisualInstance? ActiveVisual => _activeVisual;
    public string ActiveChassisId => _activeChassisId;
    public bool IsPreviewActive => _active;

    public override void _Ready()
    {
        Visible = false;
        _rigRoot = new Node3D
        {
            Name = "PreviewActorRoot",
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
        };
        AddChild(_rigRoot);

        _partPool = new MultiMeshPartPool { Name = "PreviewPartPool" };
        AddChild(_partPool);

        // Subtle camera-local fill light so metallic liveries & brass bolt-ons read cleanly
        // regardless of Sion orbit sun angle. Disabled whenever the preview is inactive.
        _keyLight = new OmniLight3D
        {
            Name = "PreviewKeyLight",
            LightColor = new Color(1.0f, 0.96f, 0.90f),
            LightEnergy = 2.4f,
            OmniRange = 45f,
            OmniAttenuation = 1.1f,
            ShadowEnabled = false,
            Visible = false
        };
        AddChild(_keyLight);
    }

    public void BindAssetCache(VehicleAssetCache cache)
    {
        _assetCache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    public void SetPreviewState(string chassisId, CosmeticLoadout? cosmetics)
    {
        string nextChassis = string.IsNullOrWhiteSpace(chassisId) ? Catalog.Paladin.Id : chassisId.Trim();
        CosmeticLoadout safeCosmetics = CosmeticCatalog.Sanitize(cosmetics);
        _cosmetics = safeCosmetics;

        if (!string.Equals(_activeChassisId, nextChassis, StringComparison.OrdinalIgnoreCase))
        {
            _activeChassisId = nextChassis;
            RebuildVisualIfBound();
        }
        else if (_activeVisual is not null && !Equals(_activeVisual.AppliedCosmetics, safeCosmetics))
        {
            _activeVisual.ApplyCosmetics(safeCosmetics);
        }
    }

    public void SetTurntableYaw(float yawRad)
    {
        _yawRad = yawRad;
    }

    public void Deactivate()
    {
        if (!_active && !Visible)
        {
            return;
        }
        _active = false;
        Visible = false;
        if (_keyLight is not null)
        {
            _keyLight.Visible = false;
        }
        _partPool?.ClearAll();
    }

    public void UpdatePreview(Camera3D? camera, float dt, string chassisId, CosmeticLoadout? cosmetics)
    {
        if (camera is null || !camera.IsInsideTree() || _assetCache is null)
        {
            Deactivate();
            return;
        }

        _active = true;
        Visible = true;
        _keyLight.Visible = true;

        SetPreviewState(chassisId, cosmetics);
        if (_activeVisual is null)
        {
            return;
        }

        _yawRad += Math.Clamp(dt, 0f, 0.1f) * TurntableYawSpeedRad;
        if (_yawRad > MathF.Tau)
        {
            _yawRad -= MathF.Tau;
        }

        ChassisSpec spec = Catalog.ChassisById.TryGetValue(_activeVisual.ChassisId, out ChassisSpec? found)
            ? found
            : Catalog.Paladin;

        Vector2 vpSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        float vpW = MathF.Max(640f, vpSize.X);
        float vpH = MathF.Max(360f, vpSize.Y);
        float aspect = vpW / vpH;

        // Open right hangar strip clear of mm_panel (48 + 410) + gap (22) + mm_customize_panel (420) = 900px
        const float drawerRightPx = 900f;
        float openCenterPx = vpW > drawerRightPx + 140f
            ? (drawerRightPx + vpW) * 0.5f
            : vpW * 0.78f;
        float ndcX = Math.Clamp((openCenterPx / vpW) * 2f - 1f, 0.38f, 0.76f);
        float ndcY = 0.06f;

        float halfHeight = MathF.Max(0.85f, spec.HalfHeight);
        float halfSpan = MathF.Max(halfHeight, MathF.Max(spec.HalfWidth, spec.HalfLength) * 1.15f);
        float vFovRad = Mathf.DegToRad(Math.Clamp(camera.Fov, 35f, 80f));
        float tanHalfV = MathF.Tan(vFovRad * 0.5f);
        float tanHalfH = tanHalfV * aspect;

        // Frame mech heroically inside the open right viewport strip without clipping into the drawer
        float openHalfNdcX = MathF.Max(0.18f, 1.0f - ndcX - 0.03f);
        float distForWidth = (halfSpan * 1.35f) / MathF.Max(0.12f, tanHalfH * openHalfNdcX);
        float distForHeight = MathF.Max(halfHeight * 3.8f, 9.5f);
        float dist = MathF.Max(distForHeight, distForWidth);

        Transform3D camXf = camera.GlobalTransform;
        Vector3 camPos = camXf.Origin;
        Vector3 camRight = camXf.Basis.X.Normalized();
        Vector3 camUp = camXf.Basis.Y.Normalized();
        Vector3 camFwd = (-camXf.Basis.Z).Normalized();

        float rightOffset = dist * tanHalfH * ndcX;
        float upOffset = dist * tanHalfV * ndcY;

        Vector3 mechWorldPos = camPos + camFwd * dist + camRight * rightOffset + camUp * upOffset;

        // Build an upright world-ish basis facing the camera slightly pitched down so dorsal crests are clearly readable
        Vector3 flatFwd = new Vector3(-camFwd.X, 0f, -camFwd.Z);
        if (flatFwd.LengthSquared() < 1e-4f)
        {
            flatFwd = Vector3.Back;
        }
        flatFwd = flatFwd.Normalized();
        Basis faceCamBasis = Basis.LookingAt(-flatFwd, Vector3.Up);
        Basis turntableBasis = faceCamBasis * new Basis(Vector3.Up, _yawRad);
        _activeVisual.Root.GlobalTransform = new Transform3D(turntableBasis, mechWorldPos);
        _activeVisual.Root.Visible = true;
        _activeVisual.SetLodState(useStaticLod: false, castShadows: false);

        // Place camera-local fill light slightly above and to the front-left of the mech
        _keyLight.GlobalPosition = mechWorldPos - camFwd * (halfSpan * 2.2f) + camUp * (halfHeight * 1.8f) - camRight * (halfSpan * 1.1f);
        _keyLight.OmniRange = MathF.Max(30f, dist * 1.8f);

        _partPool.BeginFrame(camera);
        _activeVisual.SubmitToPool(_partPool);

        // Render a half-scale preview DropPod neatly below the mech inside the same right hangar bay
        VehicleAssetCache.DropPodTemplate podTpl = _assetCache.GetOrLoadDropPod();
        float podDist = MathF.Max(11.5f, dist * 0.92f);
        float podNdcY = -0.58f;
        Vector3 podPos = camPos
            + camFwd * podDist
            + camRight * (podDist * tanHalfH * ndcX)
            + camUp * (podDist * tanHalfV * podNdcY);
        float podScale = Math.Clamp(podDist * 0.036f, 0.44f, 0.72f);
        Basis podBasis = faceCamBasis
            * new Basis(Vector3.Up, -_yawRad * 0.75f + 0.4f)
            * new Basis(Vector3.Right, Mathf.DegToRad(14f))
            * Basis.FromScale(Vector3.One * podScale);
        Transform3D podXf = new(podBasis, podPos);

        float podRole = CosmeticCatalog.ResolvePodRoleIndex(_cosmetics, fallbackRoleIndex: 0f);
        Color podCustom = new(0f, 0.04f, podRole, 1f);
        _partPool.Submit(podTpl.CoreMesh, in podXf, in podCustom, wantsShadow: false);
        for (int p = 0; p < 4; p++)
        {
            Transform3D petalXf = podXf * podTpl.PetalLocalTransforms[p];
            _partPool.Submit(podTpl.PetalMesh, in petalXf, in podCustom, wantsShadow: false);
        }

        _partPool.EndFrame();
    }

    private void RebuildVisualIfBound()
    {
        if (_activeVisual is not null)
        {
            if (GodotObject.IsInstanceValid(_activeVisual.Root))
            {
                _activeVisual.Root.QueueFree();
            }
            _activeVisual = null;
        }

        if (_assetCache is null || string.IsNullOrWhiteSpace(_activeChassisId))
        {
            return;
        }

        ChassisSpec spec = Catalog.ChassisById.TryGetValue(_activeChassisId, out ChassisSpec? found)
            ? found
            : Catalog.Paladin;

        var instance = VehicleVisualInstance.Create(
            _assetCache,
            spec.Id,
            VehicleVisualRole.Player,
            visualScale: 1.0f,
            targetHalfHeight: spec.HalfHeight,
            cosmetics: _cosmetics);
        var previewGrid = Catalog.CreateWithDefaultLoadout(spec);
        instance.SyncMountedGear(previewGrid);
        _rigRoot.AddChild(instance.Root);
        _activeVisual = instance;
    }
}
