using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders all 20 destructible Sion Imperial corner floodlight towers (<c>imperial_floodlight_tower.glb</c>),
/// animates hinged <c>UpperTrussHead</c> collapses, manages tier-capped pooled <see cref="SpotLight3D"/>s
/// (strictly <c>LightVolumetricFogEnergy = 0f</c>), and drives analytic depth-occluded volumetric beam cones
/// (<c>floodlight_beam_cone.gdshader</c>) gated by night/storm activation.
/// </summary>
public partial class FloodlightRenderer : Node3D
{
    public const float ConeLengthM = 42.0f;
    public const float ConeTipRadiusM = 0.85f;
    public const float ConeEndRadiusM = 15.5f;
    public const float HoodPitchDeg = 34.0f;
    public const float CollapseDurationSec = 0.85f;
    public const float CollapseFinalAngleDeg = 81.0f;
    private const int MaxPoolSpotlights = 14;

    private static readonly Color FloodlightColor = new(0.82f, 0.91f, 1.00f);

    private sealed class TowerVisual
    {
        public ushort TowerId;
        public SionFloodlightPlacement Placement;
        public Node3D Root = null!;
        public MeshInstance3D Pedestal = null!;
        public Node3D HingePivot = null!;
        public MeshInstance3D UpperHead = null!;
        public MeshInstance3D LampGlass = null!;
        public MeshInstance3D BeamCone = null!;
        public FloodlightState LastState;
        public float CollapseAnimTime;
        public bool AnimatingCollapse;
        public float CollapseYaw;
    }

    private readonly List<TowerVisual> _towers = new(24);
    private readonly List<(int TowerIndex, float DistSq)> _candidateSort = new(24);
    private readonly SpotLight3D[] _spotPool = new SpotLight3D[MaxPoolSpotlights];

    private SionFloodlightCatalog? _boundCatalog;
    private SionFloodlightDestructionState? _boundDestruction;
    private TerrainQuality _quality = TerrainQuality.High;
    private float _nightFactor;
    private float _overcastDim;
    private float _fogMix;
    private float _precipitation;
    private float _stormDarkness;
    private float _lastActivation = -1f;
    private int _syncedRenderVersion = -1;

    private ArrayMesh? _pedestalMesh;
    private ArrayMesh? _upperHeadMesh;
    private ArrayMesh? _lampGlassMesh;
    private ArrayMesh? _beamConeMesh;
    private ShaderMaterial? _beamConeMat;
    private StandardMaterial3D? _litGlassMat;
    private StandardMaterial3D? _deadGlassMat;
    private bool _assetsLoaded;

    public bool LoadedFromGlb { get; private set; }
    public int TowerCount => _towers.Count;
    public int ActiveSpotlightCount { get; private set; }
    public int ActiveShadowSpotlightCount { get; private set; }
    public int ActiveBeamConeCount { get; private set; }
    public float CurrentActivation { get; private set; }

    public bool AllSpotlightsHaveZeroVolumetricFogEnergy
    {
        get
        {
            for (int i = 0; i < _spotPool.Length; i++)
            {
                if (_spotPool[i] is not null && _spotPool[i].LightVolumetricFogEnergy != 0f)
                {
                    return false;
                }
            }
            return true;
        }
    }

    public static float ComputeActivation(float nightFactor, float stormDarkness) =>
        FloodlightLightingMath.ComputeActivation(nightFactor, stormDarkness);

