using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using RustToDust.Core.Fireworks;
using SysVec3 = System.Numerics.Vector3;

namespace RustToDust.Client;

/// <summary>
/// Dedicated Sion GPU Fireworks Show Renderer (<see cref="IFireworksConsoleBridge"/>):
/// owns the 131,072-particle <see cref="GpuParticles3D"/> pyrotechnic pipeline,
/// 10 distinct <see cref="FireworkShellKind"/> archetypes + ascending mortar comets,
/// 32-beam Valère &amp; Tourbillon volumetric castle lasers (reusing <c>volumetric_capsule_beam.gdshader</c>),
/// 6-node <see cref="OmniLight3D"/> dynamic rooftop/castle/Rhône flash pool,
/// priority-2 <see cref="VolumetricEmitterPool"/> burst smoke puffs,
/// latency-compensated Music <see cref="AudioStreamPlayer"/>, and ZERO-delay beat-locked 3D pyrotechnic SFX.
/// </summary>
public partial class FireworksShowRenderer : Node3D, IFireworksConsoleBridge
{
    public const int ParticleCapacity = 131072;
    public const float MaxParticleLifetimeSec = 6.0f;
    public const int MaxLaserBeams = 32;
    public const int FlashLightPoolSize = 6;
    public const int MaxActiveStarTrackers = 512;

    // Subtype IDs matching client/fireworks_process.gdshader & client/fireworks_draw.gdshader
    private const int TypePrimaryStar = 0;
    private const int TypeTrailGlitter = 1;
    private const int TypeMortarComet = 2;
    private const int TypeStrobeStar = 3;
    private const int TypeDragonEggCrackle = 4;
    private const int TypeGroundMine = 5;
    private const int TypeBurstFlashHalo = 6;

    private const uint EmitFlagsAll = (uint)(
        GpuParticles3D.EmitFlags.Position |
        GpuParticles3D.EmitFlags.RotationScale |
        GpuParticles3D.EmitFlags.Velocity |
        GpuParticles3D.EmitFlags.Color |
        GpuParticles3D.EmitFlags.Custom);

    private const float SfxBurstMinSpacingSec = 0.022f;
    private const float SfxLaunchMinSpacingSec = 0.030f;

    private enum ShowPhase
    {
        Idle,
        Analyzing,
        Playing
    }

    private sealed record PreparedShow(
        string TrackLabel,
        AudioStream? Stream,
        FireworksShowPlan Plan,
        bool LoopOnComplete);

    private struct AscendingShellState
    {
        public int ShellIndex;
        public Vector3 PrevPos;
        public float TrailEmitAccum;
    }

