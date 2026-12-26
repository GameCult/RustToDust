using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Client.Tests;

/// <summary>
/// Live Forward+ (Vulkan) visual verification probe for:
///  - Baked COLOR_0 vertex weathering (AO, edge curvature, per-island hash, rest height)
///  - Brokkr 6-layer MechPaint spatial shader (mech_paint.gdshader) + INSTANCE_CUSTOM scorch/heat
///  - 4x4 POM MultiMesh decal atlas + decal_pom.gdshader in 1 draw call
/// Captures a 1280x720 preview PNG to tools/decals/previews/visual_substrate_preview.png and %TEMP%.
/// </summary>
public partial class VisualProbe : Node3D
{
    private readonly List<string> _failures = new();
    private readonly List<IDisposable> _disposables = new();

    public override void _Ready() => _ = RunAsync();

    public override void _ExitTree()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }
        _disposables.Clear();
    }

    private void Check(bool cond, string msg)
    {
        if (!cond)
        {
            _failures.Add(msg);
            GD.PushError("VISUAL_PROBE FAIL: " + msg);
        }
    }

    private async Task RunAsync()
    {
        if (Main.HasCmdlineFlag("--sion-water") ||
            string.Equals(System.Environment.GetEnvironmentVariable("RTD_WATER_PROBE"), "1", StringComparison.Ordinal))
        {
            await RunSionWaterProbeAsync();
            return;
        }
        if (Main.HasCmdlineFlag("--sion-night") ||
            string.Equals(System.Environment.GetEnvironmentVariable("RTD_NIGHT_PROBE"), "1", StringComparison.Ordinal))
        {
            await RunSionNightProbeAsync();
            return;
        }
        if (Main.HasCmdlineFlag("--projected-decals") ||
            string.Equals(System.Environment.GetEnvironmentVariable("RTD_PROJECTED_DECAL_PROBE"), "1", StringComparison.Ordinal))
        {
            await RunProjectedDecalsProbeAsync();
            return;
        }

        int exitCode = 0;
        try
        {
            string repoRoot = Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("res://"), ".."));
            string decalsDir = Path.Combine(repoRoot, "assets", "decals");
            string previewRepoPath = Path.Combine(repoRoot, "tools", "decals", "previews", "visual_substrate_preview.png");
            string previewTempPath = Path.Combine(Path.GetTempPath(), "visual_substrate_preview.png");

            SetupEnvironment();

            var mechShader = GD.Load<Shader>("res://mech_paint.gdshader");
            var decalShader = GD.Load<Shader>("res://decal_pom.gdshader");
            Check(mechShader is not null, "Failed to load res://mech_paint.gdshader");
            Check(decalShader is not null, "Failed to load res://decal_pom.gdshader");
            if (mechShader is null || decalShader is null)
            {
                Finish(1);
                return;
            }

            ImageTexture albedoTex = LoadTextureWithMips(Path.Combine(decalsDir, "decal_atlas_albedo.png"));
            ImageTexture normalTex = LoadTextureWithMips(Path.Combine(decalsDir, "decal_atlas_normal.png"));
            ImageTexture ormhTex = LoadTextureWithMips(Path.Combine(decalsDir, "decal_atlas_ormh.png"));

            var cache = new VehicleAssetCache();
            _disposables.Add(cache);
            var paladinTpl = cache.GetOrLoadVehicle("paladin");
            var jackalTpl = cache.GetOrLoadVehicle("jackal");

            VerifyBakedVertexColors("paladin", paladinTpl.BakedStaticMesh);
            VerifyBakedVertexColors("jackal", jackalTpl.BakedStaticMesh);

            // Ground desert pad
            var groundMesh = new PlaneMesh { Size = new Vector2(48f, 48f) };
            var groundMat = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.42f, 0.34f, 0.24f),
                Roughness = 0.94f,
                Metallic = 0.02f
            };
            AddChild(new MeshInstance3D { Name = "DesertPad", Mesh = groundMesh, MaterialOverride = groundMat });

            // Shared MechPaint ShaderMaterial variants (zero per-hit cloning)
            var paladinArmorMat = MakeMechPaintMat(mechShader, new Color(0.306f, 0.341f, 0.251f), metallic: 0.22f, roughness: 0.58f, wear: 1.05f, grime: 0.95f, mud: 1.15f);
            var jackalArmorMat = MakeMechPaintMat(mechShader, new Color(0.388f, 0.345f, 0.255f), metallic: 0.20f, roughness: 0.56f, wear: 1.15f, grime: 0.95f, mud: 1.25f, mudTop: 0.95f);
            var gunmetalMat = MakeMechPaintMat(mechShader, new Color(0.173f, 0.188f, 0.180f), metallic: 0.78f, roughness: 0.42f, wear: 0.80f, grime: 1.10f, mud: 1.05f);
            var copperMat = MakeMechPaintMat(mechShader, new Color(0.612f, 0.353f, 0.204f), metallic: 0.86f, roughness: 0.34f, wear: 0.65f, grime: 0.90f, mud: 0.80f);
            var orangeMat = MakeMechPaintMat(mechShader, new Color(0.851f, 0.424f, 0.153f), metallic: 0.18f, roughness: 0.44f, wear: 1.10f, grime: 0.85f, mud: 0.90f);
            var markMat = MakeMechPaintMat(mechShader, new Color(0.760f, 0.730f, 0.640f), metallic: 0.10f, roughness: 0.62f, wear: 0.95f, grime: 0.80f, mud: 0.80f);

            // Spawn Paladin (left-center, 3/4 view toward camera)
            var paladinMesh = (ArrayMesh)paladinTpl.BakedStaticMesh.Duplicate();
            ApplyMechPaintSurfaces(paladinMesh, paladinArmorMat, gunmetalMat, copperMat, orangeMat, markMat);
            var paladinXf = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(24f)), new Vector3(-2.8f, 0f, -2.4f));
            var paladinMi = new MeshInstance3D
            {
                Name = "PaladinWeathered",
                Mesh = paladinMesh,
                Transform = paladinXf
            };
            AddChild(paladinMi);

            // Spawn Jackal (right-midground, angled 3/4 toward camera)
            var jackalMesh = (ArrayMesh)jackalTpl.BakedStaticMesh.Duplicate();
            ApplyMechPaintSurfaces(jackalMesh, jackalArmorMat, gunmetalMat, copperMat, orangeMat, markMat);
            var jackalXf = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(-38f)), new Vector3(3.4f, 0f, 1.2f));
            var jackalMi = new MeshInstance3D
            {
                Name = "JackalWeathered",
                Mesh = jackalMesh,
                Transform = jackalXf
            };
            AddChild(jackalMi);

            // Foreground angled Armor Showcase Slab (MechPaint via MultiMesh showing clean vs INSTANCE_CUSTOM scorch+heat)
            var slabMesh = BuildBeveledShowcaseSlab(3.2f, 1.26f, 0.14f);
            var slabMm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseCustomData = true,
                Mesh = slabMesh,
                InstanceCount = 2
            };
            var slabXf0 = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(14f)) * new Basis(Vector3.Right, Mathf.DegToRad(-22f)), new Vector3(1.15f, 1.85f, 6.2f));
            var slabXf1 = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(-18f)) * new Basis(Vector3.Right, Mathf.DegToRad(-18f)) * Basis.FromScale(new Vector3(0.45f, 0.55f, 1.0f)), new Vector3(5.35f, 0.85f, 3.8f));
            slabMm.SetInstanceTransform(0, slabXf0);
            slabMm.SetInstanceCustomData(0, new Color(0.0f, 0.0f, 0f, 0f)); // clean weathered chest-height plate
            slabMm.SetInstanceTransform(1, slabXf1);
            slabMm.SetInstanceCustomData(1, new Color(0.90f, 0.48f, 0f, 0f)); // live combat scorch + heat_glow without cloning!

            var slabMmi = new MultiMeshInstance3D
            {
                Name = "ShowcaseArmorPlates",
                Multimesh = slabMm,
                MaterialOverride = paladinArmorMat
            };
            AddChild(slabMmi);

            // Build 1 single MultiMeshInstance3D batch of POM decals across Paladin, Jackal, and the Showcase Slab
            var decalMat = new ShaderMaterial
            {
                Shader = decalShader,
                RenderPriority = -10
            };
            decalMat.SetShaderParameter("albedo_tex", albedoTex);
            decalMat.SetShaderParameter("normal_tex", normalTex);
            decalMat.SetShaderParameter("ormh_tex", ormhTex);
            decalMat.SetShaderParameter("use_instance_custom", true);
            decalMat.SetShaderParameter("default_depth_scale", 0.06f);

            var decalPlacements = new List<(Transform3D Xform, Color Custom)>();

            // Showcase slab POM decals (close 3/4 grazing angle so 3D depth & hot rims are unmistakable)
            AddSlabDecal(decalPlacements, slabXf0, -1.16f, 0.30f, 0.07f, 0.48f, tile: 0, heat: 0.0f, opacity: 1.0f, depth: 0.080f); // louvered vent
            AddSlabDecal(decalPlacements, slabXf0, -0.58f, 0.30f, 0.07f, 0.48f, tile: 1, heat: 0.0f, opacity: 1.0f, depth: 0.080f); // bolted hatch
            AddSlabDecal(decalPlacements, slabXf0,  0.00f, 0.30f, 0.07f, 0.48f, tile: 3, heat: 0.0f, opacity: 1.0f, depth: 0.080f); // slotted intake grille
            AddSlabDecal(decalPlacements, slabXf0,  0.58f, 0.30f, 0.07f, 0.48f, tile: 5, heat: 0.0f, opacity: 1.0f, depth: 0.070f); // welded patch
            AddSlabDecal(decalPlacements, slabXf0,  1.16f, 0.30f, 0.07f, 0.46f, tile: 8, heat: 0.0f, opacity: 0.96f, depth: 0.03f); // stencil "03"

            AddSlabDecal(decalPlacements, slabXf0, -1.16f, -0.30f, 0.07f, 0.48f, tile: 6, heat: 0.0f, opacity: 1.0f, depth: 0.085f); // lift-lug pocket
            AddSlabDecal(decalPlacements, slabXf0, -0.58f, -0.30f, 0.07f, 0.48f, tile: 7, heat: 0.0f, opacity: 0.96f, depth: 0.04f); // hazard chevron
            AddSlabDecal(decalPlacements, slabXf0,  0.00f, -0.30f, 0.07f, 0.50f, tile: 12, heat: 0.95f, opacity: 1.0f, depth: 0.095f); // glowing AP hole
            AddSlabDecal(decalPlacements, slabXf0,  0.58f, -0.30f, 0.07f, 0.50f, tile: 13, heat: 0.75f, opacity: 1.0f, depth: 0.085f); // shrapnel gouge
            AddSlabDecal(decalPlacements, slabXf0,  1.16f, -0.30f, 0.07f, 0.50f, tile: 14, heat: 0.92f, opacity: 1.0f, depth: 0.090f); // molten plasma crater

            // Raycast flush decals directly onto Paladin armor surfaces
            TryAddRayDecal(decalPlacements, paladinMesh, paladinXf, new Vector3(-2.6f, 8.2f, 3.0f), new Vector3(0f, -0.05f, -1f), 0.72f, tile: 0, heat: 0.0f, opacity: 1.0f, depth: 0.07f);
            TryAddRayDecal(decalPlacements, paladinMesh, paladinXf, new Vector3(-1.5f, 8.8f, 3.0f), new Vector3(-0.2f, -0.05f, -1f), 0.65f, tile: 8, heat: 0.0f, opacity: 0.95f, depth: 0.03f);
            TryAddRayDecal(decalPlacements, paladinMesh, paladinXf, new Vector3(-2.8f, 7.1f, 3.0f), new Vector3(0.05f, 0f, -1f), 0.72f, tile: 12, heat: 0.95f, opacity: 1.0f, depth: 0.09f);
            TryAddRayDecal(decalPlacements, paladinMesh, paladinXf, new Vector3(-3.6f, 7.8f, 3.0f), new Vector3(0.25f, 0f, -1f), 0.65f, tile: 10, heat: 0.0f, opacity: 0.95f, depth: 0.03f);

            // Raycast flush decals onto Jackal armor surfaces
            TryAddRayDecal(decalPlacements, jackalMesh, jackalXf, new Vector3(3.4f, 3.0f, 1.5f), new Vector3(0f, -1f, 0.1f), 0.55f, tile: 9, heat: 0.0f, opacity: 0.95f, depth: 0.03f);
            TryAddRayDecal(decalPlacements, jackalMesh, jackalXf, new Vector3(3.1f, 2.5f, 2.1f), new Vector3(0.2f, -0.8f, -0.5f), 0.50f, tile: 14, heat: 0.85f, opacity: 1.0f, depth: 0.08f);

            var decalBox = new BoxMesh { Size = Vector3.One };
            var decalMm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseCustomData = true,
                Mesh = decalBox,
                InstanceCount = decalPlacements.Count
            };
            for (int i = 0; i < decalPlacements.Count; i++)
            {
                decalMm.SetInstanceTransform(i, decalPlacements[i].Xform);
                decalMm.SetInstanceCustomData(i, decalPlacements[i].Custom);
            }
            var decalMmi = new MultiMeshInstance3D
            {
                Name = "PomDecalsBatch",
                Multimesh = decalMm,
                MaterialOverride = decalMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
            AddChild(decalMmi);

            // Camera framing full Paladin (head to feet) + Jackal + close grazing showcase slab
            var cam = new Camera3D
            {
                Name = "ProbeCamera",
                Current = true,
                Fov = 48f,
                Near = 0.08f,
                Far = 200f
            };
            AddChild(cam);
            cam.GlobalPosition = new Vector3(2.8f, 4.3f, 13.4f);
            cam.LookAt(new Vector3(0.0f, 4.4f, 0.2f), Vector3.Up);

            // Wait several rendered frames so Vulkan Forward+ compiles all shaders and finishes drawing
            for (int f = 0; f < 6; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            if (DisplayServer.GetName() != "headless")
            {
                Image? cap = GetViewport().GetTexture()?.GetImage();
                Check(cap is not null && cap.GetWidth() == 1280 && cap.GetHeight() == 720,
                    $"Expected 1280x720 viewport capture, got {cap?.GetWidth()}x{cap?.GetHeight()}");
                if (cap is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(previewRepoPath)!);
                    cap.SavePng(previewRepoPath);
                    cap.SavePng(previewTempPath);
                    GD.Print($"VISUAL_PROBE SAVED: {previewRepoPath}");
                    GD.Print($"VISUAL_PROBE SAVED: {previewTempPath}");
                }
            }

            double drawCalls = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame);
            GD.Print($"VISUAL_PROBE INFO: renderer={RenderingServer.GetVideoAdapterName()} drawCalls={drawCalls} pomDecals={decalPlacements.Count}");
            Check(_failures.Count == 0, $"Encountered {_failures.Count} failures");
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print(exitCode == 0 ? "VISUAL_PROBE RESULT: PASS" : $"VISUAL_PROBE RESULT: FAIL ({_failures.Count})");
        Finish(exitCode);
    }

    private void Finish(int code)
    {
        GetTree().Quit(code);
    }

    private async Task RunSionWaterProbeAsync()
    {
        int exitCode = 0;
        try
        {
            int masterBus = AudioServer.GetBusIndex("Master");
            if (masterBus >= 0)
            {
                AudioServer.SetBusMute(masterBus, true);
            }

            var main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            main.InitialMapKindOverride = ArenaMapKind.Desert;
            main.InitialSkipDropOverride = true;
            main.InitialSkipMenuOverride = true;
            AddChild(main);

            for (int f = 0; f < 3; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(main.Failure is null, $"Main Desert init failed: {main.Failure}");
            Check(!main.SionWater.Visible && main.SionWater.ChunkCount == 0 && main.SionWater.TriangleCount == 0,
                $"Expected 0 water chunks/tris and Visible=false on Desert, got vis={main.SionWater.Visible} chunks={main.SionWater.ChunkCount} tris={main.SionWater.TriangleCount}");

            main.Reset(42, ArenaMapKind.Sion, skipInitialDrop: true);
            Check(main.Failure is null, $"Main Sion Reset failed: {main.Failure}");

            main.SetPhysicsProcess(false);
            main.SetProcess(false);
            main.Hud.Visible = false;
            main.Atmosphere.SnapWeather(WeatherPresets.ClearAlpine);

            for (int f = 0; f < 2; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(main.SionWater.Visible, "Expected SionWater.Visible == true on Sion");
            Check(main.SionWater.ChunkCount is >= 1 and <= 64, $"Expected 1..64 water chunks, got {main.SionWater.ChunkCount}");
            Check(main.SionWater.TriangleCount > 10_000, $"Expected >10000 water tris, got {main.SionWater.TriangleCount}");
            Check(main.SionWater.WaterMaterial?.Shader is not null, "Expected valid SionWater ShaderMaterial");

            var localSession = (LocalArenaSession)main.Session;
            MatchState sionState = localSession.ViewState;
            TerrainField terr = sionState.Terrain;
            SionMapData sionMap = sionState.SionMap!;

            // Place 6+ contenders wading in Rhone + La Sionne for analytic Kelvin V-wake load test
            var wakeSpots = new List<(float X, float Z, float Yaw)>();
            for (float z = 945f; z >= 830f && wakeSpots.Count < 6; z -= 18f)
            {
                for (float dx = -30f; dx <= 30f; dx += 4f)
                {
                    float x = 52f + (958f - z) * 0.95f + dx;
                    if (sionMap.IsWaterAt(x, z))
                    {
                        float by = terr.SampleHeight(x, z);
                        float sy = sionMap.Ground.PopulatedTileCount > 0
                            ? sionMap.Ground.SampleGroundMaxY(x, z)
                            : sionMap.Streets.SampleStreetMaxY(x, z);
                        if (!float.IsFinite(sy) || sy <= by + 0.25f)
                        {
                            wakeSpots.Add((x, z, Mathf.DegToRad(-145f)));
                            break;
                        }
                    }
                }
            }
            if (sionMap.IsWaterAt(94.1f, 39.4f))
            {
                wakeSpots.Add((94.1f, 39.4f, MathF.Atan2(113.5f - 94.1f, 54.8f - 39.4f)));
            }

            int placedWakes = 0;
            for (int i = 0; i < sionState.Contenders.Count && placedWakes < wakeSpots.Count; i++)
            {
                var c = sionState.Contenders[i];
                if (c.Grid.Spec.IsVtol)
                {
                    continue;
                }
                var sp = wakeSpots[placedWakes++];
                c.Lifecycle = ContenderLifecycle.Active;
                localSession.Inner.SetContenderPose(c.Id, sp.X, sp.Z, sp.Yaw);
                c.Speed = 5.5f;
            }

            Vector3 rhoneCam = new(52f, terr.SampleHeight(52f, 958f) + 15.0f, 958f);
            Vector3 rhoneLook = new(178f, terr.SampleHeight(178f, 822f) + 4.0f, 822f);
            void SyncPose(Vector3 camPos, Vector3 lookPt)
            {
                main.Camera.GlobalPosition = camPos;
                main.Camera.LookAt(lookPt, Vector3.Up);
                main.Terrain.UpdateTileLod(camPos);
                main.Terrain.Sync(terr, sionMap);
                main.WorldCity.SetDemContext(main.Terrain.SionDemTex, main.Terrain.SionDemMinY, main.Terrain.SionDemScaleSpan, main.Terrain.SionDemGridRes, main.Terrain.MapSizeMeters);
                main.WorldCity.FlushPendingTilesSync(sionState, camPos);
                main.Streets.FlushVisibleTilesSync(sionState, main.Terrain, camPos);
                main.Foliage.Sync(sionState, camPos);
                main.Props.Sync(sionState, camPos);
                main.GroundCover.Sync(main.Terrain, sionMap, main.Atmosphere, camPos, 1.0f);
                main.Arena.Sync(localSession, 1.0f, 1f / 60f, 1.0f);
                main.SionWater.Sync(sionState, camPos);
            }

            SyncPose(rhoneCam, rhoneLook);
            Check(main.SionWater.ActiveWakeCount >= 6,
                $"Expected >= 6 active wading wakes for Forward+ GPU gate, got {main.SionWater.ActiveWakeCount}");

            Rid vpRid = GetViewport().GetViewportRid();
            RenderingServer.ViewportSetMeasureRenderTime(vpRid, true);

            for (int f = 0; f < 14; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            // Paired interleaved A/B GPU frame-time gate (ABBAABBA)
            var samplesOn = new List<double>(48);
            var samplesOff = new List<double>(48);
            bool[] pattern = { true, false, false, true, true, false, false, true };
            foreach (bool showWater in pattern)
            {
                main.SionWater.Visible = showWater;
                for (int f = 0; f < 10; f++)
                {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    if (f >= 2)
                    {
                        double gpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(vpRid);
                        if (showWater) samplesOn.Add(gpuMs);
                        else samplesOff.Add(gpuMs);
                    }
                }
            }
            main.SionWater.Visible = true;

            samplesOn.Sort();
            samplesOff.Sort();
            double medianOn = samplesOn[samplesOn.Count / 2];
            double medianOff = samplesOff[samplesOff.Count / 2];
            double deltaMs = medianOn - medianOff;
            GD.Print($"SION_WATER_AB: renderer={RenderingServer.GetVideoAdapterName()} medianOn={medianOn:F3}ms medianOff={medianOff:F3}ms delta={deltaMs:F3}ms chunks={main.SionWater.ChunkCount} tris={main.SionWater.TriangleCount} wakes={main.SionWater.ActiveWakeCount}");
            Check(deltaMs < 1.0, $"SionWater Forward+ GPU delta {deltaMs:F3}ms exceeded hard 1.0ms gate");

            if (DisplayServer.GetName() != "headless")
            {
                string repoRoot = Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("res://"), ".."));
                string outDir = Path.Combine(repoRoot, "artifacts", "water_previews");
                Directory.CreateDirectory(outDir);

                async Task CaptureAsync(string name, Vector3 camPos, Vector3 lookPt, WeatherState weather)
                {
                    localSession.ApplyAuthoritativeWeather(weather);
                    main.Atmosphere.SnapWeather(weather);
                    main.Arena.SetAtmosphereLighting(main.Atmosphere.NightFactor, main.Atmosphere.CurrentVisualWeather);
                    SyncPose(camPos, lookPt);
                    for (int f = 0; f < 4; f++)
                    {
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    }
                    Image? cap = GetViewport().GetTexture()?.GetImage();
                    if (cap is not null)
                    {
                        string p = Path.Combine(outDir, name);
                        cap.SavePng(p);
                        GD.Print($"SION_WATER_CAPTURE: {p}");
                    }
                }

                await CaptureAsync("sion_water_rhone_bridge.png", rhoneCam, rhoneLook, WeatherPresets.ClearAlpine);

                Vector3 canalCam = new(78f, terr.SampleHeight(78f, 18f) + 7.5f, 18f);
                Vector3 canalLook = new(114f, terr.SampleHeight(114f, 55f) + 1.5f, 55f);
                await CaptureAsync("sion_water_la_sionne_canal.png", canalCam, canalLook, WeatherPresets.ClearAlpine);

                WeatherState golden = WeatherPresets.Resolve(WeatherMode.Clear, TimeOfDayMode.GoldenHour, ArenaMapKind.Sion);
                await CaptureAsync("sion_water_rhone_golden_hour.png", rhoneCam, rhoneLook, golden);

                WeatherState rain = WeatherPresets.Resolve(WeatherMode.RainStorm, TimeOfDayMode.Day, ArenaMapKind.Sion);
                await CaptureAsync("sion_water_rhone_rain.png", rhoneCam, rhoneLook, rain);

                await CaptureAsync("sion_water_rhone_night.png", rhoneCam, rhoneLook, WeatherPresets.NightClear);
            }

            Check(_failures.Count == 0, $"Encountered {_failures.Count} failures");
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print(exitCode == 0 ? "SION_WATER_PROBE RESULT: PASS" : $"SION_WATER_PROBE RESULT: FAIL ({_failures.Count})");
        Finish(exitCode);
    }

    private async Task RunSionNightProbeAsync()
    {
        int exitCode = 0;
        try
        {
            int masterBus = AudioServer.GetBusIndex("Master");
            if (masterBus >= 0)
            {
                AudioServer.SetBusMute(masterBus, true);
            }

            var main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            main.InitialMapKindOverride = ArenaMapKind.Sion;
            main.InitialSkipDropOverride = true;
            main.InitialSkipMenuOverride = true;
            AddChild(main);

            for (int f = 0; f < 3; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(main.Failure is null, $"Main Sion init failed: {main.Failure}");
            main.SetPhysicsProcess(false);
            main.SetProcess(false);
            main.Hud.Visible = false;

            var localSession = (LocalArenaSession)main.Session;
            MatchState sionState = localSession.ViewState;
            TerrainField terr = sionState.Terrain;
            SionMapData sionMap = sionState.SionMap!;
            ContenderState player = sionState.Contenders[0];
            player.Lifecycle = ContenderLifecycle.Active;

            string prefix = System.Environment.GetEnvironmentVariable("RTD_NIGHT_PROBE_PREFIX") ?? "";
            string repoRoot = Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("res://"), ".."));
            string outDir = Path.Combine(repoRoot, "artifacts", "night_previews");
            Directory.CreateDirectory(outDir);

            async Task SyncAndCaptureAsync(string filename, Vector3 camPos, Vector3 lookPt, WeatherState weather, int syncSteps = 6)
            {
                localSession.ApplyAuthoritativeWeather(weather);
                main.Atmosphere.SnapWeather(weather);
                main.Arena.SetAtmosphereLighting(main.Atmosphere.NightFactor, main.Atmosphere.CurrentVisualWeather);
                main.Camera.GlobalPosition = camPos;
                main.Camera.LookAt(lookPt, Vector3.Up);
                main.Terrain.UpdateTileLod(camPos);
                main.Terrain.Sync(terr, sionMap);
                main.WorldCity.SetDemContext(main.Terrain.SionDemTex, main.Terrain.SionDemMinY, main.Terrain.SionDemScaleSpan, main.Terrain.SionDemGridRes, main.Terrain.MapSizeMeters);
                main.WorldCity.FlushPendingTilesSync(sionState, camPos);
                main.Streets.FlushVisibleTilesSync(sionState, main.Terrain, camPos);
                main.Foliage.Sync(sionState, camPos);
                main.Props.Sync(sionState, camPos);
                main.GroundCover.Sync(main.Terrain, sionMap, main.Atmosphere, camPos, 1.0f);
                main.SionWater.Sync(sionState, camPos);

                for (int s = 0; s < syncSteps; s++)
                {
                    main.Arena.Sync(localSession, 1.0f + s * 0.05f, 0.05f, 1.0f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                if (DisplayServer.GetName() != "headless")
                {
                    Image? cap = GetViewport().GetTexture()?.GetImage();
                    if (cap is not null)
                    {
                        string p = Path.Combine(outDir, prefix + filename);
                        cap.SavePng(p);
                        GD.Print($"SION_NIGHT_CAPTURE: {p}");
                    }
                }
            }

            // (a1) Open Rhone / bridge moonlight readability (park local mech behind camera so no headlamp in view)
            localSession.Inner.SetContenderPose(player.Id, -420f, -420f, 0f);
            Vector3 rhoneCam = new(52f, terr.SampleHeight(52f, 958f) + 15.0f, 958f);
            Vector3 rhoneLook = new(178f, terr.SampleHeight(178f, 822f) + 4.0f, 822f);
            await SyncAndCaptureAsync("sion_night_rhone_moonlight.png", rhoneCam, rhoneLook, WeatherPresets.NightClear, 4);

            // (a2) Open Old Town street (Rue de Lausanne corridor) under moonlight without headlamp
            float openCamX = -230.5f;
            float openCamZ = -108.5f;
            if (sionState.IsSolidBuildingAtXz(openCamX, openCamZ, 2.0f))
            {
                openCamX = -224.5f;
                openCamZ = -109.5f;
            }
            float openY = terr.SampleHeight(openCamX, openCamZ);
            Vector3 streetCam = new(openCamX, openY + 6.5f, openCamZ);
            Vector3 streetLook = new(-188.0f, terr.SampleHeight(-188.0f, -111.5f) + 5.0f, -111.5f);
            await SyncAndCaptureAsync("sion_night_street_moonlight.png", streetCam, streetLook, WeatherPresets.NightClear, 4);

            // (b) Rue de Lausanne alley / building facade swept by mech headlamp + bounce
            float px = -215.0f;
            float pz = -112.5f;
            if (sionState.IsSolidBuildingAtXz(px, pz, 2.5f))
            {
                px = -224.5f;
                pz = -109.5f;
            }
            float pGroundY = terr.SampleHeight(px, pz);
            float headH = MathF.Max(1.2f, player.Grid.Spec.HalfHeight * 0.78f);

            // Sweep yaw to pick a solid building facade 12..28m away for crisp bounce readability
            float bestYaw = MathF.Atan2(27f, 1f);
            float bestHitDist = float.PositiveInfinity;
            for (int deg = 0; deg < 360; deg += 10)
            {
                float yaw = Mathf.DegToRad(deg);
                float dx = MathF.Sin(yaw);
                float dz = MathF.Cos(yaw);
                float bLen = MathF.Sqrt(28f * 28f + 2.2f * 2.2f);
                if (sionState.SionCity is not null &&
                    sionState.SionCity.TryRaycastBuildings(
                        px + dx * 0.9f, pGroundY + headH, pz + dz * 0.9f,
                        dx * 28f / bLen, -2.2f / bLen, dz * 28f / bLen,
                        45f, out float hitDist, decodeColdTiles: false) &&
                    hitDist is >= 11f and <= 26f &&
                    hitDist < bestHitDist)
                {
                    bestHitDist = hitDist;
                    bestYaw = yaw;
                }
            }

            float aimFwdX = MathF.Sin(bestYaw);
            float aimFwdZ = MathF.Cos(bestYaw);
            localSession.Inner.SetContenderPose(player.Id, px, pz, bestYaw);
            Vector3 alleyCam = new(px - aimFwdX * 10.5f + aimFwdZ * 6.5f, pGroundY + 5.6f, pz - aimFwdZ * 10.5f - aimFwdX * 6.5f);
            Vector3 alleyLook = new(px + aimFwdX * 12f, pGroundY + 4.4f, pz + aimFwdZ * 12f);
            await SyncAndCaptureAsync("sion_night_alley_headlamp.png", alleyCam, alleyLook, WeatherPresets.NightClear, 18);
            Check(main.Arena.PlayerHeadlight.Visible, "Expected PlayerHeadlight visible in Sion Night alley");
            Check(main.Arena.PlayerHeadlightBounce.Visible && main.Arena.PlayerHeadlightBounce.LightEnergy > 0.2f,
                $"Expected PlayerHeadlightBounce visible on alley facade, vis={main.Arena.PlayerHeadlightBounce.Visible} energy={main.Arena.PlayerHeadlightBounce.LightEnergy:F2}");
            Check(main.Arena.PlayerHeadlightSpill.Visible && main.Arena.PlayerHeadlightSpill.LightEnergy > 0.5f,
                $"Expected PlayerHeadlightSpill visible near mech, vis={main.Arena.PlayerHeadlightSpill.Visible} energy={main.Arena.PlayerHeadlightSpill.LightEnergy:F2}");
            GD.Print($"SION_NIGHT_INFO: alleyPose=({px:F1},{pz:F1}) yawDeg={Mathf.RadToDeg(bestYaw):F0} wallDist={bestHitDist:F1}m moonEnergy={main.Atmosphere.Sun.LightEnergy:F3} headEnergy={main.Arena.PlayerHeadlight.LightEnergy:F2} bounceEnergy={main.Arena.PlayerHeadlightBounce.LightEnergy:F2} spillEnergy={main.Arena.PlayerHeadlightSpill.LightEnergy:F2}");

            // (c) ClearAlpine daylight parity check at same alley pose
            await SyncAndCaptureAsync("sion_day_clear_alpine.png", alleyCam, alleyLook, WeatherPresets.ClearAlpine, 6);
            Check(!main.Arena.PlayerHeadlight.Visible, "Expected PlayerHeadlight off in ClearAlpine daylight");
            Check(!main.Arena.PlayerHeadlightBounce.Visible, "Expected PlayerHeadlightBounce off in ClearAlpine daylight");
            Check(!main.Arena.PlayerHeadlightSpill.Visible, "Expected PlayerHeadlightSpill off in ClearAlpine daylight");

            Check(_failures.Count == 0, $"Encountered {_failures.Count} failures");
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print(exitCode == 0 ? "SION_NIGHT_PROBE RESULT: PASS" : $"SION_NIGHT_PROBE RESULT: FAIL ({_failures.Count})");
        Finish(exitCode);
    }

    private async Task RunProjectedDecalsProbeAsync()
    {
        int exitCode = 0;
        try
        {
            int masterBus = AudioServer.GetBusIndex("Master");
            if (masterBus >= 0)
            {
                AudioServer.SetBusMute(masterBus, true);
            }

            var main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            main.InitialMapKindOverride = ArenaMapKind.Sion;
            main.InitialSkipDropOverride = true;
            main.InitialSkipMenuOverride = true;
            AddChild(main);

            for (int f = 0; f < 4; f++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            Check(main.Failure is null, $"Main Sion init failed: {main.Failure}");
            main.SetPhysicsProcess(false);
            main.SetProcess(false);
            main.Hud.Visible = false;

            var localSession = (LocalArenaSession)main.Session;
            MatchState sionState = localSession.ViewState;
            TerrainField terr = sionState.Terrain;
            SionMapData sionMap = sionState.SionMap!;
            SionCityDestructionState sionCity = sionState.SionCity!;

            // Park local mech far away so it never blocks the camera
            localSession.Inner.SetContenderPose(sionState.Contenders[0].Id, -480f, -480f, 0f);

            // Stand in open OldTown street/plaza and raycast outward to an unobstructed wide facade
            float openX = -224.5f;
            float openZ = -109.5f;
            float openY = terr.SampleHeight(openX, openZ);
            Vector3 probeOrigin = new(openX, openY + 6.5f, openZ);
            Vector3 wallHit = Vector3.Zero;
            Vector3 wallHitLeft = Vector3.Zero;
            Vector3 wallHitRight = Vector3.Zero;
            Vector3 wallNormal = Vector3.Forward;
            float bestRayDist = float.PositiveInfinity;
            for (int deg = 0; deg < 360; deg += 5)
            {
                float yaw = Mathf.DegToRad(deg);
                Vector3 dir = new(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
                Vector3 side = Vector3.Up.Cross(dir).Normalized();
                if (sionCity.TryRaycastBuildings(probeOrigin.X, probeOrigin.Y, probeOrigin.Z, dir.X, dir.Y, dir.Z, 45f, out float hitD, decodeColdTiles: true) &&
                    hitD is >= 14f and <= 32f &&
                    hitD < bestRayDist)
                {
                    // Ensure +/- 2.5m lateral rays hit the same facade at a similar depth (flat wall, not a corner)
                    Vector3 oL = probeOrigin - side * 2.5f + Vector3.Up * 0.6f;
                    Vector3 oR = probeOrigin + side * 2.5f - Vector3.Up * 0.6f;
                    if (sionCity.TryRaycastBuildings(oL.X, oL.Y, oL.Z, dir.X, dir.Y, dir.Z, 45f, out float hitL, decodeColdTiles: true) &&
                        sionCity.TryRaycastBuildings(oR.X, oR.Y, oR.Z, dir.X, dir.Y, dir.Z, 45f, out float hitR, decodeColdTiles: true) &&
                        MathF.Abs(hitL - hitD) < 1.5f && MathF.Abs(hitR - hitD) < 1.5f)
                    {
                        bestRayDist = hitD;
                        wallHit = probeOrigin + dir * hitD;
                        wallHitLeft = oL + dir * hitL;
                        wallHitRight = oR + dir * hitR;
                        wallNormal = (wallHitLeft - wallHit).Cross(wallHitRight - wallHit);
                        if (wallNormal.LengthSquared() < 1e-4f)
                        {
                            wallNormal = -dir;
                        }
                        else
                        {
                            wallNormal = wallNormal.Normalized();
                            if (wallNormal.Dot(-dir) < 0f) wallNormal = -wallNormal;
                        }
                    }
                }
            }
            Check(float.IsFinite(bestRayDist), "Expected unobstructed wide OldTown facade raycast from open plaza");
            Vector3 tangent = Vector3.Up.Cross(wallNormal).Normalized();
            Vector3 camPos = probeOrigin;
            Vector3 lookPt = wallHit;

            void SyncScene(Vector3 cPos, Vector3 lPt, WeatherState weather)
            {
                localSession.ApplyAuthoritativeWeather(weather);
                main.Atmosphere.SnapWeather(weather);
                main.Arena.SetAtmosphereLighting(main.Atmosphere.NightFactor, main.Atmosphere.CurrentVisualWeather);
                main.Camera.GlobalPosition = cPos;
                main.Camera.LookAt(lPt, Vector3.Up);
                main.Terrain.UpdateTileLod(cPos);
                main.Terrain.Sync(terr, sionMap);
                main.WorldCity.SetDemContext(main.Terrain.SionDemTex, main.Terrain.SionDemMinY, main.Terrain.SionDemScaleSpan, main.Terrain.SionDemGridRes, main.Terrain.MapSizeMeters);
                main.WorldCity.FlushPendingTilesSync(sionState, cPos);
                main.Streets.FlushVisibleTilesSync(sionState, main.Terrain, cPos);
                main.Foliage.Sync(sionState, cPos);
                main.Props.Sync(sionState, cPos);
                main.GroundCover.Sync(main.Terrain, sionMap, main.Atmosphere, cPos, 1.0f);
                main.Arena.Sync(localSession, 1.0f, 1f / 60f, 1.0f);
                main.SionWater.Sync(sionState, cPos);
            }

            SyncScene(camPos, lookPt, WeatherPresets.ClearAlpine);

            // Stamp 3 bold impact decals directly onto the intact wall + 1 decoy decal in empty air in front of the camera
            main.Arena.PomDecals.ClearAll();
            main.Arena.PomDecals.StampTestDecal(wallHit, wallNormal, 2.2f, tileIndex: 15, heat: 0.9f);
            main.Arena.PomDecals.StampTestDecal(wallHitLeft, wallNormal, 1.9f, tileIndex: 11, heat: 0.2f);
            main.Arena.PomDecals.StampTestDecal(wallHitRight, wallNormal, 2.0f, tileIndex: 14, heat: 0.95f);
            main.Arena.PomDecals.StampTestDecal(wallHit + wallNormal * 6.0f + Vector3.Up * 2.4f, wallNormal, 2.6f, tileIndex: 15, heat: 0.95f);

            string outDir = Path.Combine(Path.GetTempPath(), "rtd_projected_decal_probe");
            Directory.CreateDirectory(outDir);

            async Task CaptureAsync(string name, int frames = 4)
            {
                for (int f = 0; f < frames; f++)
                {
                    main.Arena.Volumetrics.Step(0.016f);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                if (DisplayServer.GetName() != "headless")
                {
                    Image? cap = GetViewport().GetTexture()?.GetImage();
                    if (cap is not null)
                    {
                        string p = Path.Combine(outDir, name);
                        cap.SavePng(p);
                        GD.Print($"PROJECTED_DECAL_CAPTURE: {p}");
                    }
                }
            }

            // 1. Intact wall decals (plus empty-air decoy that must be invisible)
            await CaptureAsync("01_intact_wall_decals.png", 6);

            // 2. Dense MBOIT smoke cloud directly in front of the left/center wall decals (right decal stays partly visible for A/B comparison)
            Vector3 smokeCenter = wallHit + wallNormal * 4.5f - tangent * 1.4f;
            for (int si = 0; si < 4; si++)
            {
                Vector3 off = tangent * ((si - 1.5f) * 1.3f) + Vector3.Up * 0.4f;
                main.Arena.Volumetrics.SpawnEmitter(
                    VolumetricEmitterPool.EmitterSmoke,
                    smokeCenter + off,
                    smokeCenter + off + Vector3.Up * 2.5f,
                    Vector3.Zero,
                    Vector3.Up * 0.3f,
                    radiusA0: 3.8f, radiusA1: 4.4f,
                    radiusB0: 4.0f, radiusB1: 4.8f,
                    density0: 3.2f, density1: 2.8f,
                    temp0: 0.0f, temp1: 0.0f,
                    tint0: new Color(0.84f, 0.84f, 0.86f),
                    tint1: new Color(0.74f, 0.75f, 0.78f),
                    lifetime: 12.0f,
                    flowSpeed: 0.1f,
                    softness: 0.25f,
                    drag: 2.0f,
                    buoyancy: 0.0f,
                    priority: 10);
            }
            await CaptureAsync("02_wall_decals_behind_smoke.png", 10);

            // 3. Breach/collapse the wall behind the decals -> 0% floating decals in empty air!
            main.Arena.Volumetrics.ClearAll();
            var fracs = new List<BuildingFractureEvent>();
            var rubbles = new List<TerrainStampEvent>();
            var sysHit = new System.Numerics.Vector3(wallHit.X, wallHit.Y, wallHit.Z);
            for (int k = 0; k < 8; k++)
            {
                sionCity.ApplyBlastDamage(sysHit, 16f, 1200f, fracs, rubbles);
            }
            foreach (var r in rubbles)
            {
                sionState.ApplyTerrainStamp(r, recordInLedger: true);
            }
            SyncScene(camPos, lookPt, WeatherPresets.ClearAlpine);
            Check(fracs.Count > 0, "Expected ApplyBlastDamage to fracture the targeted Sion wall");
            await CaptureAsync("03_breached_wall_zero_float.png", 6);

            // 4. High-altitude foggy view over Rhone -> river smoothly obscured by valley fog
            WeatherState fogWeather = WeatherPresets.ForMode(WeatherMode.OvercastFog, ArenaMapKind.Sion);
            Vector3 fogCam = new(42f, terr.SampleHeight(42f, 965f) + 210.0f, 965f);
            Vector3 fogLook = new(210f, terr.SampleHeight(210f, 790f) + 2.0f, 790f);
            SyncScene(fogCam, fogLook, fogWeather);
            await CaptureAsync("04_rhone_fog_altitude.png", 8);

            Check(_failures.Count == 0, $"Encountered {_failures.Count} failures");
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        exitCode = _failures.Count == 0 ? 0 : 1;
        GD.Print(exitCode == 0 ? "PROJECTED_DECAL_PROBE RESULT: PASS" : $"PROJECTED_DECAL_PROBE RESULT: FAIL ({_failures.Count})");
        Finish(exitCode);
    }

    private void SetupEnvironment()
    {
        GetViewport().UseTaa = true;
        var atmosphere = new AtmosphereSystem { Name = "AtmosphereSystem" };
        AddChild(atmosphere);
        atmosphere.ApplyMap(ArenaMapKind.Desert);
        atmosphere.Sun.RotationDegrees = new Vector3(-38f, 36f, 0f);
    }

    private void VerifyBakedVertexColors(string name, ArrayMesh mesh)
    {
        int surfCount = mesh.GetSurfaceCount();
        bool foundColor = false;
        float minR = 1f, maxR = 0f, minG = 1f, maxG = 0f, minB = 1f, maxB = 0f, minA = 1f, maxA = 0f;
        int totalVerts = 0;
        for (int s = 0; s < surfCount; s++)
        {
            var arrays = mesh.SurfaceGetArrays(s);
            if (arrays.Count > (int)Mesh.ArrayType.Color &&
                arrays[(int)Mesh.ArrayType.Color].VariantType == Variant.Type.PackedColorArray)
            {
                Color[] cols = arrays[(int)Mesh.ArrayType.Color].AsColorArray();
                foundColor = true;
                totalVerts += cols.Length;
                foreach (Color c in cols)
                {
                    if (c.R < minR) minR = c.R; if (c.R > maxR) maxR = c.R;
                    if (c.G < minG) minG = c.G; if (c.G > maxG) maxG = c.G;
                    if (c.B < minB) minB = c.B; if (c.B > maxB) maxB = c.B;
                    if (c.A < minA) minA = c.A; if (c.A > maxA) maxA = c.A;
                }
            }
        }
        GD.Print($"COLOR_0 [{name}]: verts={totalVerts} AO=[{minR:F2},{maxR:F2}] Edge=[{minG:F2},{maxG:F2}] Island=[{minB:F2},{maxB:F2}] Height=[{minA:F2},{maxA:F2}]");
        Check(foundColor && totalVerts > 0, $"{name} missing baked COLOR_0 array");
        Check(minR < 0.35f && maxR > 0.85f, $"{name} AO range too narrow [{minR:F2},{maxR:F2}]");
        Check(maxG > 0.65f, $"{name} Edge curvature max too low ({maxG:F2})");
        Check(maxA - minA > 0.15f, $"{name} Rest height span too small [{minA:F2},{maxA:F2}]");
    }

    private static ImageTexture LoadTextureWithMips(string path)
    {
        var img = Image.LoadFromFile(path);
        if (img is null)
        {
            throw new FileNotFoundException($"Could not load texture '{path}'", path);
        }
        img.GenerateMipmaps();
        return ImageTexture.CreateFromImage(img);
    }

    private static ShaderMaterial MakeMechPaintMat(
        Shader shader,
        Color baseColor,
        float metallic,
        float roughness,
        float wear,
        float grime,
        float mud,
        float mudTop = 1.45f)
    {
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("base_color", baseColor);
        mat.SetShaderParameter("metallic", metallic);
        mat.SetShaderParameter("roughness", roughness);
        mat.SetShaderParameter("wear", wear);
        mat.SetShaderParameter("grime", grime);
        mat.SetShaderParameter("mud", mud);
        mat.SetShaderParameter("mud_top", mudTop);
        return mat;
    }

    private static void ApplyMechPaintSurfaces(
        ArrayMesh mesh,
        ShaderMaterial armorMat,
        ShaderMaterial gunmetalMat,
        ShaderMaterial copperMat,
        ShaderMaterial orangeMat,
        ShaderMaterial markMat)
    {
        int n = mesh.GetSurfaceCount();
        for (int s = 0; s < n; s++)
        {
            Material? orig = mesh.SurfaceGetMaterial(s);
            string mName = (orig?.ResourceName ?? string.Empty).ToLowerInvariant();
            if (mName.Contains("glass") || mName.Contains("lamp") || mName.Contains("glow") || mName.Contains("cyan"))
            {
                continue;
            }
            if (mName.Contains("copper"))
            {
                mesh.SurfaceSetMaterial(s, copperMat);
            }
            else if (mName.Contains("signal") || mName.Contains("orange"))
            {
                mesh.SurfaceSetMaterial(s, orangeMat);
            }
            else if (mName.Contains("mark") || mName.Contains("stencil"))
            {
                mesh.SurfaceSetMaterial(s, markMat);
            }
            else if (mName.Contains("gunmetal") || mName.Contains("metal") || mName.Contains("steel") || mName.Contains("socket") || mName.Contains("pit") || mName.Contains("rubber"))
            {
                mesh.SurfaceSetMaterial(s, gunmetalMat);
            }
            else
            {
                mesh.SurfaceSetMaterial(s, armorMat);
            }
        }
    }

    private static ArrayMesh BuildBeveledShowcaseSlab(float w, float h, float d)
    {
        // Build a subdivided box with baked COLOR_0 (flat faces G=0, sharp edges G=1, AO=0.9, island=0.42)
        float hw = w * 0.5f, hh = h * 0.5f, hd = d * 0.5f;
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 dPt, Vector3 nrm, float edgeA, float edgeB, float edgeC, float edgeD)
        {
            void V(Vector3 p, Vector2 uv, float edge)
            {
                float restH = Math.Clamp((p.Y + 4.2f) / 6.0f, 0f, 1f);
                st.SetColor(new Color(0.92f, edge, 0.42f, restH));
                st.SetNormal(nrm);
                st.SetUV(uv);
                st.AddVertex(p);
            }
            // Clockwise front-face winding for Godot Spatial cull_back
            V(a, new Vector2(0, 1), edgeA);
            V(c, new Vector2(1, 0), edgeC);
            V(b, new Vector2(1, 1), edgeB);
            V(a, new Vector2(0, 1), edgeA);
            V(dPt, new Vector2(0, 0), edgeD);
            V(c, new Vector2(1, 0), edgeC);
        }

        // Front (+Z) subdivided 3x1 so center interior vertices have edge=0 and outer corners have edge=0.95
        float x0 = -hw, x1 = -hw * 0.72f, x2 = hw * 0.72f, x3 = hw;
        float y0 = -hh, y1 = -hh * 0.65f, y2 = hh * 0.65f, y3 = hh;
        float[] xs = { x0, x1, x2, x3 };
        float[] ys = { y0, y1, y2, y3 };
        float[,] edges = {
            { 0.95f, 0.85f, 0.85f, 0.95f },
            { 0.85f, 0.00f, 0.00f, 0.85f },
            { 0.85f, 0.00f, 0.00f, 0.85f },
            { 0.95f, 0.85f, 0.85f, 0.95f },
        };
        for (int iy = 0; iy < 3; iy++)
        {
            for (int ix = 0; ix < 3; ix++)
            {
                AddQuad(
                    new Vector3(xs[ix], ys[iy], hd),
                    new Vector3(xs[ix + 1], ys[iy], hd),
                    new Vector3(xs[ix + 1], ys[iy + 1], hd),
                    new Vector3(xs[ix], ys[iy + 1], hd),
                    Vector3.Back,
                    edges[iy, ix], edges[iy, ix + 1], edges[iy + 1, ix + 1], edges[iy + 1, ix]);
            }
        }
        // Back & sides
        AddQuad(new Vector3(hw, -hh, -hd), new Vector3(-hw, -hh, -hd), new Vector3(-hw, hh, -hd), new Vector3(hw, hh, -hd), Vector3.Forward, 0.9f, 0.9f, 0.9f, 0.9f);
        AddQuad(new Vector3(-hw, hh, hd), new Vector3(hw, hh, hd), new Vector3(hw, hh, -hd), new Vector3(-hw, hh, -hd), Vector3.Up, 0.95f, 0.95f, 0.95f, 0.95f);
        AddQuad(new Vector3(-hw, -hh, -hd), new Vector3(hw, -hh, -hd), new Vector3(hw, -hh, hd), new Vector3(-hw, -hh, hd), Vector3.Down, 0.95f, 0.95f, 0.95f, 0.95f);
        AddQuad(new Vector3(-hw, -hh, -hd), new Vector3(-hw, -hh, hd), new Vector3(-hw, hh, hd), new Vector3(-hw, hh, -hd), Vector3.Left, 0.95f, 0.95f, 0.95f, 0.95f);
        AddQuad(new Vector3(hw, -hh, hd), new Vector3(hw, -hh, -hd), new Vector3(hw, hh, -hd), new Vector3(hw, hh, hd), Vector3.Right, 0.95f, 0.95f, 0.95f, 0.95f);
        st.GenerateTangents();
        return st.Commit();
    }

    private static void AddSlabDecal(
        List<(Transform3D, Color)> list,
        Transform3D slabXf,
        float lx,
        float ly,
        float lz,
        float size,
        int tile,
        float heat,
        float opacity,
        float depth)
    {
        var localXf = new Transform3D(Basis.FromScale(new Vector3(size, size, 0.24f)), new Vector3(lx, ly, lz));
        list.Add((slabXf * localXf, new Color(tile, heat, opacity, depth)));
    }

    private static void TryAddRayDecal(
        List<(Transform3D, Color)> list,
        ArrayMesh mesh,
        Transform3D meshXf,
        Vector3 worldOrigin,
        Vector3 worldDir,
        float size,
        int tile,
        float heat,
        float opacity,
        float depth)
    {
        Transform3D inv = meshXf.AffineInverse();
        Vector3 localOrigin = inv * worldOrigin;
        Vector3 localDir = (inv.Basis * worldDir).Normalized();

        float bestT = float.PositiveInfinity;
        Vector3 bestN = Vector3.Back;

        for (int s = 0; s < mesh.GetSurfaceCount(); s++)
        {
            var arr = mesh.SurfaceGetArrays(s);
            if (arr.Count <= (int)Mesh.ArrayType.Vertex) continue;
            Vector3[] verts = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            int[]? indices = arr.Count > (int)Mesh.ArrayType.Index && arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array
                ? arr[(int)Mesh.ArrayType.Index].AsInt32Array()
                : null;
            int triCount = (indices is not null ? indices.Length : verts.Length) / 3;
            for (int t = 0; t < triCount; t++)
            {
                int i0 = indices is not null ? indices[t * 3] : t * 3;
                int i1 = indices is not null ? indices[t * 3 + 1] : t * 3 + 1;
                int i2 = indices is not null ? indices[t * 3 + 2] : t * 3 + 2;
                Vector3 v0 = verts[i0], v1 = verts[i1], v2 = verts[i2];
                if (RayTriangle(localOrigin, localDir, v0, v1, v2, out float hitT))
                {
                    if (hitT < bestT)
                    {
                        Vector3 fn = (v1 - v0).Cross(v2 - v0);
                        if (fn.LengthSquared() > 1e-10f)
                        {
                            fn = fn.Normalized();
                            if (fn.Dot(-localDir) < 0f) fn = -fn;
                            bestT = hitT;
                            bestN = fn;
                        }
                    }
                }
            }
        }

        if (!float.IsFinite(bestT))
        {
            return;
        }

        Vector3 worldHit = meshXf * (localOrigin + localDir * bestT);
        Vector3 worldN = (meshXf.Basis.Inverse().Transposed() * bestN).Normalized();
        Vector3 upRef = MathF.Abs(worldN.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 right = upRef.Cross(worldN).Normalized();
        Vector3 up = worldN.Cross(right).Normalized();
        var basis = new Basis(right * size, up * size, worldN * PomDecalPool.DefaultProjectionDepthM);
        list.Add((new Transform3D(basis, worldHit), new Color(tile, heat, opacity, depth)));
    }

    private static bool RayTriangle(Vector3 orig, Vector3 dir, Vector3 v0, Vector3 v1, Vector3 v2, out float t)
    {
        t = 0f;
        Vector3 e1 = v1 - v0;
        Vector3 e2 = v2 - v0;
        Vector3 pvec = dir.Cross(e2);
        float det = e1.Dot(pvec);
        if (MathF.Abs(det) < 1e-7f) return false;
        float invDet = 1f / det;
        Vector3 tvec = orig - v0;
        float u = tvec.Dot(pvec) * invDet;
        if (u < 0f || u > 1f) return false;
        Vector3 qvec = tvec.Cross(e1);
        float v = dir.Dot(qvec) * invDet;
        if (v < 0f || u + v > 1f) return false;
        t = e2.Dot(qvec) * invDet;
        return t > 0.01f;
    }
}