    public static (int PoolCount, int ShadowCount, float MaxBeamDistM) GetQualityBudget(TerrainQuality quality) =>
        quality switch
        {
            TerrainQuality.Medium => (4, 0, 220f),
            TerrainQuality.Ultra => (14, 6, 450f),
            _ => (8, 2, 360f)
        };

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public void EnsureInitialized()
    {
        if (_assetsLoaded)
        {
            return;
        }
        _assetsLoaded = true;

        LoadTowerMeshes();
        _beamConeMesh = BuildTruncatedConeMesh(ConeLengthM, ConeTipRadiusM, ConeEndRadiusM, radialSegs: 20);

        Shader? beamShader = GD.Load<Shader>("res://floodlight_beam_cone.gdshader");
        if (beamShader is not null)
        {
            _beamConeMat = new ShaderMaterial { Shader = beamShader };
            _beamConeMat.SetShaderParameter("cone_length", ConeLengthM);
            _beamConeMat.SetShaderParameter("cone_r0", ConeTipRadiusM);
            _beamConeMat.SetShaderParameter("cone_r1", ConeEndRadiusM);
            _beamConeMat.SetShaderParameter("beam_color", new Vector3(FloodlightColor.R, FloodlightColor.G, FloodlightColor.B));
            _beamConeMat.SetShaderParameter("lighting_env", Vector4.Zero);
            _beamConeMat.SetShaderParameter("activation", 0f);
            _beamConeMat.SetShaderParameter("max_beam_dist", GetQualityBudget(_quality).MaxBeamDistM);
        }

        _litGlassMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.86f, 0.94f, 1.0f),
            Roughness = 0.12f,
            Metallic = 0.05f,
            EmissionEnabled = true,
            Emission = FloodlightColor,
            EmissionEnergyMultiplier = 4.2f
        };
        _deadGlassMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.14f, 0.16f, 0.18f),
            Roughness = 0.72f,
            Metallic = 0.10f,
            EmissionEnabled = false
        };

        for (int i = 0; i < _spotPool.Length; i++)
        {
            var spot = new SpotLight3D
            {
                Name = $"PooledFloodlightSpot_{i:00}",
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false,
                LightColor = FloodlightColor,
                LightEnergy = 0f,
                LightSpecular = 0.85f,
                LightVolumetricFogEnergy = 0f, // HARD INVARIANT: zero froxel ghosting; beams come exclusively from analytic shader
                SpotRange = 78f,
                SpotAngle = 40f,
                SpotAttenuation = 1.35f,
                ShadowEnabled = false,
                ShadowBias = 0.08f,
                ShadowNormalBias = 1.4f,
                ShadowBlur = 1.3f
            };
            AddChild(spot);
            _spotPool[i] = spot;
        }
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        if (settings is null)
        {
            return;
        }
        _quality = settings.TerrainQuality;
        if (_beamConeMat is not null)
        {
            _beamConeMat.SetShaderParameter("max_beam_dist", GetQualityBudget(_quality).MaxBeamDistM);
        }
    }

    public void SetAtmosphereLighting(float nightFactor, WeatherState? weather)
    {
        _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        if (weather is not null)
        {
            _overcastDim = FloodlightLightingMath.ComputeOvercastDim(weather);
            _fogMix = Math.Clamp((weather.ValleyFogDensity - 0.12f) / 0.88f, 0f, 1f);
            _precipitation = Math.Clamp(weather.PrecipitationIntensity, 0f, 1f);
            _stormDarkness = FloodlightLightingMath.ComputeStormDarkness(weather);
        }
        else
        {
            _overcastDim = 1.0f;
            _fogMix = 0f;
            _precipitation = 0f;
            _stormDarkness = 0f;
        }
    }

    public void NotifyTowerStateEvent(FloodlightStateEvent ev)
    {
        if (ev.TowerId >= _towers.Count)
        {
            return;
        }
        var tv = _towers[ev.TowerId];
        var nextState = (FloodlightState)ev.State;
        if (nextState == FloodlightState.Collapsed && tv.LastState != FloodlightState.Collapsed)
        {
            tv.CollapseYaw = ev.CollapseYaw;
            tv.CollapseAnimTime = 0f;
            tv.AnimatingCollapse = true;
        }
        tv.LastState = nextState;
        ApplyLampGlassMaterial(tv, CurrentActivation);
    }

    public void Clear()
    {
        for (int i = 0; i < _towers.Count; i++)
        {
            if (IsInstanceValid(_towers[i].Root))
            {
                _towers[i].Root.QueueFree();
            }
        }
        _towers.Clear();
        _boundCatalog = null;
        _boundDestruction = null;
        _syncedRenderVersion = -1;
        HideAllSpotlights();
        ActiveBeamConeCount = 0;
    }

    public void Sync(MatchState state, float dt, Vector3 camPos, bool hasCam)
    {
        EnsureInitialized();

        if (state.MapKind != ArenaMapKind.Sion || state.SionFloodlights is not { } floodlights || floodlights.Catalog.Count == 0)
        {
            if (_towers.Count > 0)
            {
                Clear();
            }
            Visible = false;
            HideAllSpotlights();
            ActiveBeamConeCount = 0;
            return;
        }

        Visible = true;
        bool destructionRefChanged = !ReferenceEquals(_boundDestruction, floodlights);
        if (!ReferenceEquals(_boundCatalog, floodlights.Catalog))
        {
            if (MatchesBoundCatalogLayout(floodlights.Catalog))
            {
                _boundCatalog = floodlights.Catalog;
                _boundDestruction = floodlights;
                _syncedRenderVersion = -1;
                destructionRefChanged = true;
            }
            else
            {
                RebuildTowers(floodlights);
                destructionRefChanged = false;
            }
        }

        float activation = ComputeActivation(_nightFactor, _stormDarkness);
        CurrentActivation = activation;
        bool activationChanged = MathF.Abs(activation - _lastActivation) > 0.005f;
        _lastActivation = activation;

        if (_beamConeMat is not null)
        {
            _beamConeMat.SetShaderParameter("lighting_env", new Vector4(_nightFactor, _overcastDim, _fogMix, _precipitation));
            _beamConeMat.SetShaderParameter("activation", activation);
        }

        if (_litGlassMat is not null)
        {
            _litGlassMat.EmissionEnabled = activation > 0.01f;
            _litGlassMat.EmissionEnergyMultiplier = 4.6f * activation;
        }

        bool stateDirty = destructionRefChanged || _syncedRenderVersion != floodlights.RenderVersion;
        if (stateDirty)
        {
            _boundDestruction = floodlights;
            _syncedRenderVersion = floodlights.RenderVersion;
        }

        float safeDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.1f) : 0f;
        var (poolLimit, shadowLimit, maxBeamDist) = GetQualityBudget(_quality);
        float maxBeamDistSq = maxBeamDist * maxBeamDist;

        _candidateSort.Clear();
        int beamVisibleCount = 0;

        for (int i = 0; i < _towers.Count; i++)
        {
            var tv = _towers[i];
            FloodlightState curState = floodlights.GetState(tv.TowerId);

            if (destructionRefChanged)
            {
                tv.AnimatingCollapse = false;
                tv.LastState = curState;
                if (curState == FloodlightState.Collapsed)
                {
                    tv.CollapseYaw = floodlights.GetCollapseYaw(tv.TowerId);
                    tv.CollapseAnimTime = CollapseDurationSec + 1.0f;
                    ApplyCollapsePose(tv, tv.CollapseAnimTime);
                }
                else
                {
                    tv.CollapseAnimTime = 0f;
                    tv.HingePivot.Quaternion = Quaternion.Identity;
                }
                ApplyLampGlassMaterial(tv, activation);
            }
            else if (curState != tv.LastState)
            {
                if (curState == FloodlightState.Collapsed && tv.LastState != FloodlightState.Collapsed)
                {
                    tv.CollapseYaw = floodlights.GetCollapseYaw(tv.TowerId);
                    tv.CollapseAnimTime = 0f;
                    tv.AnimatingCollapse = true;
                }
                else if (curState == FloodlightState.Intact)
                {
                    // Arena repaired
                    tv.AnimatingCollapse = false;
                    tv.CollapseAnimTime = 0f;
                    tv.HingePivot.Quaternion = Quaternion.Identity;
                }
                tv.LastState = curState;
                ApplyLampGlassMaterial(tv, activation);
            }
            else if (activationChanged || stateDirty)
            {
                ApplyLampGlassMaterial(tv, activation);
            }

            if (tv.AnimatingCollapse)
            {
                tv.CollapseAnimTime += safeDt;
                ApplyCollapsePose(tv, tv.CollapseAnimTime);
                if (tv.CollapseAnimTime >= CollapseDurationSec + 0.18f)
                {
                    tv.AnimatingCollapse = false;
                }
            }

            bool isLit = curState == FloodlightState.Intact && activation > 0.01f;
            if (isLit)
            {
                Vector3 headPos = new(tv.Placement.X, tv.Placement.GroundY + tv.Placement.HeightM, tv.Placement.Z);
                float distSq = hasCam ? headPos.DistanceSquaredTo(camPos) : 0f;
                bool showBeam = !hasCam || distSq <= maxBeamDistSq;
                tv.BeamCone.Visible = showBeam;
                if (showBeam)
                {
                    beamVisibleCount++;
                }
                _candidateSort.Add((i, distSq));
            }
            else
            {
                tv.BeamCone.Visible = false;
            }
        }

        ActiveBeamConeCount = beamVisibleCount;

        if (_candidateSort.Count == 0 || activation <= 0.01f)
        {
            HideAllSpotlights();
            return;
        }

        _candidateSort.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
        int activeCount = Math.Min(poolLimit, Math.Min(_candidateSort.Count, _spotPool.Length));
        int activeShadows = 0;

        for (int s = 0; s < _spotPool.Length; s++)
        {
            var spot = _spotPool[s];
            if (s < activeCount)
            {
                var tv = _towers[_candidateSort[s].TowerIndex];
                var headNum = tv.Placement.LampHeadWorldPos;
                var dirNum = tv.Placement.BeamWorldDir;
                Vector3 headPos = new(headNum.X, headNum.Y, headNum.Z);
                Vector3 targetPos = headPos + new Vector3(dirNum.X, dirNum.Y, dirNum.Z) * 16f;

                spot.GlobalTransform = Transform3D.Identity.Translated(headPos).LookingAt(targetPos, Vector3.Up);
                spot.LightEnergy = 22.0f * activation;
                spot.LightVolumetricFogEnergy = 0f;
                bool castShadow = s < shadowLimit;
                spot.ShadowEnabled = castShadow;
                if (castShadow)
                {
                    activeShadows++;
                }
                spot.Visible = true;
            }
            else
            {
                spot.Visible = false;
                spot.ShadowEnabled = false;
            }
        }

        ActiveSpotlightCount = activeCount;
        ActiveShadowSpotlightCount = activeShadows;
    }

    private bool MatchesBoundCatalogLayout(SionFloodlightCatalog catalog)
    {
        if (_boundCatalog is null || _towers.Count != catalog.Towers.Count)
        {
            return false;
        }
        var towers = catalog.Towers;
        for (int i = 0; i < towers.Count; i++)
        {
            var a = _towers[i].Placement;
            var b = towers[i];
            if (a.TowerId != b.TowerId ||
                MathF.Abs(a.X - b.X) > 1e-3f ||
                MathF.Abs(a.GroundY - b.GroundY) > 1e-3f ||
                MathF.Abs(a.Z - b.Z) > 1e-3f ||
                MathF.Abs(a.HeightM - b.HeightM) > 1e-3f ||
                MathF.Abs(a.HingeY - b.HingeY) > 1e-3f ||
                MathF.Abs(a.AimYaw - b.AimYaw) > 1e-3f)
            {
                return false;
            }
        }
        return true;
    }

    private void RebuildTowers(SionFloodlightDestructionState floodlights)
    {
        Clear();
        _boundCatalog = floodlights.Catalog;
        _boundDestruction = floodlights;
        _syncedRenderVersion = floodlights.RenderVersion;

        var placements = floodlights.Catalog.Towers;
        for (int i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            FloodlightState curState = floodlights.GetState(p.TowerId);

            var root = new Node3D
            {
                Name = $"ImperialFloodlight_{p.TowerId:00}",
                Position = new Vector3(p.X, p.GroundY, p.Z),
                Rotation = new Vector3(0f, p.AimYaw, 0f)
            };
            AddChild(root);

            var pedestal = new MeshInstance3D
            {
                Name = "BasePedestal",
                Mesh = _pedestalMesh,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            root.AddChild(pedestal);

            var hinge = new Node3D
            {
                Name = "HingePivot",
                Position = new Vector3(0f, p.HingeY, 0f)
            };
            root.AddChild(hinge);

            var upperHead = new MeshInstance3D
            {
                Name = "UpperTrussHead",
                Mesh = _upperHeadMesh,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.On
            };
            hinge.AddChild(upperHead);

            var lampGlass = new MeshInstance3D
            {
                Name = "LampGlass",
                Mesh = _lampGlassMesh,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            hinge.AddChild(lampGlass);

            var beamCone = new MeshInstance3D
            {
                Name = "BeamCone",
                Mesh = _beamConeMesh,
                MaterialOverride = _beamConeMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                Visible = false,
                Position = new Vector3(0f, p.HeightM - 0.65f, 0.58f),
                RotationDegrees = new Vector3(HoodPitchDeg, 0f, 0f)
            };
            root.AddChild(beamCone);

            var tv = new TowerVisual
            {
                TowerId = p.TowerId,
                Placement = p,
                Root = root,
                Pedestal = pedestal,
                HingePivot = hinge,
                UpperHead = upperHead,
                LampGlass = lampGlass,
                BeamCone = beamCone,
                LastState = curState,
                CollapseYaw = floodlights.GetCollapseYaw(p.TowerId)
            };

            if (curState == FloodlightState.Collapsed)
            {
                // Snap pre-existing scar collapse immediately without replaying fall animation
                tv.CollapseAnimTime = CollapseDurationSec + 1.0f;
                ApplyCollapsePose(tv, tv.CollapseAnimTime);
            }
            ApplyLampGlassMaterial(tv, CurrentActivation);
            _towers.Add(tv);
        }
    }

    private void ApplyLampGlassMaterial(TowerVisual tv, float activation)
    {
        bool lit = tv.LastState == FloodlightState.Intact && activation > 0.01f;
        tv.LampGlass.MaterialOverride = lit ? _litGlassMat : _deadGlassMat;
    }

    private static void ApplyCollapsePose(TowerVisual tv, float animTime)
    {
        float u = Math.Clamp(animTime / CollapseDurationSec, 0f, 1f);
        float angleDeg;
        if (u < 1f)
        {
            // Gravity acceleration easing (t^2) up to 81 deg ground impact
            angleDeg = CollapseFinalAngleDeg * (u * u);
        }
        else
        {
            // Short damped metallic bounce settle at 81 deg
            float bounceT = Math.Clamp((animTime - CollapseDurationSec) / 0.18f, 0f, 1f);
            float bounce = MathF.Sin(bounceT * MathF.PI) * (1f - bounceT) * 3.8f;
            angleDeg = CollapseFinalAngleDeg - bounce;
        }

        float relYaw = tv.CollapseYaw - tv.Placement.AimYaw;
        Vector3 fallAxis = new(MathF.Cos(relYaw), 0f, -MathF.Sin(relYaw));
        tv.HingePivot.Quaternion = new Quaternion(fallAxis.Normalized(), Mathf.DegToRad(angleDeg));
    }

    private void HideAllSpotlights()
    {
        for (int i = 0; i < _spotPool.Length; i++)
        {
            if (_spotPool[i] is not null)
            {
                _spotPool[i].Visible = false;
                _spotPool[i].ShadowEnabled = false;
            }
        }
        ActiveSpotlightCount = 0;
        ActiveShadowSpotlightCount = 0;
    }

    private void LoadTowerMeshes()
    {
        string? glbPath = TryLocateTowerGlb();
        if (glbPath is not null && File.Exists(glbPath))
        {
            var doc = new GltfDocument();
            var state = new GltfState();
            Error err = doc.AppendFromFile(glbPath, state, flags: 0, basePath: Path.GetDirectoryName(glbPath) ?? string.Empty);
            if (err == Error.Ok)
            {
                Node? root = doc.GenerateScene(state);
                if (root is not null)
                {
                    try
                    {
                        var stack = new Stack<Node>();
                        stack.Push(root);
                        while (stack.Count > 0)
                        {
                            Node n = stack.Pop();
                            if (n is MeshInstance3D mi && mi.Mesh is ArrayMesh am)
                            {
                                string name = mi.Name.ToString();
                                if (name.Contains("BasePedestal", StringComparison.OrdinalIgnoreCase)) _pedestalMesh = am;
                                else if (name.Contains("UpperTrussHead", StringComparison.OrdinalIgnoreCase)) _upperHeadMesh = am;
                                else if (name.Contains("LampGlass", StringComparison.OrdinalIgnoreCase)) _lampGlassMesh = am;
                            }
                            for (int i = 0; i < n.GetChildCount(); i++)
                            {
                                stack.Push(n.GetChild(i));
                            }
                        }

                        if (_pedestalMesh is not null && _upperHeadMesh is not null && _lampGlassMesh is not null)
                        {
                            LoadedFromGlb = true;
                            return;
                        }
                    }
                    finally
                    {
                        root.Free();
                    }
                }
            }
            else
            {
                GD.PrintErr($"FloodlightRenderer: GltfDocument failed on '{glbPath}': {err}");
            }
        }

        // Procedural headless/fallback geometry matching exact GLB dimensions
        LoadedFromGlb = false;
        _pedestalMesh ??= BuildFallbackBoxMesh(new Vector3(0f, 0.9f, 0f), new Vector3(2.2f, 3.0f, 2.2f));
        _upperHeadMesh ??= BuildFallbackBoxMesh(new Vector3(0f, 7.8f, 0f), new Vector3(0.75f, 15.6f, 0.75f));
        _lampGlassMesh ??= BuildFallbackBoxMesh(new Vector3(0f, 14.95f, 0.58f), new Vector3(1.8f, 0.9f, 0.1f));
    }

    private static string? TryLocateTowerGlb()
    {
        try
        {
            string propsDir = AssetPathResolver.LocateSubdirectory(
                "props",
                dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "imperial_floodlight_tower.glb")),
                "containing imperial_floodlight_tower.glb");
            return Path.Combine(propsDir, "imperial_floodlight_tower.glb");
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static ArrayMesh BuildTruncatedConeMesh(float length, float r0, float r1, int radialSegs)
    {
        var verts = new List<Vector3>(radialSegs * 2 + 2);
        var norms = new List<Vector3>(radialSegs * 2 + 2);
        var indices = new List<int>(radialSegs * 12);

        int tipCenterIdx = verts.Count;
        verts.Add(new Vector3(0f, 0f, 0f));
        norms.Add(new Vector3(0f, 0f, -1f));

        int endCenterIdx = verts.Count;
        verts.Add(new Vector3(0f, 0f, length));
        norms.Add(new Vector3(0f, 0f, 1f));

        int ring0Start = verts.Count;
        for (int i = 0; i < radialSegs; i++)
        {
            float a = i * (MathF.Tau / radialSegs);
            float c = MathF.Cos(a);
            float s = MathF.Sin(a);
            verts.Add(new Vector3(c * r0, s * r0, 0f));
            norms.Add(new Vector3(c, s, 0f));
        }

        int ring1Start = verts.Count;
        for (int i = 0; i < radialSegs; i++)
        {
            float a = i * (MathF.Tau / radialSegs);
            float c = MathF.Cos(a);
            float s = MathF.Sin(a);
            verts.Add(new Vector3(c * r1, s * r1, length));
            norms.Add(new Vector3(c, s, 0f));
        }

        // Godot cull_front expects outward CW winding for front faces (so back faces render cleanly inside & outside cone)
        for (int i = 0; i < radialSegs; i++)
        {
            int next = (i + 1) % radialSegs;
            int a0 = ring0Start + i;
            int b0 = ring0Start + next;
            int a1 = ring1Start + i;
            int b1 = ring1Start + next;

            // Side quad (outward CW)
            indices.Add(a0); indices.Add(a1); indices.Add(b1);
            indices.Add(a0); indices.Add(b1); indices.Add(b0);

            // Tip cap z = 0 (outward -Z CW)
            indices.Add(tipCenterIdx); indices.Add(a0); indices.Add(b0);

            // End cap z = L (outward +Z CW)
            indices.Add(endCenterIdx); indices.Add(b1); indices.Add(a1);
        }

        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arr[(int)Mesh.ArrayType.Index] = indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return mesh;
    }

    private static ArrayMesh BuildFallbackBoxMesh(Vector3 center, Vector3 size)
    {
        var box = new BoxMesh { Size = size };
        var src = box.GetMeshArrays();
        var verts = (Vector3[])src[(int)Mesh.ArrayType.Vertex];
        for (int i = 0; i < verts.Length; i++)
        {
            verts[i] += center;
        }
        src[(int)Mesh.ArrayType.Vertex] = verts;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, src);
        return mesh;
    }
}