    private struct ActiveStarTracker
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public Color PrimaryColor;
        public Color SecondaryColor;
        public float Age;
        public float MaxAge;
        public float Drag;
        public float Gravity;
        public float TrailInterval;
        public float TrailAccum;
        public float TrailSize;
        public float TrailLifetime;
        public int TrailType;
        public bool IsCrossetteSplit;
        public bool HasSplit;
        public bool IsCrackleBurst;
    }

    private struct DelayedCandleShot
    {
        public float TriggerTime;
        public Vector3 Origin;
        public Vector3 Velocity;
        public Color Color;
        public float Scale;
    }

    private struct FlashLightSlot
    {
        public OmniLight3D Light;
        public bool Active;
        public float Age;
        public float Duration;
        public float PeakEnergy;
        public float BaseRange;
        public Vector3 BurstOrigin;
        public Color BurstColor;
    }

    private ArenaAudioSystem? _audio;
    private VolumetricEmitterPool? _volumetrics;
    private Action? _onManualStop;

    private GpuParticles3D _particles = null!;
    private ShaderMaterial _processMat = null!;
    private ShaderMaterial _drawMat = null!;
    private MultiMesh _laserMm = null!;
    private MultiMeshInstance3D _laserMmi = null!;
    private ShaderMaterial _laserMat = null!;
    private AudioStreamPlayer _musicPlayer = null!;
    private readonly FlashLightSlot[] _flashLights = new FlashLightSlot[FlashLightPoolSize];

    private bool _initialized;
    private bool _isDummyAudio;
    private ShowPhase _phase = ShowPhase.Idle;
    private string _trackLabel = string.Empty;
    private string _lastError = string.Empty;
    private FireworksShowPlan? _activePlan;
    private AudioStream? _activeStream;
    private bool _loopOnComplete;
    private bool _showcaseDeterministicMode;

    // Show timeline & dispatch cursors
    private float _showTimeSec;
    private int _nextLaunchCursor;
    private int _nextBurstCursor;
    private float _lastLaunchSfxTime = -10f;
    private float _lastBurstSfxTime = -10f;
    private float _lastSmokeSpawnTime = -10f;

    // Active lightweight CPU trackers for ascent comets, trailing spokes/willows, crossettes, and Roman candle fans
    private readonly List<AscendingShellState> _ascending = new(48);
    private readonly List<ActiveStarTracker> _starTrackers = new(256);
    private readonly List<DelayedCandleShot> _pendingCandles = new(32);

    // Background Task.Run analysis coordination
    private readonly object _loadLock = new();
    private CancellationTokenSource? _loadCts;
    private PreparedShow? _readyShow;
    private string? _pendingLoadError;
    private int _loadGeneration;

    // Cached deterministic demo plan for instant showcase capture reuse
    private static PreparedShow? _cachedShowcaseDemo;

    private Vector3 _valleyWindVel = new(4.2f, 0f, -1.6f);
    private uint _rng = 0x20260101u;

    public void SetValleyWind(Vector3 windVelocity)
    {
        if (windVelocity.LengthSquared() > 0.25f)
        {
            _valleyWindVel = new Vector3(windVelocity.X, 0f, windVelocity.Z) * 1.15f;
        }
    }

    public bool IsActive => _phase != ShowPhase.Idle;
    public bool IsPlaying => _phase == ShowPhase.Playing;
    public bool IsAnalyzing => _phase == ShowPhase.Analyzing;
    public bool IsNyeAutoShow { get; private set; }
    public float CurrentShowTimeSec => _showTimeSec;
    public float CurrentDurationSec => _activePlan?.DurationSec ?? 0f;
    public int ActiveLaserCount { get; private set; }
    public int ActiveFlashCount { get; private set; }
    public long TotalEmittedParticles { get; private set; }
    public int TotalShellsBursted { get; private set; }

    public void BindDependencies(
        ArenaAudioSystem audio,
        VolumetricEmitterPool? volumetrics,
        Action? onManualStop = null)
    {
        _audio = audio;
        _volumetrics = volumetrics;
        _onManualStop = onManualStop;
    }

    public override void _Ready()
    {
        EnsureInitialized();
    }

    public override void _ExitTree()
    {
        ShutdownAndDispose();
    }

    public void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        _isDummyAudio = DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)
            || AudioServer.GetDriverName().Equals("Dummy", StringComparison.OrdinalIgnoreCase);

        EnsureMusicBusAndLimiter();

        // 1. Dedicated 131,072-particle GPU Fireworks pipeline (strictly isolated from combat GpuSparksSystem)
        Shader processShader = GD.Load<Shader>("res://fireworks_process.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://fireworks_process.gdshader");
        Shader drawShader = GD.Load<Shader>("res://fireworks_draw.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://fireworks_draw.gdshader");

        _processMat = new ShaderMaterial { Shader = processShader };
        _drawMat = new ShaderMaterial { Shader = drawShader };

        var quad = new QuadMesh
        {
            Size = Vector2.One,
            Material = _drawMat
        };

        _particles = new GpuParticles3D
        {
            Name = "FireworksGpuParticles3D",
            Amount = ParticleCapacity,
            LocalCoords = false,
            Emitting = true,
            AmountRatio = 0.0f, // Manual EmitParticle only; GPU process shader stays live
            Lifetime = MaxParticleLifetimeSec,
            FixedFps = 0,
            Explosiveness = 0.0f,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            VisibilityAabb = new Aabb(new Vector3(-1800f, -200f, -1800f), new Vector3(3600f, 2200f, 3600f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            ProcessMaterial = _processMat,
            DrawPass1 = quad
        };
        AddChild(_particles);

        // 2. Valere & Tourbillon Volumetric Castle Lasers reusing existing volumetric_capsule_beam.gdshader
        Shader beamShader = GD.Load<Shader>("res://volumetric_capsule_beam.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://volumetric_capsule_beam.gdshader");
        _laserMat = new ShaderMaterial { Shader = beamShader };

        _laserMm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = new BoxMesh { Size = Vector3.One },
            InstanceCount = MaxLaserBeams,
            VisibleInstanceCount = 0
        };
        _laserMmi = new MultiMeshInstance3D
        {
            Name = "CastleLaserBeams",
            Multimesh = _laserMm,
            MaterialOverride = _laserMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-1800f, -200f, -1800f), new Vector3(3600f, 3200f, 3600f)),
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(_laserMmi);

        // 3. 6-node OmniLight3D dynamic flash illumination pool (Sion rooftops, Valere, Tourbillon, Rhone)
        for (int i = 0; i < FlashLightPoolSize; i++)
        {
            var light = new OmniLight3D
            {
                Name = $"FireworkFlashLight_{i}",
                Visible = false,
                ShadowEnabled = false,
                LightEnergy = 0f,
                OmniRange = 360f,
                OmniAttenuation = 1.25f,
                LightSpecular = 0.85f
            };
            AddChild(light);
            _flashLights[i] = new FlashLightSlot
            {
                Light = light,
                Active = false
            };
        }

        // 4. Dedicated Music AudioStreamPlayer on the Music bus
        _musicPlayer = new AudioStreamPlayer
        {
            Name = "FireworksMusicPlayer",
            Bus = "Music",
            VolumeDb = -2.0f
        };
        AddChild(_musicPlayer);
    }

    // ─── IFireworksConsoleBridge ────────────────────────────────────────────────

    public string PlayTrack(string path)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Usage: fireworks play <path-to-wav-ogg-mp3>";
        }

        string trimmed = path.Trim().Trim('"');
        StopInternal(notifyManualStop: false);
        _phase = ShowPhase.Analyzing;
        _trackLabel = trimmed;
        _lastError = string.Empty;
        _showcaseDeterministicMode = false;

        int gen = BeginBackgroundLoad(out CancellationToken ct);
        int mixRate = ResolveSafeMixRate();

        _ = Task.Run(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                GodotAudioPcmLoader.DecodedAudioTrack decoded = GodotAudioPcmLoader.LoadAndDecode(trimmed, mixRate);
                ct.ThrowIfCancellationRequested();

                AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(decoded.Left, decoded.Right, decoded.SampleRate);
                ct.ThrowIfCancellationRequested();

                int seed = unchecked((int)Fnv1a32(decoded.DisplayName));
                FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: seed);
                ct.ThrowIfCancellationRequested();

                CommitPreparedShow(gen, new PreparedShow(decoded.DisplayName, decoded.Stream, plan, LoopOnComplete: false));
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer command or Stop()
            }
            catch (Exception ex)
            {
                CommitLoadError(gen, $"Fireworks load failed for '{trimmed}': {ex.Message}");
            }
        }, ct);

        return $"Fireworks: decoding & choreographing '{trimmed}' off-thread...";
    }

    public string StartDemo()
    {
        return StartDemoInternal(loopOnComplete: false, label: "Sion NYE Demo (120 BPM)", isNyeAutoShow: false);
    }

    public string Stop()
    {
        EnsureInitialized();
        bool wasActive = _phase != ShowPhase.Idle;
        StopInternal(notifyManualStop: true);
        return wasActive ? "Fireworks show stopped." : "Fireworks show is already idle.";
    }

    /// <summary>
    /// Stops playback, particles, castle lasers, and flash lights for session/map/window lifecycle
    /// transitions without invoking <c>_onManualStop</c> (so a lifecycle reset does not suppress
    /// a future Live Sion NYE auto-start).
    /// </summary>
    public void StopForLifecycle()
    {
        StopInternal(notifyManualStop: false);
    }

    public string GetStatus()
    {
        EnsureInitialized();
        if (!string.IsNullOrEmpty(_lastError) && _phase == ShowPhase.Idle)
        {
            return $"Fireworks: idle (last error: {_lastError})";
        }
        return _phase switch
        {
            ShowPhase.Idle => "Fireworks: idle. Use 'fireworks demo' or 'fireworks play <path>'.",
            ShowPhase.Analyzing => $"Fireworks: analyzing '{_trackLabel}' off-thread...",
            ShowPhase.Playing =>
                $"Fireworks: playing '{_trackLabel}' t={_showTimeSec:F1}s/{CurrentDurationSec:F1}s " +
                $"({(_activePlan?.TempoBpm ?? 0f):F0} BPM, shells={TotalShellsBursted}/{(_activePlan?.Shells.Length ?? 0)}, " +
                $"lasers={ActiveLaserCount}, flashes={ActiveFlashCount}, particles={TotalEmittedParticles}, loop={_loopOnComplete})",
            _ => "Fireworks: idle."
        };
    }

    /// <summary>
    /// Triggered automatically by <see cref="Main"/> during Live Sion New Year's Eve window
    /// (Dec 31 23:55 - Jan 1 00:30 local time). Loops seamlessly until the window ends or operator runs <c>fireworks stop</c>.
    /// </summary>
    public void StartNyeAutoShow()
    {
        EnsureInitialized();
        if (_phase != ShowPhase.Idle)
        {
            return;
        }
        StartDemoInternal(loopOnComplete: true, label: "Live Sion NYE Auto-Show", isNyeAutoShow: true);
    }

    /// <summary>
    /// Deterministically prepares and starts the NYE demo show for live Vulkan showcase capture
    /// (<c>--showcase nye_fireworks</c>), seeking to just before a peak Chorus/Finale Drop so the
    /// live GPU particle bursts, trails, castle lasers, and rooftop flash lights blossom naturally
    /// across the showcase frames.
    /// </summary>
    public float StartDemoForShowcaseCapture(float? overrideStartSec = null)
    {
        EnsureInitialized();
        StopInternal(notifyManualStop: false);

        PreparedShow prepared = _cachedShowcaseDemo ?? BuildShowcaseDemoSync();
        _cachedShowcaseDemo = prepared;

        StartPlan(prepared, deterministicClock: true);

        // Seek right before the Grand Finale Drop (28.0s) or Chorus Drop 1 (14.0s) so the live
        // showcase frames step directly through ascending comets -> full drop salvo burst -> willow droop + castle lasers!
        float startSec = overrideStartSec ?? FindBestShowcaseStartSec(prepared.Plan);
        SeekDeterministicTo(startSec);
        return startSec;
    }

    public void ShutdownAndDispose()
    {
        CancelBackgroundLoad();
        _phase = ShowPhase.Idle;
        _activePlan = null;
        _activeStream = null;
        _loopOnComplete = false;
        IsNyeAutoShow = false;
        _showcaseDeterministicMode = false;
        _ascending.Clear();
        _starTrackers.Clear();
        _pendingCandles.Clear();

        if (_initialized && IsInsideTree())
        {
            if (_musicPlayer is not null && GodotObject.IsInstanceValid(_musicPlayer) && _musicPlayer.Playing)
            {
                _musicPlayer.Stop();
            }
            if (_particles is not null && GodotObject.IsInstanceValid(_particles))
            {
                _particles.Emitting = false;
            }
            if (_laserMmi is not null && GodotObject.IsInstanceValid(_laserMmi))
            {
                _laserMmi.Visible = false;
            }
        }
    }

    // ─── Per-Frame Update ───────────────────────────────────────────────────────

    public void Update(float realDt, Vector3 listenerPos)
    {
        EnsureInitialized();

        // Check if off-thread analysis completed
        ConsumePendingLoadResult();

        if (_phase != ShowPhase.Playing || _activePlan is null)
        {
            // Decay any remaining flash lights cleanly even after stop
            UpdateFlashLights(realDt);
            return;
        }

        float dt = float.IsFinite(realDt) ? Math.Clamp(realDt, 0f, 0.10f) : 0f;
        AdvanceShowClock(dt);

        // 1. Launch new shells whose LaunchTime has arrived
        ShellEvent[] shells = _activePlan.Shells;
        while (_nextLaunchCursor < shells.Length && shells[_nextLaunchCursor].LaunchTime <= _showTimeSec)
        {
            HandleShellLaunch(_nextLaunchCursor, shells[_nextLaunchCursor], listenerPos);
            _nextLaunchCursor++;
        }

        // 2. Step ascending mortar comets with seamless trail-delta interpolation
        UpdateAscendingShells(dt);

        // 3. Detonate shells whose BurstTime has arrived (ZERO speed-of-sound SFX delay!)
        while (_nextBurstCursor < shells.Length && shells[_nextBurstCursor].BurstTime <= _showTimeSec)
        {
            HandleShellBurst(shells[_nextBurstCursor], listenerPos);
            _nextBurstCursor++;
        }

        // 4. Fire any staggered Roman Candle fan pearls
        UpdatePendingCandleShots(listenerPos);

        // 5. Step active hero star trails, Crossette 4-way splits, and Dragon-Egg late crackle sub-bursts
        UpdateActiveStarTrackers(dt, listenerPos);

        // 6. Update Valere & Tourbillon Volumetric Castle Lasers
        UpdateCastleLasers(_activePlan.Lasers, _showTimeSec);

        // 7. Decay 6-node OmniLight3D rooftop/castle/Rhone flash illumination
        UpdateFlashLights(dt);

        // 8. Check show completion (loop for NYE auto-show or return to idle)
        float endGraceSec = _activePlan.DurationSec + 4.5f;
        if (_showTimeSec >= endGraceSec)
        {
            if (_loopOnComplete)
            {
                RestartActivePlanForLoop();
            }
            else
            {
                StopInternal(notifyManualStop: false);
            }
        }
    }

    // ─── Background Analysis & Plan Start ───────────────────────────────────────

    private string StartDemoInternal(bool loopOnComplete, string label, bool isNyeAutoShow)
    {
        EnsureInitialized();
        StopInternal(notifyManualStop: false);
        IsNyeAutoShow = isNyeAutoShow;
        _phase = ShowPhase.Analyzing;
        _trackLabel = label;
        _lastError = string.Empty;
        _showcaseDeterministicMode = false;

        int gen = BeginBackgroundLoad(out CancellationToken ct);

        _ = Task.Run(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                StereoPcmBuffer pcm = FireworkDemoTrackSynth.SynthesizeDemoTrack();
                ct.ThrowIfCancellationRequested();

                AudioStreamWav stream = GodotAudioPcmLoader.BuildAudioStreamFromStereoFloat(pcm.Left, pcm.Right, pcm.SampleRate);
                ct.ThrowIfCancellationRequested();

                AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(pcm.Left, pcm.Right, pcm.SampleRate);
                ct.ThrowIfCancellationRequested();

                FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: 20260101);
                ct.ThrowIfCancellationRequested();

                CommitPreparedShow(gen, new PreparedShow(label, stream, plan, loopOnComplete));
            }
            catch (OperationCanceledException)
            {
                // Superseded
            }
            catch (Exception ex)
            {
                CommitLoadError(gen, $"Fireworks demo synthesis failed: {ex.Message}");
            }
        }, ct);

        return $"Fireworks: preparing {label} off-thread...";
    }

    private static PreparedShow BuildShowcaseDemoSync()
    {
        StereoPcmBuffer pcm = FireworkDemoTrackSynth.SynthesizeDemoTrack();
        AudioStreamWav stream = GodotAudioPcmLoader.BuildAudioStreamFromStereoFloat(pcm.Left, pcm.Right, pcm.SampleRate);
        AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(pcm.Left, pcm.Right, pcm.SampleRate);
        FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: 20260101);
        return new PreparedShow("Sion NYE Showcase", stream, plan, LoopOnComplete: false);
    }

    private static float FindBestShowcaseStartSec(FireworksShowPlan plan)
    {
        // Prefer the densest drop salvo burst cluster so all 5 launch batteries + castle lasers fire together.
        float bestDropTime = 14.0f;
        int bestSalvoCount = 0;
        for (int i = 0; i < plan.Shells.Length; i++)
        {
            if (!plan.Shells[i].IsDropSalvo)
            {
                continue;
            }
            float t = plan.Shells[i].BurstTime;
            int count = 0;
            for (int j = 0; j < plan.Shells.Length; j++)
            {
                if (MathF.Abs(plan.Shells[j].BurstTime - t) <= 0.35f)
                {
                    count++;
                }
            }
            if (count >= bestSalvoCount)
            {
                bestSalvoCount = count;
                bestDropTime = t;
            }
        }
        return MathF.Max(0.2f, bestDropTime - 1.15f);
    }

    private void StartPlan(PreparedShow prepared, bool deterministicClock)
    {
        _activePlan = prepared.Plan;
        _activeStream = prepared.Stream;
        _trackLabel = prepared.TrackLabel;
        _loopOnComplete = prepared.LoopOnComplete;
        _showcaseDeterministicMode = deterministicClock;

        _showTimeSec = 0f;
        _nextLaunchCursor = 0;
        _nextBurstCursor = 0;
        _lastLaunchSfxTime = -10f;
        _lastBurstSfxTime = -10f;
        _lastSmokeSpawnTime = -10f;
        TotalShellsBursted = 0;

        _ascending.Clear();
        _starTrackers.Clear();
        _pendingCandles.Clear();

        _particles.Restart();
        _particles.Emitting = true;
        _particles.AmountRatio = 0.0f;
        ClearLasersAndLights();

        if (!deterministicClock && !_isDummyAudio && _activeStream is not null)
        {
            _musicPlayer.Stream = _activeStream;
            _musicPlayer.Play(0.0f);
        }
        else if (_musicPlayer.Playing)
        {
            _musicPlayer.Stop();
        }

        _phase = ShowPhase.Playing;
        GD.Print($"FIREWORKS SHOW STARTED: '{_trackLabel}' dur={_activePlan.DurationSec:F1}s bpm={_activePlan.TempoBpm:F1} shells={_activePlan.Shells.Length} lasers={_activePlan.Lasers.Length}");
    }

    private void RestartActivePlanForLoop()
    {
        if (_activePlan is null)
        {
            return;
        }
        StartPlan(new PreparedShow(_trackLabel, _activeStream, _activePlan, _loopOnComplete), _showcaseDeterministicMode);
    }

    private void SeekDeterministicTo(float targetSec)
    {
        if (_activePlan is null)
        {
            return;
        }

        float clamped = Math.Clamp(targetSec, 0f, MathF.Max(0f, _activePlan.DurationSec - 0.1f));
        _showTimeSec = clamped;
        _ascending.Clear();
        _starTrackers.Clear();
        _pendingCandles.Clear();

        // Advance burst cursor past already-finished shells; seed any shell currently mid-ascent,
        // and pre-populate the lingering downwind-drifted burst smoke veil from the prior 24s of bursts!
        ShellEvent[] shells = _activePlan.Shells;
        _nextLaunchCursor = 0;
        _nextBurstCursor = 0;
        float lastSeededSmokeTime = -100f;
        while (_nextBurstCursor < shells.Length && shells[_nextBurstCursor].BurstTime < clamped)
        {
            ShellEvent past = shells[_nextBurstCursor];
            float smokeAge = clamped - past.BurstTime;
            if (!past.IsGroundEffect && smokeAge > 0.6f && smokeAge < 26.0f &&
                (past.BurstTime - lastSeededSmokeTime >= 1.15f || past.IsDropSalvo))
            {
                lastSeededSmokeTime = past.BurstTime;
                SpawnBurstSmokeCloud(ToGodot(past.BurstPosition), Math.Clamp(past.Scale, 0.7f, 1.7f), preAgeSec: smokeAge);
            }
            _nextBurstCursor++;
        }
        while (_nextLaunchCursor < shells.Length && shells[_nextLaunchCursor].LaunchTime < clamped)
        {
            ShellEvent s = shells[_nextLaunchCursor];
            if (!s.IsGroundEffect && s.BurstTime > clamped)
            {
                Vector3 curPos = ToGodot(s.EvaluateAscentPosition(clamped));
                _ascending.Add(new AscendingShellState
                {
                    ShellIndex = _nextLaunchCursor,
                    PrevPos = curPos,
                    TrailEmitAccum = 0f
                });
            }
            _nextLaunchCursor++;
        }
    }

    private void AdvanceShowClock(float dt)
    {
        if (!_showcaseDeterministicMode && !_isDummyAudio && _musicPlayer.Playing)
        {
            double rawSec = _musicPlayer.GetPlaybackPosition()
                + AudioServer.GetTimeSinceLastMix()
                - AudioServer.GetOutputLatency();
            if (double.IsFinite(rawSec) && rawSec >= 0.0)
            {
                // Monotonic clamp prevents output-latency micro-jitter from rewinding triggers
                _showTimeSec = MathF.Max(_showTimeSec, (float)rawSec);
                return;
            }
        }

        // Clean fallback for --headless / Dummy audio driver, showcase mode, or post-song reverberation tail
        _showTimeSec += dt;
    }

    private void StopInternal(bool notifyManualStop)
    {
        CancelBackgroundLoad();
        _phase = ShowPhase.Idle;
        _activePlan = null;
        _activeStream = null;
        _loopOnComplete = false;
        IsNyeAutoShow = false;
        _showcaseDeterministicMode = false;
        _showTimeSec = 0f;
        _nextLaunchCursor = 0;
        _nextBurstCursor = 0;

        _ascending.Clear();
        _starTrackers.Clear();
        _pendingCandles.Clear();

        if (_initialized)
        {
            if (_musicPlayer.Playing)
            {
                _musicPlayer.Stop();
            }
            _musicPlayer.Stream = null;
            _particles.Restart();
            _particles.Emitting = true;
            _particles.AmountRatio = 0.0f;
            ClearLasersAndLights();
        }

        if (notifyManualStop)
        {
            _onManualStop?.Invoke();
        }
    }

    private void ClearLasersAndLights()
    {
        ActiveLaserCount = 0;
        _laserMm.VisibleInstanceCount = 0;
        _laserMmi.Visible = false;

        ActiveFlashCount = 0;
        for (int i = 0; i < _flashLights.Length; i++)
        {
            _flashLights[i].Active = false;
            _flashLights[i].Light.Visible = false;
            _flashLights[i].Light.LightEnergy = 0f;
        }
    }

    private int BeginBackgroundLoad(out CancellationToken ct)
    {
        lock (_loadLock)
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            _readyShow = null;
            _pendingLoadError = null;
            _loadGeneration++;
            ct = _loadCts.Token;
            return _loadGeneration;
        }
    }

    private void CancelBackgroundLoad()
    {
        lock (_loadLock)
        {
            _loadGeneration++;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            _readyShow = null;
            _pendingLoadError = null;
        }
    }

    private void CommitPreparedShow(int generation, PreparedShow prepared)
    {
        lock (_loadLock)
        {
            if (generation != _loadGeneration)
            {
                return;
            }
            _readyShow = prepared;
        }
    }

    private void CommitLoadError(int generation, string error)
    {
        lock (_loadLock)
        {
            if (generation != _loadGeneration)
            {
                return;
            }
            _pendingLoadError = error;
        }
    }

    private void ConsumePendingLoadResult()
    {
        PreparedShow? ready = null;
        string? err = null;
        lock (_loadLock)
        {
            if (_readyShow is not null)
            {
                ready = _readyShow;
                _readyShow = null;
            }
            else if (_pendingLoadError is not null)
            {
                err = _pendingLoadError;
                _pendingLoadError = null;
            }
        }

        if (ready is not null)
        {
            StartPlan(ready, deterministicClock: false);
        }
        else if (err is not null)
        {
            _lastError = err;
            _phase = ShowPhase.Idle;
            GD.PushWarning(err);
        }
    }

    // ─── Shell Launch & Ascending Mortar Comets ─────────────────────────────────

    private void HandleShellLaunch(int shellIndex, in ShellEvent shell, Vector3 listenerPos)
    {
        Vector3 launchPos = ToGodot(shell.LaunchPosition);

        // Ground effects erupt directly on BurstTime, just play a subtle ignition thump at launch
        if (!shell.IsGroundEffect)
        {
            _ascending.Add(new AscendingShellState
            {
                ShellIndex = shellIndex,
                PrevPos = launchPos,
                TrailEmitAccum = 0f
            });

            // Small golden lift-charge flash at mortar battery
            Color liftGold = new(1.0f, 0.78f, 0.35f, 0.92f);
            for (int i = 0; i < 12; i++)
            {
                Vector3 v = new(NextSigned() * 6f, 12f + NextFloat() * 14f, NextSigned() * 6f);
                EmitParticle(launchPos, Vector3.Zero, v, liftGold, 0.32f, 0.35f + NextFloat() * 0.25f, TypeMortarComet, 2.2f);
            }
        }

        // ZERO-delay mortar launch SFX dead-on LaunchTime
        if (_showTimeSec - _lastLaunchSfxTime >= SfxLaunchMinSpacingSec)
        {
            _lastLaunchSfxTime = _showTimeSec;
            bool whistle = shell.Kind is FireworkShellKind.Spiral or FireworkShellKind.StrobePalm or FireworkShellKind.RomanCandleFan;
            string clip = whistle ? "firework_whistle" : "firework_mortar";
            float db = whistle ? -6.5f : (shell.IsDropSalvo ? -3.0f : -5.5f);
            float pitch = 0.88f + NextFloat() * 0.24f;
            _audio?.PlayFireworkSfx3D(clip, launchPos, db, pitch, listenerPos);
        }
    }

    private void UpdateAscendingShells(float dt)
    {
        if (_activePlan is null || _ascending.Count == 0)
        {
            return;
        }

        ShellEvent[] shells = _activePlan.Shells;
        for (int i = _ascending.Count - 1; i >= 0; i--)
        {
            AscendingShellState st = _ascending[i];
            ShellEvent shell = shells[st.ShellIndex];
            if (_showTimeSec >= shell.BurstTime)
            {
                _ascending.RemoveAt(i);
                continue;
            }

            Vector3 pos = ToGodot(shell.EvaluateAscentPosition(_showTimeSec));
            Vector3 vel = ToGodot(shell.EvaluateAscentVelocity(_showTimeSec));
            Vector3 delta = pos - st.PrevPos;
            st.PrevPos = pos;

            // Emit blazing mortar comet head + seamless trail-delta golden glitter tail
            Color headCol = new(1.0f, 0.90f, 0.62f, 1.0f);
            Color tailCol = LerpColor(new Color(1.0f, 0.72f, 0.26f, 0.95f), ToGodotColor(shell.Palette.Primary, 0.95f), 0.28f);

            EmitParticle(pos, delta * 0.35f, vel * 0.22f, headCol, 2.2f * shell.Scale, 0.22f, TypeMortarComet, 1.0f);

            st.TrailEmitAccum += dt * (shell.IsDropSalvo ? 115f : 82f);
            int tailCount = Math.Min(10, (int)st.TrailEmitAccum);
            if (tailCount > 0)
            {
                st.TrailEmitAccum -= tailCount;
                for (int k = 0; k < tailCount; k++)
                {
                    Vector3 sparkVel = vel * (0.08f + NextFloat() * 0.12f) + RandomUnitVector() * (5.5f + NextFloat() * 7.5f);
                    float life = 0.55f + NextFloat() * 0.60f;
                    EmitParticle(pos, delta, sparkVel, tailCol, 1.25f + NextFloat() * 0.55f, life, TypeTrailGlitter, 1.8f);
                }
            }

            _ascending[i] = st;
        }
    }

    // ─── All 10 Pyrotechnic Shell Archetypes ────────────────────────────────────

    private void HandleShellBurst(in ShellEvent shell, Vector3 listenerPos)
    {
        TotalShellsBursted++;

        Vector3 burstPos = shell.IsGroundEffect
            ? ToGodot(shell.LaunchPosition)
            : ToGodot(shell.BurstPosition);

        Color primary = ToGodotColor(shell.Palette.Primary, 1.0f);
        Color secondary = ToGodotColor(shell.Palette.Secondary, 1.0f);
        Color accent = ToGodotColor(shell.Palette.Accent, 1.0f);
        float scale = Math.Clamp(shell.Scale, 0.65f, 1.85f);

        // 1. Stationary atmospheric burst core flash halo (Type 6) — crisp restrained ignition glow
        float haloRadius = (shell.IsGroundEffect ? 16f : 32f) * scale;
        float haloLife = shell.IsDropSalvo ? 0.24f : 0.18f;
        EmitParticle(burstPos, Vector3.Zero, Vector3.Zero, primary with { A = 0.88f }, haloRadius, haloLife, TypeBurstFlashHalo, 0f);

        // 2. Archetype-specific star geometry & sub-trackers
        switch (shell.Kind)
        {
            case FireworkShellKind.Chrysanthemum:
                EmitChrysanthemum(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.Peony:
                EmitPeony(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.GoldenWillow:
                EmitGoldenWillow(burstPos, scale, primary, accent);
                break;
            case FireworkShellKind.Crossette:
                EmitCrossette(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.SaturnRing:
                EmitSaturnRing(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.Spiral:
                EmitSpiral(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.StrobePalm:
                EmitStrobePalm(burstPos, scale, primary, accent);
                break;
            case FireworkShellKind.CracklingDragonEggs:
                EmitCracklingDragonEggs(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.GroundMine:
                EmitGroundMine(burstPos, scale, primary, secondary, accent);
                break;
            case FireworkShellKind.RomanCandleFan:
                ScheduleRomanCandleFan(burstPos, scale, primary, secondary, accent);
                break;
            default:
                EmitPeony(burstPos, scale, primary, secondary, accent);
                break;
        }

        // 3. Dynamic OmniLight3D flash lighting Sion rooftops, Valere, Tourbillon & Rhone
        float flashEnergy = (shell.IsDropSalvo ? 95f : 58f) * scale;
        float flashRange = (shell.IsDropSalvo ? 720f : 540f) * MathF.Sqrt(scale);
        SpawnFlashLight(burstPos, primary, flashEnergy, flashRange, shell.IsDropSalvo ? 0.52f : 0.38f);

        // 4. Priority-2 VolumetricEmitterPool lingering, wind-drifting burst smoke trail (24-38s)
        //    Accumulates across the show and gets illuminated from within by subsequent shell flashes!
        if (!shell.IsGroundEffect && _volumetrics is not null && (_showTimeSec - _lastSmokeSpawnTime >= 0.45f || shell.IsDropSalvo))
        {
            _lastSmokeSpawnTime = _showTimeSec;
            SpawnBurstSmokeCloud(burstPos, scale, preAgeSec: 0f);
        }

        // 5. ZERO speed-of-sound delay SFX dead-on BurstTime!
        if (_showTimeSec - _lastBurstSfxTime >= SfxBurstMinSpacingSec)
        {
            _lastBurstSfxTime = _showTimeSec;
            bool crackle = shell.Kind == FireworkShellKind.CracklingDragonEggs;
            string clip = crackle ? "firework_crackle" : "firework_boom";
            float db = shell.IsDropSalvo ? 0.5f : (shell.IsGroundEffect ? -3.0f : -1.5f);
            float pitch = Math.Clamp(1.08f - 0.16f * scale + NextSigned() * 0.08f, 0.72f, 1.32f);
            _audio?.PlayFireworkSfx3D(clip, burstPos, db, pitch, listenerPos);
        }
    }

    private void EmitChrysanthemum(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Classic monumental chrysanthemum: wide blazing outer sphere + trailing spoke leaders + pistil core
        int outerCount = (int)(260 * scale);
        float outerSpeed = 136f * scale;
        for (int i = 0; i < outerCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, outerCount, jitter: 0.035f);
            float spd = outerSpeed * (0.94f + 0.12f * NextFloat());
            Color col = (i % 5 == 0) ? accent : primary;
            float life = 2.6f + NextFloat() * 0.90f;
            EmitParticle(center, Vector3.Zero, dir * spd, col, 2.4f * scale, life, TypePrimaryStar, 1.4f);
        }

        // Pistil inner sphere in contrasting secondary color
        int pistilCount = (int)(92 * scale);
        float pistilSpeed = 68f * scale;
        for (int i = 0; i < pistilCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, pistilCount, jitter: 0.045f);
            EmitParticle(center, Vector3.Zero, dir * pistilSpeed, secondary, 2.0f * scale, 2.0f + NextFloat() * 0.55f, TypePrimaryStar, 1.6f);
        }

        // Active spoke-trail leaders shedding seamless trail-delta glitter behind the expanding sphere
        int spokeCount = Math.Min(48, (int)(36 * scale));
        Color trailCol = LerpColor(primary, new Color(1.0f, 0.84f, 0.44f, 0.96f), 0.42f);
        for (int i = 0; i < spokeCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, spokeCount, jitter: 0.02f);
            AddStarTracker(new ActiveStarTracker
            {
                Position = center,
                Velocity = dir * (outerSpeed * 0.97f),
                PrimaryColor = trailCol,
                SecondaryColor = accent,
                Age = 0f,
                MaxAge = 1.45f,
                Drag = 1.4f,
                Gravity = 12.5f,
                TrailInterval = 0.028f,
                TrailAccum = 0f,
                TrailSize = 1.35f * scale,
                TrailLifetime = 1.25f,
                TrailType = TypeTrailGlitter
            });
        }
    }

    private void EmitPeony(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Crisp, clean spherical jewel bloom — massive vivid dual-tone concentric shells
        int outerCount = (int)(280 * scale);
        float outerSpeed = 128f * scale;
        for (int i = 0; i < outerCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, outerCount, jitter: 0.028f);
            float spd = outerSpeed * (0.95f + 0.10f * NextFloat());
            Color col = (i % 7 == 0) ? accent : primary;
            EmitParticle(center, Vector3.Zero, dir * spd, col, 2.7f * scale, 2.4f + NextFloat() * 0.80f, TypePrimaryStar, 1.4f);
        }

        int innerCount = (int)(115 * scale);
        float innerSpeed = 72f * scale;
        for (int i = 0; i < innerCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, innerCount, jitter: 0.038f);
            EmitParticle(center, Vector3.Zero, dir * innerSpeed, secondary, 2.2f * scale, 2.1f + NextFloat() * 0.60f, TypePrimaryStar, 1.6f);
        }
    }

    private void EmitGoldenWillow(Vector3 center, float scale, Color primary, Color accent)
    {
        // Iconic Japanese Kamuro / Golden Willow: wide weeping gold silk curtains draping over Valere & Tourbillon
        Color kamuroGold = new(1.0f, 0.78f, 0.28f, 1.0f);
        Color warmChampagne = new(1.0f, 0.90f, 0.56f, 0.98f);
        Color tipTint = LerpColor(kamuroGold, primary, 0.18f);

        int crownCount = (int)(260 * scale);
        float speed = 114f * scale;
        for (int i = 0; i < crownCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, crownCount, jitter: 0.045f);
            float spd = speed * (0.84f + 0.30f * NextFloat());
            Color col = (i % 4 == 0) ? warmChampagne : tipTint;
            float life = 3.9f + NextFloat() * 1.8f; // Up to 5.7s weeping curtain!
            EmitParticle(center, Vector3.Zero, dir * spd, col, 2.1f * scale, life, TypeTrailGlitter, 1.55f);
        }

        // Dense weeping curtain leaders continuously raining shimmering gold trails via trail-delta interpolation
        int frondCount = Math.Min(52, (int)(38 * scale));
        for (int i = 0; i < frondCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, frondCount, jitter: 0.03f);
            AddStarTracker(new ActiveStarTracker
            {
                Position = center,
                Velocity = dir * (speed * (0.90f + 0.16f * NextFloat())),
                PrimaryColor = kamuroGold,
                SecondaryColor = warmChampagne,
                Age = 0f,
                MaxAge = 2.45f,
                Drag = 1.65f,
                Gravity = 9.5f,
                TrailInterval = 0.026f,
                TrailAccum = 0f,
                TrailSize = 1.45f * scale,
                TrailLifetime = 2.15f,
                TrailType = TypeTrailGlitter
            });
        }
    }

    private void EmitCrossette(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Heavy bright comet stars that fly outward and cleanly split 4-ways into geometric crosses!
        int cometCount = Math.Min(24, Math.Max(14, (int)(18 * scale)));
        float speed = 118f * scale;
        for (int i = 0; i < cometCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, cometCount, jitter: 0.04f);
            Vector3 vel = dir * (speed * (0.92f + 0.14f * NextFloat()));
            Color col = (i % 2 == 0) ? primary : secondary;

            EmitParticle(center, Vector3.Zero, vel, accent, 3.0f * scale, 0.78f, TypeMortarComet, 1.2f);

            AddStarTracker(new ActiveStarTracker
            {
                Position = center,
                Velocity = vel,
                PrimaryColor = col,
                SecondaryColor = accent,
                Age = 0f,
                MaxAge = 0.62f + NextFloat() * 0.12f,
                Drag = 1.2f,
                Gravity = 12.5f,
                TrailInterval = 0.024f,
                TrailAccum = 0f,
                TrailSize = 1.35f * scale,
                TrailLifetime = 0.85f,
                TrailType = TypeTrailGlitter,
                IsCrossetteSplit = true,
                HasSplit = false
            });
        }
    }

    private void EmitSaturnRing(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Unmistakable monumental tilted Double-Ring Saturn silhouette + glowing planet sphere core
        Vector3 tiltNormal = new Vector3(NextSigned() * 0.40f, 0.86f, NextSigned() * 0.40f).Normalized();
        BuildOrthoBasis(tiltNormal, out Vector3 ringU, out Vector3 ringV);

        // Outer blazing equatorial ring
        int outerRingCount = (int)(140 * scale);
        float outerRingSpeed = 148f * scale;
        for (int i = 0; i < outerRingCount; i++)
        {
            float ang = (i / (float)outerRingCount) * MathF.Tau;
            Vector3 dir = (ringU * MathF.Cos(ang) + ringV * MathF.Sin(ang) + tiltNormal * (NextSigned() * 0.022f)).Normalized();
            EmitParticle(center, Vector3.Zero, dir * outerRingSpeed, primary, 2.7f * scale, 2.7f + NextFloat() * 0.65f, TypePrimaryStar, 1.4f);
        }

        // Inner accent ring (slightly counter-tilted for double-ring depth)
        int innerRingCount = (int)(96 * scale);
        float innerRingSpeed = 104f * scale;
        Vector3 tilt2 = (tiltNormal + ringU * 0.18f).Normalized();
        BuildOrthoBasis(tilt2, out Vector3 ringU2, out Vector3 ringV2);
        for (int i = 0; i < innerRingCount; i++)
        {
            float ang = (i / (float)innerRingCount) * MathF.Tau;
            Vector3 dir = (ringU2 * MathF.Cos(ang) + ringV2 * MathF.Sin(ang)).Normalized();
            EmitParticle(center, Vector3.Zero, dir * innerRingSpeed, accent, 2.3f * scale, 2.5f + NextFloat() * 0.60f, TypePrimaryStar, 1.45f);
        }

        // Central Saturn planet sphere core
        int coreCount = (int)(110 * scale);
        float coreSpeed = 58f * scale;
        for (int i = 0; i < coreCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, coreCount, jitter: 0.04f);
            EmitParticle(center, Vector3.Zero, dir * coreSpeed, secondary, 2.3f * scale, 2.4f + NextFloat() * 0.55f, TypePrimaryStar, 1.55f);
        }
    }

    private void EmitSpiral(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Multi-arm logarithmic pinwheel galaxy burst tilted toward Place de la Planta & Sion valley
        Vector3 planeNormal = new Vector3(-0.45f + NextSigned() * 0.25f, 0.30f + NextFloat() * 0.25f, 0.84f).Normalized();
        BuildOrthoBasis(planeNormal, out Vector3 uAxis, out Vector3 vAxis);

        const int arms = 3;
        int starsPerArm = (int)(78 * scale);
        float maxSpeed = 148f * scale;

        for (int arm = 0; arm < arms; arm++)
        {
            float baseAngle = arm * (MathF.Tau / arms);
            Color armColor = arm == 0 ? primary : (arm == 1 ? secondary : accent);

            for (int k = 0; k < starsPerArm; k++)
            {
                float frac = (k + 1) / (float)starsPerArm;
                float theta = baseAngle + frac * MathF.Tau * 1.45f;
                float spd = maxSpeed * (0.18f + 0.82f * frac);
                Vector3 dir = (uAxis * MathF.Cos(theta) + vAxis * MathF.Sin(theta) + planeNormal * (NextSigned() * 0.05f)).Normalized();
                float life = 2.1f + frac * 1.25f;
                int pType = (k % 3 == 0) ? TypeTrailGlitter : TypePrimaryStar;
                EmitParticle(center, Vector3.Zero, dir * spd, armColor, (1.8f + 1.1f * frac) * scale, life, pType, 1.45f);
            }
        }
    }

    private void EmitStrobePalm(Vector3 center, float scale, Color primary, Color accent)
    {
        // Thick arching golden palm fronds + blinding 14 Hz magnesium strobe crown
        Color palmGold = new(1.0f, 0.82f, 0.34f, 1.0f);
        int frondCount = 12;
        float frondSpeed = 126f * scale;

        for (int i = 0; i < frondCount; i++)
        {
            float az = (i / (float)frondCount) * MathF.Tau + NextSigned() * 0.14f;
            float elev = 0.18f + NextFloat() * 0.56f;
            Vector3 dir = new(MathF.Cos(az) * MathF.Cos(elev), MathF.Sin(elev), MathF.Sin(az) * MathF.Cos(elev));

            EmitParticle(center, Vector3.Zero, dir * frondSpeed, palmGold, 3.0f * scale, 2.5f, TypeMortarComet, 1.5f);

            AddStarTracker(new ActiveStarTracker
            {
                Position = center,
                Velocity = dir * frondSpeed,
                PrimaryColor = palmGold,
                SecondaryColor = accent,
                Age = 0f,
                MaxAge = 1.75f,
                Drag = 1.55f,
                Gravity = 11.5f,
                TrailInterval = 0.022f,
                TrailAccum = 0f,
                TrailSize = 1.55f * scale,
                TrailLifetime = 1.65f,
                TrailType = TypeTrailGlitter
            });
        }

        // Dense 14 Hz strobe star halo surrounding the palm
        int strobeCount = (int)(220 * scale);
        float strobeSpeed = 118f * scale;
        for (int i = 0; i < strobeCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, strobeCount, jitter: 0.06f);
            float spd = strobeSpeed * (0.52f + 0.56f * NextFloat());
            Color col = (i % 3 == 0) ? primary : accent;
            EmitParticle(center, Vector3.Zero, dir * spd, col, 2.5f * scale, 2.9f + NextFloat() * 1.15f, TypeStrobeStar, 1.65f);
        }
    }

    private void EmitCracklingDragonEggs(Vector3 center, float scale, Color primary, Color secondary, Color accent)
    {
        // Broad sphere of Dragon-Egg titanium pellets that glide then erupt into chaotic crackling flashes
        int eggCount = (int)(260 * scale);
        float speed = 128f * scale;
        Color titaniumWhiteGold = new(1.0f, 0.92f, 0.72f, 1.0f);

        for (int i = 0; i < eggCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, eggCount, jitter: 0.06f);
            float spd = speed * (0.70f + 0.38f * NextFloat());
            Color col = (i % 4 == 0) ? primary : titaniumWhiteGold;
            EmitParticle(center, Vector3.Zero, dir * spd, col, 2.4f * scale, 2.3f + NextFloat() * 1.05f, TypeDragonEggCrackle, 1.6f);
        }

        // Secondary crackle clusters that pop mid-flight into dazzling white-gold snap bursts
        int clusterCount = Math.Min(20, (int)(16 * scale));
        for (int i = 0; i < clusterCount; i++)
        {
            Vector3 dir = FibonacciSphereDirection(i, clusterCount, jitter: 0.08f);
            AddStarTracker(new ActiveStarTracker
            {
                Position = center,
                Velocity = dir * (speed * 0.86f),
                PrimaryColor = titaniumWhiteGold,
                SecondaryColor = secondary,
                Age = 0f,
                MaxAge = 0.78f + NextFloat() * 0.35f,
                Drag = 1.55f,
                Gravity = 11.5f,
                TrailInterval = 0.055f,
                TrailAccum = 0f,
                TrailSize = 1.15f * scale,
                TrailLifetime = 0.65f,
                TrailType = TypeTrailGlitter,
                IsCrackleBurst = true
            });
        }
    }

    private void EmitGroundMine(Vector3 origin, float scale, Color primary, Color secondary, Color accent)
    {
        // Explosive upward cone barrage straight out of the ridge/barge battery
        int count = (int)(210 * scale);
        for (int i = 0; i < count; i++)
        {
            float az = NextFloat() * MathF.Tau;
            float spread = MathF.Pow(NextFloat(), 0.65f) * 0.56f;
            Vector3 dir = new(
                MathF.Sin(spread) * MathF.Cos(az),
                MathF.Cos(spread),
                MathF.Sin(spread) * MathF.Sin(az));

            float spd = (82f + NextFloat() * 82f) * scale;
            Color col = (i % 5 == 0) ? accent : ((i % 2 == 0) ? primary : secondary);
            int pType = (i % 4 == 0) ? TypeTrailGlitter : TypeGroundMine;
            EmitParticle(origin + new Vector3(0f, 1.8f, 0f), Vector3.Zero, dir * spd, col, 2.2f * scale, 1.8f + NextFloat() * 1.0f, pType, 1.5f);
        }
    }

    private void ScheduleRomanCandleFan(Vector3 origin, float scale, Color primary, Color secondary, Color accent)
    {
        // Rapid sweeping fan of 7 glowing pearls arched across the Sion skyline over 0.54s
        const int shots = 7;
        Vector3 fanRight = new Vector3(0.85f, 0f, 0.52f).Normalized();

        for (int i = 0; i < shots; i++)
        {
            float u = (i / (float)(shots - 1)) * 2f - 1f;
            float tiltRad = u * 0.54f;
            Vector3 dir = (Vector3.Up * MathF.Cos(tiltRad) + fanRight * MathF.Sin(tiltRad)).Normalized();
            float spd = (112f + MathF.Abs(u) * 16f) * scale;
            Color col = (i % 3 == 0) ? primary : ((i % 3 == 1) ? secondary : accent);

            _pendingCandles.Add(new DelayedCandleShot
            {
                TriggerTime = _showTimeSec + i * 0.085f,
                Origin = origin + new Vector3(0f, 2.0f, 0f),
                Velocity = dir * spd,
                Color = col,
                Scale = scale
            });
        }
    }

    private void UpdatePendingCandleShots(Vector3 listenerPos)
    {
        if (_pendingCandles.Count == 0)
        {
            return;
        }

        for (int i = _pendingCandles.Count - 1; i >= 0; i--)
        {
            DelayedCandleShot shot = _pendingCandles[i];
            if (_showTimeSec < shot.TriggerTime)
            {
                continue;
            }
            _pendingCandles.RemoveAt(i);

            // Launch bright pearl + short trailing glitter arc
            EmitParticle(shot.Origin, Vector3.Zero, shot.Velocity, shot.Color, 2.6f * shot.Scale, 1.9f, TypeGroundMine, 1.3f);
            for (int k = 0; k < 16; k++)
            {
                Vector3 spray = shot.Velocity * (0.65f + NextFloat() * 0.35f) + RandomUnitVector() * 9.5f;
                EmitParticle(shot.Origin, Vector3.Zero, spray, shot.Color, 1.35f * shot.Scale, 0.95f + NextFloat() * 0.50f, TypeTrailGlitter, 1.8f);
            }

            AddStarTracker(new ActiveStarTracker
            {
                Position = shot.Origin,
                Velocity = shot.Velocity,
                PrimaryColor = shot.Color,
                SecondaryColor = new Color(1f, 0.95f, 0.75f, 1f),
                Age = 0f,
                MaxAge = 1.25f,
                Drag = 1.3f,
                Gravity = 12.5f,
                TrailInterval = 0.025f,
                TrailAccum = 0f,
                TrailSize = 1.25f * shot.Scale,
                TrailLifetime = 0.95f,
                TrailType = TypeTrailGlitter
            });

            if (_showTimeSec - _lastLaunchSfxTime >= 0.07f)
            {
                _lastLaunchSfxTime = _showTimeSec;
                _audio?.PlayFireworkSfx3D("firework_mortar", shot.Origin, -7.5f, 1.25f + NextFloat() * 0.25f, listenerPos);
            }
        }
    }

    private void UpdateActiveStarTrackers(float dt, Vector3 listenerPos)
    {
        if (_starTrackers.Count == 0 || dt <= 0f)
        {
            return;
        }

        for (int i = _starTrackers.Count - 1; i >= 0; i--)
        {
            ActiveStarTracker tr = _starTrackers[i];
            tr.Age += dt;

            Vector3 prevPos = tr.Position;
            float spd = tr.Velocity.Length();
            float dragStep = MathF.Min(0.65f, (tr.Drag * 0.0045f * spd + tr.Drag * 0.18f) * dt);
            tr.Velocity -= tr.Velocity * dragStep;
            tr.Velocity.Y -= tr.Gravity * dt;
            tr.Position += tr.Velocity * dt;
            Vector3 delta = tr.Position - prevPos;

            // Emit continuous trail sparks with exact trail-delta interpolation (pos - rand * delta)
            tr.TrailAccum += dt;
            int emitCount = 0;
            while (tr.TrailAccum >= tr.TrailInterval && emitCount < 4)
            {
                tr.TrailAccum -= tr.TrailInterval;
                emitCount++;
                Vector3 trailVel = tr.Velocity * 0.16f + RandomUnitVector() * 4.0f;
                float temp = Math.Clamp(1.0f - 0.50f * (tr.Age / MathF.Max(0.05f, tr.MaxAge)), 0.28f, 1.0f);
                Color col = tr.PrimaryColor with { A = temp };
                EmitParticle(tr.Position, delta, trailVel, col, tr.TrailSize, tr.TrailLifetime * (0.75f + 0.35f * NextFloat()), tr.TrailType, 1.8f);
            }

            if (tr.Age >= tr.MaxAge)
            {
                if (tr.IsCrossetteSplit && !tr.HasSplit)
                {
                    TriggerCrossetteFourWaySplit(tr, listenerPos);
                }
                else if (tr.IsCrackleBurst)
                {
                    TriggerDragonEggMicroBurst(tr);
                }
                _starTrackers.RemoveAt(i);
            }
            else
            {
                _starTrackers[i] = tr;
            }
        }
    }

    private void TriggerCrossetteFourWaySplit(in ActiveStarTracker tr, Vector3 listenerPos)
    {
        Vector3 fwd = tr.Velocity.LengthSquared() > 1e-3f ? tr.Velocity.Normalized() : Vector3.Up;
        BuildOrthoBasis(fwd, out Vector3 u, out Vector3 v);

        // 4-way crisp orthogonal crossette split!
        ReadOnlySpan<Vector3> splitDirs = stackalloc Vector3[] { u, -u, v, -v };
        float splitSpeed = 68f;
        for (int s = 0; s < 4; s++)
        {
            Vector3 subVel = tr.Velocity * 0.32f + splitDirs[s] * splitSpeed;
            for (int k = 0; k < 6; k++)
            {
                Vector3 jitterVel = subVel * (0.86f + 0.22f * NextFloat()) + RandomUnitVector() * 3.5f;
                Color c = k == 0 ? tr.SecondaryColor : tr.PrimaryColor;
                EmitParticle(tr.Position, Vector3.Zero, jitterVel, c, k == 0 ? 2.4f : 1.35f, 1.35f + NextFloat() * 0.50f, k == 0 ? TypePrimaryStar : TypeTrailGlitter, 1.5f);
            }
        }

        // Tiny flash halo at each split node
        EmitParticle(tr.Position, Vector3.Zero, Vector3.Zero, tr.SecondaryColor with { A = 0.85f }, 16f, 0.16f, TypeBurstFlashHalo, 0f);

        if (_showTimeSec - _lastBurstSfxTime >= 0.09f)
        {
            _lastBurstSfxTime = _showTimeSec;
            _audio?.PlayFireworkSfx3D("firework_crackle", tr.Position, -6.5f, 1.18f + NextFloat() * 0.2f, listenerPos);
        }
    }

    private void TriggerDragonEggMicroBurst(in ActiveStarTracker tr)
    {
        for (int k = 0; k < 18; k++)
        {
            Vector3 v = RandomUnitVector() * (28f + NextFloat() * 28f);
            Color c = (k % 3 == 0) ? tr.SecondaryColor : tr.PrimaryColor;
            EmitParticle(tr.Position, Vector3.Zero, v, c, 1.85f, 0.65f + NextFloat() * 0.42f, TypeDragonEggCrackle, 1.7f);
        }
    }

    private void AddStarTracker(in ActiveStarTracker tracker)
    {
        if (_starTrackers.Count >= MaxActiveStarTrackers)
        {
            return;
        }
        _starTrackers.Add(tracker);
    }

    // ─── Valere & Tourbillon Volumetric Castle Lasers ───────────────────────────

    private void UpdateCastleLasers(LaserEvent[] lasers, float showTime)
    {
        int beamIdx = 0;

        for (int i = 0; i < lasers.Length && beamIdx < MaxLaserBeams; i++)
        {
            LaserEvent ev = lasers[i];
            if (showTime < ev.StartTime || showTime > ev.EndTime)
            {
                continue;
            }

            float dur = MathF.Max(0.05f, ev.EndTime - ev.StartTime);
            float localT = showTime - ev.StartTime;
            float env = MathF.Min(1f, localT / 0.18f) * MathF.Min(1f, (ev.EndTime - showTime) / 0.28f);
            if (env <= 0.01f)
            {
                continue;
            }

            Vector3 origin = ToGodot(ev.Origin);
            Vector3 baseDir = ToGodot(ev.TargetDirection);
            if (baseDir.LengthSquared() < 1e-4f)
            {
                baseDir = Vector3.Up;
            }
            else
            {
                baseDir = baseDir.Normalized();
            }

            BuildOrthoBasis(baseDir, out Vector3 right, out Vector3 forward);

            int shafts = ev.Pattern switch
            {
                LaserPatternKind.InfiniteSkywardBeam => 2,
                LaserPatternKind.FinaleConvergence => 3,
                LaserPatternKind.CrossCastleBeam => 3,
                _ => 3
            };

            float spreadRad = Mathf.DegToRad(Math.Clamp(ev.SpreadDegrees * 1.45f, 16f, 82f));
            float beamLen = ev.IsInfiniteBeam ? 2400f : 920f;
            float outerRadius = ev.IsInfiniteBeam ? 2.4f : 1.75f;
            float strobeMod = 1.0f;
            if (ev.Pattern == LaserPatternKind.StrobePulse)
            {
                float wave = MathF.Sin(showTime * 16f * MathF.Tau + ev.EventId * 1.7f);
                strobeMod = wave > 0.0f ? 1.35f : 0.18f;
            }

            float intensity = Math.Clamp(ev.Intensity, 0.35f, 2.0f) * env * strobeMod;
            Color hdrTint = new(
                ev.Color.R * 3.4f * intensity,
                ev.Color.G * 3.4f * intensity,
                ev.Color.B * 3.4f * intensity,
                Math.Clamp(0.28f * env * (0.55f + 0.45f * strobeMod), 0.04f, 0.44f));

            for (int s = 0; s < shafts && beamIdx < MaxLaserBeams; s++)
            {
                float u = shafts > 1 ? (s / (float)(shafts - 1)) * 2f - 1f : 0f;
                Vector3 dir = EvaluateLaserShaftDirection(ev, baseDir, right, forward, u, spreadRad, showTime);
                Vector3 farEnd = origin + dir * beamLen;

                // Orient capsule from farEnd -> origin so volumetric_capsule_beam tailFade keeps the
                // castle battlement emitter crisp while tapering atmospherically into the night sky!
                SubmitLaserCapsule(
                    ref beamIdx,
                    start: farEnd,
                    end: origin,
                    outerRadius: outerRadius,
                    hdrTint: hdrTint,
                    coreSharpness: 3.2f,
                    coreRadiusFrac: 0.16f,
                    tailFade: ev.IsInfiniteBeam ? 0.72f : 0.86f,
                    modePulse: 3.5f + s * 0.4f);
            }
        }

        ActiveLaserCount = beamIdx;
        _laserMm.VisibleInstanceCount = beamIdx;
        _laserMmi.Visible = beamIdx > 0;
    }

    private Vector3 EvaluateLaserShaftDirection(
        in LaserEvent ev,
        Vector3 baseDir,
        Vector3 right,
        Vector3 forward,
        float u,
        float spreadRad,
        float showTime)
    {
        float phase = showTime * ev.SweepSpeedRadPerSec + ev.EventId * 0.9f;
        switch (ev.Pattern)
        {
            case LaserPatternKind.FanSweep:
            {
                float sweep = MathF.Sin(phase) * 0.42f;
                float a = u * spreadRad * 0.55f + sweep;
                float pitchTilt = MathF.Cos(phase * 0.7f) * 0.12f;
                return (baseDir + right * MathF.Sin(a) + forward * pitchTilt).Normalized();
            }
            case LaserPatternKind.ConeSearch:
            {
                float az = phase + u * MathF.PI;
                float coneR = MathF.Sin(spreadRad * 0.45f);
                return (baseDir + (right * MathF.Cos(az) + forward * MathF.Sin(az)) * coneR).Normalized();
            }
            case LaserPatternKind.CrossCastleBeam:
            {
                // Cross shafts sweeping between Valere & Tourbillon towers
                Vector3 otherCastle = ev.Site == LaserBankSite.Valere
                    ? ToGodot(_activePlan!.Venue.TourbillonLaserOrigin)
                    : ToGodot(_activePlan!.Venue.ValereLaserOrigin);
                Vector3 origin = ToGodot(ev.Origin);
                Vector3 toOther = (otherCastle + new Vector3(0f, 175f + u * 65f + MathF.Sin(phase) * 45f, 0f) - origin).Normalized();
                return (toOther + right * (u * 0.14f)).Normalized();
            }
            case LaserPatternKind.InfiniteSkywardBeam:
            {
                float gentleSway = MathF.Sin(phase * 0.5f + u * 1.4f) * 0.08f;
                return (Vector3.Up + right * (u * 0.14f + gentleSway) + forward * (MathF.Cos(phase * 0.4f) * 0.06f)).Normalized();
            }
            case LaserPatternKind.FinaleConvergence:
            {
                // Cathedral sky-pyramid converging high above the Valere-Tourbillon saddle!
                Vector3 apex = new(215f, 430f + MathF.Sin(phase) * 35f, -345f);
                Vector3 toApex = (apex - ToGodot(ev.Origin)).Normalized();
                return (toApex + right * (u * 0.16f) + forward * (MathF.Cos(phase + u) * 0.06f)).Normalized();
            }
            default:
            {
                float a = u * spreadRad * 0.5f + MathF.Sin(phase) * 0.25f;
                return (baseDir + right * MathF.Sin(a)).Normalized();
            }
        }
    }

    private void SubmitLaserCapsule(
        ref int beamIdx,
        Vector3 start,
        Vector3 end,
        float outerRadius,
        Color hdrTint,
        float coreSharpness,
        float coreRadiusFrac,
        float tailFade,
        float modePulse)
    {
        if (beamIdx >= MaxLaserBeams)
        {
            return;
        }

        Vector3 delta = end - start;
        float len = delta.Length();
        Vector3 dir = len > 0.01f ? delta / len : Vector3.Forward;
        Vector3 up = MathF.Abs(dir.Dot(Vector3.Up)) > 0.95f ? Vector3.Right : Vector3.Up;
        Basis lookBasis = Basis.LookingAt(dir, up);
        Vector3 mid = (start + end) * 0.5f;
        float r = MathF.Max(0.10f, outerRadius);
        Vector3 scale = new(2f * r, 2f * r, len + 2f * r);

        _laserMm.SetInstanceTransform(beamIdx, new Transform3D(lookBasis * Basis.FromScale(scale), mid));
        _laserMm.SetInstanceColor(beamIdx, hdrTint);
        _laserMm.SetInstanceCustomData(beamIdx, new Color(coreSharpness, coreRadiusFrac, tailFade, modePulse));
        beamIdx++;
    }

    // ─── 6-Node OmniLight3D Dynamic Flash Pool ──────────────────────────────────

    private void SpawnFlashLight(Vector3 burstPos, Color color, float peakEnergy, float range, float durationSec)
    {
        int chosen = -1;
        float lowestEnergy = float.MaxValue;

        for (int i = 0; i < _flashLights.Length; i++)
        {
            if (!_flashLights[i].Active)
            {
                chosen = i;
                break;
            }
            if (_flashLights[i].Light.LightEnergy < lowestEnergy)
            {
                lowestEnergy = _flashLights[i].Light.LightEnergy;
                chosen = i;
            }
        }

        if (chosen < 0)
        {
            return;
        }

        ref FlashLightSlot slot = ref _flashLights[chosen];
        slot.Active = true;
        slot.Age = 0f;
        slot.Duration = MathF.Max(0.14f, durationSec);
        slot.PeakEnergy = peakEnergy;
        slot.BaseRange = range;
        slot.BurstOrigin = burstPos;
        slot.BurstColor = color;

        // Place OmniLight3D slightly lower toward rooftops/castles so Sion Old Town facades, Valere,
        // Tourbillon limestone & Rhone water catch genuine colored specular & diffuse flashes!
        Vector3 lightPos = new(burstPos.X, MathF.Min(burstPos.Y * 0.65f + 28f, 195f), burstPos.Z);
        slot.Light.GlobalPosition = lightPos;
        slot.Light.LightColor = new Color(
            Math.Clamp(color.R * 0.85f + 0.15f, 0f, 1f),
            Math.Clamp(color.G * 0.85f + 0.15f, 0f, 1f),
            Math.Clamp(color.B * 0.85f + 0.15f, 0f, 1f),
            1f);
        slot.Light.OmniRange = range;
        slot.Light.LightEnergy = peakEnergy;
        slot.Light.Visible = true;
    }

    /// <summary>
    /// Supplies the brightest active firework burst flashes to <see cref="ParticlePool"/>
    /// (sole volumetric flash-light writer) so lingering wind-drifting burst smoke clouds
    /// light up in gold, crimson, cyan, and violet whenever new shells detonate nearby.
    /// </summary>
    public int FillVolumetricFlashLights(Span<VolumetricEmitterPool.GpuFlashLight> dst)
    {
        if (!_initialized || dst.Length == 0 || ActiveFlashCount == 0)
        {
            return 0;
        }

        // Pick top-N brightest active burst flashes without allocations
        Span<int> picked = stackalloc int[FlashLightPoolSize];
        int pickedCount = 0;
        int limit = Math.Min(dst.Length, FlashLightPoolSize);

        for (int n = 0; n < limit; n++)
        {
            int bestIdx = -1;
            float bestEnergy = 0.05f;
            for (int i = 0; i < _flashLights.Length; i++)
            {
                if (!_flashLights[i].Active || _flashLights[i].Light.LightEnergy <= bestEnergy)
                {
                    continue;
                }
                bool alreadyPicked = false;
                for (int p = 0; p < pickedCount; p++)
                {
                    if (picked[p] == i)
                    {
                        alreadyPicked = true;
                        break;
                    }
                }
                if (!alreadyPicked)
                {
                    bestEnergy = _flashLights[i].Light.LightEnergy;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0)
            {
                break;
            }
            picked[pickedCount++] = bestIdx;
        }

        for (int i = 0; i < pickedCount; i++)
        {
            ref readonly FlashLightSlot slot = ref _flashLights[picked[i]];
            Color lin = slot.BurstColor.SrgbToLinear();
            // Scale energy cleanly to volumetric_raymarch's 1/(1 + d^2 * 0.16) falloff so lingering wispy
            // smoke clouds glow richly in gold/crimson/cyan/violet without clipping solid white!
            float volEnergy = Math.Clamp(slot.Light.LightEnergy * 11.5f, 0f, 820f);
            dst[i] = new VolumetricEmitterPool.GpuFlashLight
            {
                PosX = slot.BurstOrigin.X,
                PosY = slot.BurstOrigin.Y,
                PosZ = slot.BurstOrigin.Z,
                Range = 460f,
                R = lin.R,
                G = lin.G,
                B = lin.B,
                Energy = volEnergy
            };
        }

        return pickedCount;
    }

    private void SpawnBurstSmokeCloud(Vector3 burstPos, float scale, float preAgeSec)
    {
        if (_volumetrics is null)
        {
            return;
        }

        Vector3 valleyWind = _valleyWindVel;
        float windSpeed = valleyWind.Length();
        Vector3 windDir = windSpeed > 0.1f ? valleyWind / windSpeed : new Vector3(0.92f, 0f, -0.39f);
        Vector3 windPerp = new(-windDir.Z, 0f, windDir.X);

        // Spawn 2 staggered airy wisps per burst so overlapping trails billow organically instead of
        // reading as one uniform oval ellipsoid.
        int wispCount = preAgeSec > 0f ? 2 : (scale >= 1.15f ? 2 : 1);
        for (int w = 0; w < wispCount; w++)
        {
            float totalLife = 24.0f + NextFloat() * 14.0f; // 24-38s lingering alpine smoke veil
            float remainLife = totalLife - preAgeSec;
            if (remainLife <= 1.2f)
            {
                continue;
            }

            float ageFrac = Math.Clamp(preAgeSec / totalLife, 0f, 0.92f);
            float lateralOff = (w == 0 ? -1f : 1f) * (6f + NextFloat() * 12f) * scale;
            float vertOff = NextSigned() * 9f * scale;
            Vector3 offset = windPerp * lateralOff + new Vector3(0f, vertOff, 0f);

            Vector3 velStart = valleyWind * (0.78f + NextFloat() * 0.18f) + new Vector3(0f, 0.25f + NextFloat() * 0.25f, 0f);
            Vector3 velEnd = valleyWind * (1.12f + NextFloat() * 0.24f) + new Vector3(0f, 0.55f + NextFloat() * 0.35f, 0f);

            // Elongated trailing wisp drifting downwind along the Rhone valley
            Vector3 baseCenter = burstPos + offset;
            Vector3 startPos = baseCenter - windDir * (10f * scale) + velStart * preAgeSec;
            Vector3 endPos = baseCenter + windDir * (18f * scale) + new Vector3(0f, 6f * scale, 0f) + velEnd * preAgeSec;

            float rA0 = Mathf.Lerp(10.5f * scale, 32.0f * scale, ageFrac);
            float rA1 = (30.0f + NextFloat() * 14.0f) * scale;
            float rB0 = Mathf.Lerp(9.0f * scale, 26.0f * scale, ageFrac);
            float rB1 = (26.0f + NextFloat() * 12.0f) * scale;

            // Delicate, translucent wispy density so stars & night sky shine cleanly through layered trails
            float d0 = Mathf.Lerp(0.014f, 0.0045f, ageFrac);
            float d1 = 0.0018f;

            // Neutral smoky night-silver albedo so fresh flashes tint each drifting cloud vividly
            Color smokeTint0 = new(0.36f, 0.39f, 0.46f, 1f);
            Color smokeTint1 = new(0.18f, 0.20f, 0.26f, 1f);

            _volumetrics.SpawnEmitter(
                VolumetricEmitterPool.EmitterSmoke,
                startPos: startPos,
                endPos: endPos,
                velStart: velStart,
                velEnd: velEnd,
                radiusA0: rA0,
                radiusA1: rA1,
                radiusB0: rB0,
                radiusB1: rB1,
                density0: d0,
                density1: d1,
                temp0: 0.0f,
                temp1: 0.0f,
                tint0: smokeTint0,
                tint1: smokeTint1,
                lifetime: remainLife,
                flowSpeed: 0.55f + NextFloat() * 0.25f,
                softness: 0.96f,
                drag: 0.0f,        // Zero drag so valley wind carries the smoke trail steadily downwind!
                buoyancy: 0.012f,  // Gentle initial thermal rise settling into horizontal alpine drift
                priority: 2);
        }
    }

    private void UpdateFlashLights(float dt)
    {
        int active = 0;
        for (int i = 0; i < _flashLights.Length; i++)
        {
            ref FlashLightSlot slot = ref _flashLights[i];
            if (!slot.Active)
            {
                continue;
            }

            slot.Age += dt;
            if (slot.Age >= slot.Duration)
            {
                slot.Active = false;
                slot.Light.Visible = false;
                slot.Light.LightEnergy = 0f;
                continue;
            }

            float u = slot.Age / slot.Duration;
            float decay = MathF.Pow(1f - u, 2.2f);
            slot.Light.LightEnergy = slot.PeakEnergy * decay;
            slot.Light.OmniRange = slot.BaseRange * (0.75f + 0.25f * (1f - u));
            active++;
        }
        ActiveFlashCount = active;
    }

    // ─── Low-Level GPU Particle Emission & Helpers ──────────────────────────────

    private void EmitParticle(
        Vector3 pos,
        Vector3 trailDelta,
        Vector3 velocity,
        Color saltColorWithTempAlpha,
        float baseSizeM,
        float lifetimeSec,
        int subtype,
        float drag)
    {
        // Pack trailDelta into Basis.Column1 -> TRANSFORM[1].xyz for seamless (pos - rand * delta) start interpolation
        var xform = new Transform3D(
            new Basis(Vector3.Right, trailDelta, Vector3.Back),
            pos);

        float clampedLife = Math.Clamp(lifetimeSec, 0.04f, MaxParticleLifetimeSec);
        float packedTypeAndDrag = subtype + Math.Clamp(drag, 0f, 9.5f) * 0.1f;

        _particles.EmitParticle(
            xform,
            velocity,
            saltColorWithTempAlpha,
            new Color(MathF.Max(0.05f, baseSizeM), 0f, clampedLife, packedTypeAndDrag),
            EmitFlagsAll);
        TotalEmittedParticles++;
    }

    private static void EnsureMusicBusAndLimiter()
    {
        int busIdx = AudioServer.GetBusIndex("Music");
        if (busIdx < 0)
        {
            busIdx = AudioServer.BusCount;
            AudioServer.AddBus(busIdx);
            AudioServer.SetBusName(busIdx, "Music");
            AudioServer.SetBusSend(busIdx, "Master");
        }

        bool hasLimiter = false;
        int effectCount = AudioServer.GetBusEffectCount(busIdx);
        for (int i = 0; i < effectCount; i++)
        {
            if (AudioServer.GetBusEffect(busIdx, i) is AudioEffectHardLimiter)
            {
                hasLimiter = true;
                break;
            }
        }
        if (!hasLimiter)
        {
            AudioServer.AddBusEffect(busIdx, new AudioEffectHardLimiter
            {
                CeilingDb = -1.0f
            });
        }
    }

    private static int ResolveSafeMixRate()
    {
        float rate = AudioServer.GetMixRate();
        return float.IsFinite(rate) && rate >= 8000f && rate <= 192000f
            ? (int)MathF.Round(rate)
            : 44100;
    }

    private static Vector3 ToGodot(SysVec3 v) => new(v.X, v.Y, v.Z);

    private static Color ToGodotColor(FireworkColorRgb c, float alpha) => new(c.R, c.G, c.B, alpha);

    private static Color LerpColor(Color a, Color b, float t) =>
        new(Mathf.Lerp(a.R, b.R, t), Mathf.Lerp(a.G, b.G, t), Mathf.Lerp(a.B, b.B, t), Mathf.Lerp(a.A, b.A, t));

    private Vector3 FibonacciSphereDirection(int index, int count, float jitter)
    {
        float y = 1f - ((index + 0.5f) / Math.Max(1, count)) * 2f;
        float radius = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
        float theta = index * 2.39996323f; // golden angle
        Vector3 dir = new(MathF.Cos(theta) * radius, y, MathF.Sin(theta) * radius);
        if (jitter > 0f)
        {
            dir += new Vector3(NextSigned(), NextSigned(), NextSigned()) * jitter;
            float l2 = dir.LengthSquared();
            if (l2 > 1e-6f)
            {
                dir /= MathF.Sqrt(l2);
            }
        }
        return dir;
    }

    private Vector3 RandomUnitVector()
    {
        float z = NextSigned();
        float phi = NextFloat() * MathF.Tau;
        float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
        return new Vector3(r * MathF.Cos(phi), z, r * MathF.Sin(phi));
    }

    private static void BuildOrthoBasis(Vector3 axis, out Vector3 u, out Vector3 v)
    {
        Vector3 refVec = MathF.Abs(axis.Y) > 0.92f ? Vector3.Right : Vector3.Up;
        u = refVec.Cross(axis);
        if (u.LengthSquared() < 1e-6f)
        {
            u = Vector3.Forward;
        }
        else
        {
            u = u.Normalized();
        }
        v = axis.Cross(u).Normalized();
    }

    private float NextFloat()
    {
        uint x = _rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rng = x;
        return (x & 0x00FFFFFFu) / 16777216f;
    }

    private float NextSigned() => NextFloat() * 2f - 1f;

    private static uint Fnv1a32(string s)
    {
        uint h = 2166136261u;
        for (int i = 0; i < s.Length; i++)
        {
            h ^= s[i];
            h *= 16777619u;
        }
        return h;
    }
}
