using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// CPU authority for all volumetric smoke, fire, retro-plume, plasma, and thermal-pool emitters
/// (&lt;= 128) plus 3D flow-field impulses (&lt;= 64) consumed by <see cref="VolumetricCompositorEffect"/>.
/// Packs std430-aligned snapshots under a short lock for zero-allocation GPU upload.
/// </summary>
public sealed class VolumetricEmitterPool
{
    public const int MaxEmitters = 128;
    public const int MaxFlowImpulses = 64;
    public const int MaxVortexBrushes = VortexBrushPool.MaxVortexBrushes;
    public const int MaxFlashLights = 4;
    public const int FlashLightStrideBytes = 32;
    public const int EmitterStrideBytes = 64;
    public const int ImpulseStrideBytes = 48;
    public const int VortexStrideBytes = VortexBrushPool.VortexStrideBytes;

    public const uint EmitterSmoke = 0u;
    public const uint EmitterFireball = 1u;
    public const uint EmitterRetroPlume = 2u;
    public const uint EmitterPlasmaBurst = 3u;
    public const uint EmitterThermalPool = 4u;

    public const uint FlowShockShell = 0u;
    public const uint FlowRetroDownwash = 1u;
    public const uint FlowThermalUpdraft = 2u;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct GpuVolumetricEmitter
    {
        public float Ax, Ay, Az, RadiusA;
        public float Bx, By, Bz, Temp;
        public float DensityMult, RadiusB, FlowSpeed, PackedFlags;
        public float R, G, B, Softness;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct GpuFlowImpulse
    {
        public float PosX, PosY, PosZ, Radius;
        public float DirX, DirY, DirZ, Strength;
        public float ShellThickness, ShockPressure, TypeBitsFloat, FalloffExp;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct GpuFlashLight
    {
        public float PosX, PosY, PosZ, Range;
        public float R, G, B, Energy;
    }

    public readonly struct CookOffEvent
    {
        public readonly Vector3 Position;
        public readonly float Scale;
        public readonly Color GroundTint;

        public CookOffEvent(Vector3 position, float scale, Color groundTint)
        {
            Position = position;
            Scale = scale;
            GroundTint = groundTint;
        }
    }

    private struct PendingCookOff
    {
        public bool Active;
        public float TimeRemaining;
        public Vector3 Position;
        public float Scale;
        public Color GroundTint;
    }

    private struct EmitterSlot
    {
        public bool Active;
        public bool IsPinnedHead;
        public uint Generation;
        public uint Type;
        public int Priority;
        public byte Seed;
        public byte RibbonId;
        public Vector3 StartPos;
        public Vector3 EndPos;
        public Vector3 VelStart;
        public Vector3 VelEnd;
        public float Drag;
        public float Buoyancy;
        public float RadiusA0;
        public float RadiusA1;
        public float RadiusB0;
        public float RadiusB1;
        public float Density0;
        public float Density1;
        public float Temp0;
        public float Temp1;
        public float FlowSpeed;
        public float Softness;
        public Color Tint0;
        public Color Tint1;
        public float Age;
        public float AgeA;
        public float AgeB;
        public float Lifetime;
    }

    private struct PinnedRibbonState
    {
        public byte RibbonId;
        public byte Seed;
        public int HeadSlot;
        public uint HeadGen;
        public Vector3 AnchorDir;
        public float LastTouchElapsed;
    }

    private struct ImpulseSlot
    {
        public bool Active;
        public uint Type;
        public int Priority;
        public Vector3 Pos;
        public Vector3 Dir;
        public float Radius0;
        public float Radius1;
        public float Strength0;
        public float Strength1;
        public float ShellThickness;
        public float ShockPressure0;
        public float ShockPressure1;
        public float FalloffExp;
        public float Age;
        public float Lifetime;
    }

    private readonly EmitterSlot[] _emitters = new EmitterSlot[MaxEmitters];
    private readonly ImpulseSlot[] _impulses = new ImpulseSlot[MaxFlowImpulses];
    private readonly PendingCookOff[] _pendingCookOffs = new PendingCookOff[8];
    private readonly List<CookOffEvent> _triggeredCookOffs = new(4);
    private readonly VortexBrushPool _vortices = new();
    private readonly Dictionary<ulong, PinnedRibbonState> _ribbons = new(32);
    private readonly List<ulong> _staleRibbonKeys = new(16);

    private readonly object _sync = new();
    private readonly byte[] _emitterBytes = new byte[MaxEmitters * EmitterStrideBytes];
    private readonly byte[] _impulseBytes = new byte[MaxFlowImpulses * ImpulseStrideBytes];
    private readonly byte[] _flashLightBytes = new byte[MaxFlashLights * FlashLightStrideBytes];
    private int _packedEmitterCount;
    private int _packedImpulseCount;
    private int _packedFlashLightCount;
    private float _elapsedTime;
    private float _lastStepDt = 1f / 60f;
    private bool _simulationPaused;
    private uint _rng = 0x51F29D4Bu;
    private byte _seedSeq;
    private byte _ribbonIdSeq;
    private uint _slotGenSeq = 1u;

    public int ActiveEmitterCount { get; private set; }
    public int ActiveImpulseCount { get; private set; }
    public int ActiveVortexCount => _vortices.ActiveCount;
    public VortexBrushPool Vortices => _vortices;

    public void ClearAll()
    {
        Array.Clear(_emitters, 0, _emitters.Length);
        Array.Clear(_impulses, 0, _impulses.Length);
        Array.Clear(_pendingCookOffs, 0, _pendingCookOffs.Length);
        _triggeredCookOffs.Clear();
        _vortices.ClearAll();
        _ribbons.Clear();
        _staleRibbonKeys.Clear();
        _slotGenSeq++;
        ActiveEmitterCount = 0;
        ActiveImpulseCount = 0;
        lock (_sync)
        {
            _packedEmitterCount = 0;
            _packedImpulseCount = 0;
            _packedFlashLightCount = 0;
            Array.Clear(_emitterBytes, 0, _emitterBytes.Length);
            Array.Clear(_impulseBytes, 0, _impulseBytes.Length);
            Array.Clear(_flashLightBytes, 0, _flashLightBytes.Length);
        }
    }

    public void SetFlashLights(ReadOnlySpan<GpuFlashLight> lights)
    {
        int count = Math.Min(lights.Length, MaxFlashLights);
        lock (_sync)
        {
            Array.Clear(_flashLightBytes, 0, _flashLightBytes.Length);
            _packedFlashLightCount = count;
            if (count > 0)
            {
                MemoryMarshal.AsBytes(lights.Slice(0, count)).CopyTo(_flashLightBytes);
            }
        }
    }

    public void CopyFlashLights(byte[] dstFlashLights, out int flashLightCount)
    {
        lock (_sync)
        {
            flashLightCount = _packedFlashLightCount;
            Buffer.BlockCopy(_flashLightBytes, 0, dstFlashLights, 0, MaxFlashLights * FlashLightStrideBytes);
        }
    }

    public int DrainTriggeredCookOffs(List<CookOffEvent> dest)
    {
        int count = _triggeredCookOffs.Count;
        if (count == 0)
        {
            return 0;
        }
        dest.AddRange(_triggeredCookOffs);
        _triggeredCookOffs.Clear();
        return count;
    }

    public void Step(float dt)
    {
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        _elapsedTime += stepDt;

        // Process delayed secondary ammo cook-off pops from mech destructions.
        if (stepDt > 0f)
        {
            for (int c = 0; c < _pendingCookOffs.Length; c++)
            {
                ref PendingCookOff co = ref _pendingCookOffs[c];
                if (!co.Active)
                {
                    continue;
                }
                co.TimeRemaining -= stepDt;
                if (co.TimeRemaining <= 0f)
                {
                    Vector3 coPos = co.Position;
                    float coScale = co.Scale;
                    Color coTint = co.GroundTint;
                    co.Active = false;
                    EmitSecondaryCookOff(coPos, coScale, coTint);
                    _triggeredCookOffs.Add(new CookOffEvent(coPos, coScale, coTint));
                }
            }
        }

        // Auto-retire any pinned ribbon head whose source stopped touching it (despawned/detonated without explicit retire)
        if (_ribbons.Count > 0 && stepDt > 0f)
        {
            _staleRibbonKeys.Clear();
            float staleCutoff = MathF.Max(0.12f, stepDt * 3.5f);
            foreach (var kvp in _ribbons)
            {
                if ((_elapsedTime - kvp.Value.LastTouchElapsed) > staleCutoff)
                {
                    _staleRibbonKeys.Add(kvp.Key);
                }
            }
            for (int i = 0; i < _staleRibbonKeys.Count; i++)
            {
                RetireRibbonByKey(_staleRibbonKeys[i]);
            }
        }

        Span<int> order = stackalloc int[MaxEmitters];
        int emCount = 0;
        for (int i = 0; i < MaxEmitters; i++)
        {
            ref EmitterSlot s = ref _emitters[i];
            if (!s.Active)
            {
                continue;
            }
            if (stepDt > 0f)
            {
                s.AgeB += stepDt;
                if (!s.IsPinnedHead)
                {
                    s.AgeA += stepDt;
                }
                s.Age = s.AgeA;
                if (s.AgeA >= s.Lifetime)
                {
                    s.Active = false;
                    s.IsPinnedHead = false;
                    s.Generation = ++_slotGenSeq;
                    continue;
                }
                if (s.Drag > 0f)
                {
                    float damp = MathF.Exp(-s.Drag * stepDt);
                    s.VelStart *= damp;
                    s.VelEnd *= damp;
                }
                s.VelStart.Y += s.Buoyancy * stepDt;
                s.VelEnd.Y += s.Buoyancy * stepDt;
                if (!s.IsPinnedHead)
                {
                    s.StartPos += s.VelStart * stepDt;
                }
                s.EndPos += s.VelEnd * stepDt;
            }

            float life = MathF.Max(0.01f, s.Lifetime);
            float tA = Math.Clamp(s.AgeA / life, 0f, 1f);
            float tB = Math.Clamp(s.AgeB / life, 0f, 1f);
            float densA = EvalSegmentDensity(in s, tA);
            float densB = s.RibbonId != 0 ? EvalSegmentDensity(in s, tB) : densA;
            if (MathF.Max(densA, densB) <= 0.002f)
            {
                continue;
            }

            int ins = emCount;
            while (ins > 0)
            {
                int prevIdx = order[ins - 1];
                ref readonly EmitterSlot prev = ref _emitters[prevIdx];
                bool precedes = s.Priority > prev.Priority
                    || (s.Priority == prev.Priority && (s.Age < prev.Age || (s.Age == prev.Age && i < prevIdx)));
                if (!precedes)
                {
                    break;
                }
                order[ins] = prevIdx;
                ins--;
            }
            order[ins] = i;
            emCount++;
        }

        Span<GpuVolumetricEmitter> gpuEmitters = stackalloc GpuVolumetricEmitter[MaxEmitters];
        for (int k = 0; k < emCount; k++)
        {
            ref readonly EmitterSlot s = ref _emitters[order[k]];

            float life = MathF.Max(0.01f, s.Lifetime);
            float tA = Math.Clamp(s.AgeA / life, 0f, 1f);
            float tB = Math.Clamp(s.AgeB / life, 0f, 1f);
            float densA = EvalSegmentDensity(in s, tA);
            float densB = s.RibbonId != 0 ? EvalSegmentDensity(in s, tB) : densA;

            float rA = MathF.Max(0.25f, Mathf.Lerp(s.RadiusA0, s.RadiusA1, tA));
            float rB = MathF.Max(0.25f, Mathf.Lerp(s.RadiusB0, s.RadiusB1, tB));
            // Convex cooling for discrete fireballs/explosions so they flash hot briefly then crack into orange/cherry soot
            // instead of staying blinding white-peach for >1s. Long chassis explosions cool slightly slower (2.2) so molten
            // fissures stay visible through the dark soot mantle; short impacts cool rapidly (3.4).
            float coolPow = (s.RibbonId != 0 || s.Type == EmitterRetroPlume || s.Type == EmitterThermalPool)
                ? 1.0f
                : (s.Lifetime >= 2.0f ? 2.15f : 3.2f);
            float tempA = MathF.Max(0f, s.Temp1 + (s.Temp0 - s.Temp1) * MathF.Pow(1f - tA, coolPow));
            float tempB = s.RibbonId != 0 ? MathF.Max(0f, s.Temp1 + (s.Temp0 - s.Temp1) * MathF.Pow(1f - tB, coolPow)) : tempA;
            Color tint = s.Tint0.Lerp(s.Tint1, 0.5f * (tA + tB));

            uint ageByte = (uint)Math.Clamp((int)(tA * 255f), 0, 255);
            uint packedFlags = (s.Type & 0xFu)
                             | (ageByte << 4)
                             | ((uint)s.Seed << 12)
                             | (((uint)s.RibbonId & 0x3Fu) << 20);

            float flowOrEndDt = s.RibbonId != 0
                ? BitConverter.UInt32BitsToSingle(
                    (uint)BitConverter.HalfToUInt16Bits((Half)Math.Clamp(densB, 0f, 16f)) |
                    ((uint)BitConverter.HalfToUInt16Bits((Half)Math.Clamp(tempB, 0f, 16f)) << 16))
                : s.FlowSpeed;

            gpuEmitters[k] = new GpuVolumetricEmitter
            {
                Ax = s.StartPos.X,
                Ay = s.StartPos.Y,
                Az = s.StartPos.Z,
                RadiusA = rA,
                Bx = s.EndPos.X,
                By = s.EndPos.Y,
                Bz = s.EndPos.Z,
                Temp = tempA,
                DensityMult = densA,
                RadiusB = rB,
                FlowSpeed = flowOrEndDt,
                PackedFlags = BitConverter.UInt32BitsToSingle(packedFlags),
                R = MathF.Max(0f, tint.R),
                G = MathF.Max(0f, tint.G),
                B = MathF.Max(0f, tint.B),
                Softness = s.Softness
            };
        }

        Span<GpuFlowImpulse> gpuImpulses = stackalloc GpuFlowImpulse[MaxFlowImpulses];
        int impCount = 0;
        for (int i = 0; i < MaxFlowImpulses; i++)
        {
            ref ImpulseSlot s = ref _impulses[i];
            if (!s.Active)
            {
                continue;
            }
            if (stepDt > 0f)
            {
                s.Age += stepDt;
                if (s.Age >= s.Lifetime)
                {
                    s.Active = false;
                    continue;
                }
            }

            float t = Math.Clamp(s.Age / MathF.Max(0.01f, s.Lifetime), 0f, 1f);
            float radius = MathF.Max(0.5f, Mathf.Lerp(s.Radius0, s.Radius1, t));
            float strength = Mathf.Lerp(s.Strength0, s.Strength1, t);
            float pressure = MathF.Max(0f, Mathf.Lerp(s.ShockPressure0, s.ShockPressure1, t));

            gpuImpulses[impCount++] = new GpuFlowImpulse
            {
                PosX = s.Pos.X,
                PosY = s.Pos.Y,
                PosZ = s.Pos.Z,
                Radius = radius,
                DirX = s.Dir.X,
                DirY = s.Dir.Y,
                DirZ = s.Dir.Z,
                Strength = strength,
                ShellThickness = s.ShellThickness,
                ShockPressure = pressure,
                TypeBitsFloat = BitConverter.UInt32BitsToSingle(s.Type),
                FalloffExp = s.FalloffExp
            };
        }

        ActiveEmitterCount = emCount;
        ActiveImpulseCount = impCount;
        _vortices.Step(stepDt);

        lock (_sync)
        {
            _packedEmitterCount = emCount;
            _packedImpulseCount = impCount;
            if (stepDt > 0f)
            {
                _lastStepDt = stepDt;
            }
            if (emCount > 0)
            {
                MemoryMarshal.AsBytes(gpuEmitters.Slice(0, emCount)).CopyTo(_emitterBytes);
            }
            if (impCount > 0)
            {
                MemoryMarshal.AsBytes(gpuImpulses.Slice(0, impCount)).CopyTo(_impulseBytes);
            }
        }
    }

    public void SetSimulationPaused(bool paused)
    {
        lock (_sync)
        {
            _simulationPaused = paused;
            if (paused)
            {
                _lastStepDt = 0f;
            }
        }
    }

    public void CopyRenderSnapshot(
        byte[] dstEmitters,
        byte[] dstImpulses,
        byte[] dstVortices,
        out int emitterCount,
        out int impulseCount,
        out int vortexCount,
        out float elapsedTime,
        out float dt)
    {
        lock (_sync)
        {
            emitterCount = _packedEmitterCount;
            impulseCount = _packedImpulseCount;
            elapsedTime = _elapsedTime;
            dt = _simulationPaused ? 0f : _lastStepDt;
            if (emitterCount > 0)
            {
                Buffer.BlockCopy(_emitterBytes, 0, dstEmitters, 0, emitterCount * EmitterStrideBytes);
            }
            if (impulseCount > 0)
            {
                Buffer.BlockCopy(_impulseBytes, 0, dstImpulses, 0, impulseCount * ImpulseStrideBytes);
            }
        }
        vortexCount = _vortices.CopySnapshot(dstVortices);
    }

    public bool SpawnVortexRing(
        Vector3 center0,
        Vector3 axis,
        float majorRadius0,
        float radialVel,
        float driftVel,
        float gamma,
        float coreEpsilon,
        float decayRate,
        float lifetime,
        float boundRadius = 0f,
        float weight = 1f,
        int priority = 5) =>
        _vortices.SpawnRing(
            new System.Numerics.Vector3(center0.X, center0.Y, center0.Z),
            new System.Numerics.Vector3(axis.X, axis.Y, axis.Z),
            majorRadius0,
            radialVel,
            driftVel,
            gamma,
            coreEpsilon,
            decayRate,
            lifetime,
            boundRadius,
            weight,
            priority);

    public bool SpawnVortexTube(
        Vector3 posA,
        Vector3 posB,
        float gamma,
        float coreEpsilon,
        float axialVel,
        float decayRate,
        float lifetime,
        float boundRadius = 0f,
        float weight = 1f,
        int priority = 4) =>
        _vortices.SpawnTube(
            new System.Numerics.Vector3(posA.X, posA.Y, posA.Z),
            new System.Numerics.Vector3(posB.X, posB.Y, posB.Z),
            gamma,
            coreEpsilon,
            axialVel,
            decayRate,
            lifetime,
            boundRadius,
            weight,
            priority);

    public void SpawnEmitter(
        uint type,
        Vector3 startPos,
        Vector3 endPos,
        Vector3 velStart,
        Vector3 velEnd,
        float radiusA0,
        float radiusA1,
        float radiusB0,
        float radiusB1,
        float density0,
        float density1,
        float temp0,
        float temp1,
        Color tint0,
        Color tint1,
        float lifetime,
        float flowSpeed = 0.55f,
        float softness = 0.36f,
        float drag = 1.2f,
        float buoyancy = 0.45f,
        int priority = 5)
    {
        int slot = FindOrEvictEmitterSlot(priority);
        if (slot < 0)
        {
            return;
        }
        _emitters[slot] = new EmitterSlot
        {
            Active = true,
            IsPinnedHead = false,
            Generation = ++_slotGenSeq,
            Type = type,
            Priority = priority,
            Seed = _seedSeq++,
            RibbonId = 0,
            StartPos = startPos,
            EndPos = endPos,
            VelStart = velStart,
            VelEnd = velEnd,
            Drag = drag,
            Buoyancy = buoyancy,
            RadiusA0 = radiusA0,
            RadiusA1 = radiusA1,
            RadiusB0 = radiusB0,
            RadiusB1 = radiusB1,
            Density0 = density0,
            Density1 = density1,
            Temp0 = temp0,
            Temp1 = temp1,
            FlowSpeed = flowSpeed,
            Softness = softness,
            Tint0 = tint0,
            Tint1 = tint1,
            Age = 0f,
            AgeA = 0f,
            AgeB = 0f,
            Lifetime = MathF.Max(0.05f, lifetime)
        };
        ActiveEmitterCount = CountActiveEmitters();
    }

    private static float EvalSegmentDensity(in EmitterSlot s, float t)
    {
        float density = Mathf.Lerp(s.Density0, s.Density1, t);
        if (t > 0.75f)
        {
            density *= 1f - (t - 0.75f) / 0.25f;
        }
        return density;
    }

    private void AdvancePinnedRibbon(
        ulong ribbonKey,
        uint type,
        Vector3 liveHeadPos,
        Vector3 travelVel,
        Vector3 driftVel,
        float radius0,
        float radius1,
        float density0,
        float density1,
        float temp0,
        float temp1,
        Color tint0,
        Color tint1,
        float lifetime,
        float softness,
        float drag,
        float buoyancy,
        float splitLen,
        float maxHeadAge,
        float maxCosTurn,
        int headPriority,
        int tailPriority)
    {
        float spdSq = travelVel.LengthSquared();
        Vector3 fwdDir = spdSq > 1e-4f ? travelVel / MathF.Sqrt(spdSq) : Vector3.Down;
        float safeLife = MathF.Max(0.05f, lifetime);

        if (_ribbons.TryGetValue(ribbonKey, out PinnedRibbonState state))
        {
            int idx = state.HeadSlot;
            if (idx >= 0 && idx < MaxEmitters &&
                _emitters[idx].Active &&
                _emitters[idx].Generation == state.HeadGen &&
                _emitters[idx].RibbonId == state.RibbonId)
            {
                ref EmitterSlot head = ref _emitters[idx];
                // Pin leading endpoint directly to the live entity every frame
                head.StartPos = liveHeadPos;
                head.AgeA = 0f;
                head.Age = 0f;
                head.VelStart = driftVel;
                head.Priority = headPriority;
                head.Temp0 = temp0;
                head.Temp1 = temp1;
                head.Density0 = density0;
                head.Density1 = density1;
                head.Tint0 = tint0;
                head.Tint1 = tint1;

                Vector3 span = liveHeadPos - head.EndPos;
                float spanLen = span.Length();
                bool hitLen = spanLen >= splitLen;
                bool hitAge = head.AgeB >= maxHeadAge;
                bool hitTurn = spanLen > 2.2f && (span / spanLen).Dot(state.AnchorDir) < maxCosTurn;

                if (hitLen || hitAge || hitTurn)
                {
                    // Freeze previous head as tail segment (StartPos == liveHeadPos, AgeA == 0, VelStart == driftVel)
                    head.IsPinnedHead = false;
                    head.Priority = tailPriority;

                    int newSlot = FindOrEvictEmitterSlot(headPriority);
                    if (newSlot >= 0)
                    {
                        uint newGen = ++_slotGenSeq;
                        _emitters[newSlot] = new EmitterSlot
                        {
                            Active = true,
                            IsPinnedHead = true,
                            Generation = newGen,
                            Type = type,
                            Priority = headPriority,
                            Seed = state.Seed,
                            RibbonId = state.RibbonId,
                            StartPos = liveHeadPos,
                            EndPos = liveHeadPos,
                            VelStart = driftVel,
                            VelEnd = driftVel,
                            Drag = drag,
                            Buoyancy = buoyancy,
                            RadiusA0 = radius0,
                            RadiusA1 = radius1,
                            RadiusB0 = radius0,
                            RadiusB1 = radius1,
                            Density0 = density0,
                            Density1 = density1,
                            Temp0 = temp0,
                            Temp1 = temp1,
                            FlowSpeed = 0f,
                            Softness = softness,
                            Tint0 = tint0,
                            Tint1 = tint1,
                            Age = 0f,
                            AgeA = 0f,
                            AgeB = 0f,
                            Lifetime = safeLife
                        };
                        state.HeadSlot = newSlot;
                        state.HeadGen = newGen;
                        state.AnchorDir = fwdDir;
                    }
                }
                state.LastTouchElapsed = _elapsedTime;
                _ribbons[ribbonKey] = state;
                ActiveEmitterCount = CountActiveEmitters();
                return;
            }
        }

        // First-frame or post-eviction initialization: open active pinned head segment
        int slot = FindOrEvictEmitterSlot(headPriority);
        if (slot < 0)
        {
            return;
        }
        byte ribbonId = (byte)((_ribbonIdSeq % 63) + 1);
        _ribbonIdSeq = ribbonId;
        byte seed = _seedSeq++;
        uint gen = ++_slotGenSeq;
        Vector3 initTail = liveHeadPos - fwdDir * 0.40f;

        _emitters[slot] = new EmitterSlot
        {
            Active = true,
            IsPinnedHead = true,
            Generation = gen,
            Type = type,
            Priority = headPriority,
            Seed = seed,
            RibbonId = ribbonId,
            StartPos = liveHeadPos,
            EndPos = initTail,
            VelStart = driftVel,
            VelEnd = driftVel,
            Drag = drag,
            Buoyancy = buoyancy,
            RadiusA0 = radius0,
            RadiusA1 = radius1,
            RadiusB0 = radius0,
            RadiusB1 = radius1,
            Density0 = density0,
            Density1 = density1,
            Temp0 = temp0,
            Temp1 = temp1,
            FlowSpeed = 0f,
            Softness = softness,
            Tint0 = tint0,
            Tint1 = tint1,
            Age = 0f,
            AgeA = 0f,
            AgeB = 0f,
            Lifetime = safeLife
        };
        _ribbons[ribbonKey] = new PinnedRibbonState
        {
            RibbonId = ribbonId,
            Seed = seed,
            HeadSlot = slot,
            HeadGen = gen,
            AnchorDir = fwdDir,
            LastTouchElapsed = _elapsedTime
        };
        ActiveEmitterCount = CountActiveEmitters();
    }

    private void RetireRibbonByKey(ulong ribbonKey)
    {
        if (!_ribbons.TryGetValue(ribbonKey, out PinnedRibbonState state))
        {
            return;
        }
        int idx = state.HeadSlot;
        if (idx >= 0 && idx < MaxEmitters &&
            _emitters[idx].Active &&
            _emitters[idx].Generation == state.HeadGen)
        {
            _emitters[idx].IsPinnedHead = false;
        }
        _ribbons.Remove(ribbonKey);
    }

    public void SpawnFlowImpulse(
        uint type,
        Vector3 pos,
        Vector3 dir,
        float radius0,
        float radius1,
        float strength0,
        float strength1,
        float shellThickness,
        float shockPressure0,
        float shockPressure1,
        float lifetime,
        float falloffExp = 1.6f,
        int priority = 5)
    {
        int slot = FindOrEvictImpulseSlot(priority);
        if (slot < 0)
        {
            return;
        }
        _impulses[slot] = new ImpulseSlot
        {
            Active = true,
            Type = type,
            Priority = priority,
            Pos = pos,
            Dir = dir.LengthSquared() > 1e-5f ? dir.Normalized() : Vector3.Up,
            Radius0 = radius0,
            Radius1 = radius1,
            Strength0 = strength0,
            Strength1 = strength1,
            ShellThickness = shellThickness,
            ShockPressure0 = shockPressure0,
            ShockPressure1 = shockPressure1,
            FalloffExp = falloffExp,
            Age = 0f,
            Lifetime = MathF.Max(0.04f, lifetime)
        };
        ActiveImpulseCount = CountActiveImpulses();
    }

    public void EmitChassisExplosion(Vector3 pos, float massKg, Color groundTint)
    {
        Color gLin = groundTint.SrgbToLinear();
        float scale = Math.Clamp(massKg / 2800f, 0.85f, 1.55f);

        // Stage 1 (0-35 ms peak, fades by 90 ms): compact low-profile white-hot reactor flash dome.
        SpawnEmitter(
            EmitterFireball,
            startPos: pos + new Vector3(0f, 0.35f * scale, 0f),
            endPos: pos + new Vector3(NextSigned() * 0.18f, 0.62f * scale, NextSigned() * 0.18f),
            velStart: new Vector3(0f, 0.8f, 0f),
            velEnd: new Vector3(0f, 1.3f, 0f),
            radiusA0: 1.35f * scale,
            radiusA1: 2.95f * scale,
            radiusB0: 1.45f * scale,
            radiusB1: 3.15f * scale,
            density0: 1.85f,
            density1: 0.12f,
            temp0: 2.25f,
            temp1: 0.0f,
            tint0: new Color(0.14f, 0.09f, 0.06f),
            tint1: new Color(0.06f, 0.05f, 0.045f),
            lifetime: 0.10f,
            flowSpeed: 1.15f,
            softness: 0.44f,
            drag: 2.4f,
            buoyancy: 0.55f,
            priority: 10);

        // Stage 2-3: 5 staggered asymmetric billowing fireball lobes expanding radially (NO single tall cylinder, NO symmetric ears!).
        ReadOnlySpan<(float ox, float oy, float oz, float r0, float r1, float temp0, float life, float radVel, float upVel)> lobes =
        [
            ( 0.08f,  0.35f,  0.25f, 1.55f, 3.85f, 2.25f, 2.55f, 1.1f, 1.55f),
            ( 1.35f,  0.95f,  0.45f, 1.18f, 3.30f, 1.92f, 2.85f, 2.7f, 2.05f),
            (-1.05f,  0.18f, -0.58f, 1.12f, 3.15f, 1.78f, 2.65f, 2.9f, 1.35f),
            (-0.42f,  1.58f,  0.68f, 1.05f, 3.05f, 1.65f, 3.10f, 1.8f, 2.65f),
            ( 0.72f, -0.05f, -1.12f, 1.08f, 3.20f, 1.82f, 2.75f, 2.6f, 1.75f)
        ];
        for (int i = 0; i < lobes.Length; i++)
        {
            var l = lobes[i];
            float jx = NextSigned() * 0.28f * scale;
            float jz = NextSigned() * 0.28f * scale;
            Vector3 offset = new(l.ox * scale + jx, l.oy * scale, l.oz * scale + jz);
            Vector3 horiz = new(offset.X, 0f, offset.Z);
            Vector3 outDir = horiz.LengthSquared() > 1e-4f ? horiz.Normalized() : new Vector3(NextSigned(), 0f, NextSigned()).Normalized();
            Vector3 capSpan = new(outDir.X * 0.35f * scale, 0.28f * scale, outDir.Z * 0.35f * scale);
            Vector3 vBase = outDir * (l.radVel * scale) + Vector3.Up * (l.upVel * scale);

            SpawnEmitter(
                EmitterFireball,
                startPos: pos + offset - capSpan * 0.45f,
                endPos: pos + offset + capSpan * 0.55f,
                velStart: vBase,
                velEnd: vBase * 0.72f + Vector3.Up * (1.1f * scale),
                radiusA0: l.r0 * scale,
                radiusA1: l.r1 * scale,
                radiusB0: l.r0 * 1.08f * scale,
                radiusB1: l.r1 * 1.10f * scale,
                density0: 2.15f,
                density1: 0.48f,
                temp0: l.temp0,
                temp1: 0.04f,
                tint0: new Color(0.065f, 0.050f, 0.045f),
                tint1: new Color(0.040f, 0.038f, 0.038f),
                lifetime: l.life,
                flowSpeed: 0.85f,
                softness: 0.42f,
                drag: 1.15f,
                buoyancy: 0.75f,
                priority: i == 0 ? 10 : 9);
        }

        // Stage 4: 3 asymmetric dark charcoal outer soot mantle lobes (varied heights/angles so no symmetric silhouette).
        ReadOnlySpan<(float ang, float dist, float y, float r0, float r1, float upVel)> sootDefs =
        [
            (0.45f, 1.35f, 1.55f, 1.15f, 3.85f, 2.45f),
            (2.85f, 1.10f, 0.72f, 1.32f, 4.25f, 1.95f),
            (4.65f, 1.48f, 1.18f, 1.22f, 3.95f, 2.15f)
        ];
        for (int s = 0; s < sootDefs.Length; s++)
        {
            var sd = sootDefs[s];
            float ang = sd.ang + NextSigned() * 0.32f;
            Vector3 outDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
            Vector3 sPos = pos + outDir * (sd.dist * scale) + Vector3.Up * (sd.y * scale);
            SpawnEmitter(
                EmitterSmoke,
                startPos: sPos - outDir * (0.25f * scale),
                endPos: sPos + outDir * (0.45f * scale) + Vector3.Up * (0.40f * scale),
                velStart: outDir * (2.8f * scale) + Vector3.Up * (sd.upVel * scale),
                velEnd: outDir * (1.7f * scale) + Vector3.Up * ((sd.upVel + 1.0f) * scale),
                radiusA0: sd.r0 * scale,
                radiusA1: sd.r1 * scale,
                radiusB0: (sd.r0 + 0.15f) * scale,
                radiusB1: (sd.r1 + 0.35f) * scale,
                density0: 1.45f,
                density1: 0.26f,
                temp0: s == 0 ? 0.58f : 0.35f,
                temp1: 0.0f,
                tint0: new Color(0.055f, 0.050f, 0.048f),
                tint1: new Color(0.038f, 0.038f, 0.040f),
                lifetime: 3.4f,
                flowSpeed: 0.75f,
                softness: 0.46f,
                drag: 1.1f,
                buoyancy: 0.85f,
                priority: 9);
        }

        // Stage 5: 3 asymmetric ground-hugging dust skirt lobes kept LOW so they don't occlude the chest fireball core.
        for (int d = 0; d < 3; d++)
        {
            float ang = d * (MathF.Tau / 3f) + 0.55f + NextFloat() * 0.5f;
            Vector3 outDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
            Vector3 dPos = pos + outDir * (1.75f * scale) + new Vector3(0f, -1.05f * scale, 0f);
            SpawnEmitter(
                EmitterSmoke,
                startPos: dPos - outDir * (0.45f * scale),
                endPos: dPos + outDir * (0.85f * scale) + new Vector3(0f, 0.12f, 0f),
                velStart: outDir * (4.2f * scale) + Vector3.Up * 0.35f,
                velEnd: outDir * (2.4f * scale) + Vector3.Up * 0.75f,
                radiusA0: 1.15f * scale,
                radiusA1: 4.10f * scale,
                radiusB0: 1.30f * scale,
                radiusB1: 4.55f * scale,
                density0: 0.68f,
                density1: 0.08f,
                temp0: 0.12f,
                temp1: 0f,
                tint0: gLin * 0.68f,
                tint1: gLin * 0.40f,
                lifetime: 2.3f,
                flowSpeed: 0.65f,
                softness: 0.50f,
                drag: 1.55f,
                buoyancy: 0.20f,
                priority: 8);
        }

        // Stage 6: Expanding radial ShockShell + moderate ThermalUpdraft + softer VortexRing (prevents chef's hat pinch!).
        SpawnFlowImpulse(
            FlowShockShell,
            pos,
            Vector3.Up,
            radius0: 1.8f * scale,
            radius1: 24.0f * scale,
            strength0: 72f,
            strength1: 12f,
            shellThickness: 3.6f,
            shockPressure0: 0.72f,
            shockPressure1: 0.0f,
            lifetime: 0.38f,
            priority: 10);

        SpawnFlowImpulse(
            FlowThermalUpdraft,
            pos,
            Vector3.Up,
            radius0: 5.5f * scale,
            radius1: 9.0f * scale,
            strength0: 8.5f,
            strength1: 2.8f,
            shellThickness: 0f,
            shockPressure0: 0f,
            shockPressure1: 0f,
            lifetime: 3.2f,
            priority: 9);

        SpawnVortexRing(
            center0: pos + new Vector3(0f, 0.9f, 0f),
            axis: Vector3.Up,
            majorRadius0: 2.4f * scale,
            radialVel: 4.6f,
            driftVel: 1.9f,
            gamma: 19f * scale,
            coreEpsilon: 2.1f * scale,
            decayRate: 0.60f,
            lifetime: 3.4f,
            priority: 10);

        // Queue 2 staggered secondary ammo cook-off blasts.
        QueueCookOff(pos + new Vector3(NextSigned() * 1.1f * scale, 0.4f, NextSigned() * 1.1f * scale), 0.72f * scale, groundTint, delaySec: 0.34f);
        QueueCookOff(pos + new Vector3(NextSigned() * 1.4f * scale, 0.7f, NextSigned() * 1.4f * scale), 0.58f * scale, groundTint, delaySec: 0.78f);
    }

    private void QueueCookOff(Vector3 pos, float scale, Color groundTint, float delaySec)
    {
        for (int i = 0; i < _pendingCookOffs.Length; i++)
        {
            if (!_pendingCookOffs[i].Active)
            {
                _pendingCookOffs[i] = new PendingCookOff
                {
                    Active = true,
                    TimeRemaining = delaySec,
                    Position = pos,
                    Scale = scale,
                    GroundTint = groundTint
                };
                return;
            }
        }
    }

    private void EmitSecondaryCookOff(Vector3 pos, float scale, Color groundTint)
    {
        Color gLin = groundTint.SrgbToLinear();
        Vector3 jitterDir = new Vector3(NextSigned(), 0.45f, NextSigned()).Normalized();
        SpawnEmitter(
            EmitterFireball,
            startPos: pos,
            endPos: pos + jitterDir * (0.45f * scale),
            velStart: jitterDir * 2.8f + Vector3.Up * 1.2f,
            velEnd: jitterDir * 1.4f + Vector3.Up * 2.6f,
            radiusA0: 0.85f * scale,
            radiusA1: 2.55f * scale,
            radiusB0: 0.95f * scale,
            radiusB1: 2.85f * scale,
            density0: 1.95f,
            density1: 0.32f,
            temp0: 1.85f,
            temp1: 0.0f,
            tint0: new Color(0.07f, 0.055f, 0.05f),
            tint1: gLin * 0.14f + new Color(0.045f, 0.042f, 0.040f),
            lifetime: 1.35f,
            flowSpeed: 0.95f,
            softness: 0.44f,
            drag: 1.3f,
            buoyancy: 0.75f,
            priority: 9);

        SpawnEmitter(
            EmitterSmoke,
            startPos: pos + jitterDir * (0.5f * scale),
            endPos: pos + jitterDir * (1.1f * scale) + Vector3.Up * 0.35f,
            velStart: jitterDir * 3.4f + Vector3.Up * 1.4f,
            velEnd: jitterDir * 1.8f + Vector3.Up * 2.2f,
            radiusA0: 0.95f * scale,
            radiusA1: 3.15f * scale,
            radiusB0: 1.05f * scale,
            radiusB1: 3.40f * scale,
            density0: 1.40f,
            density1: 0.18f,
            temp0: 0.28f,
            temp1: 0f,
            tint0: new Color(0.06f, 0.055f, 0.052f),
            tint1: new Color(0.04f, 0.04f, 0.04f),
            lifetime: 2.0f,
            flowSpeed: 0.7f,
            softness: 0.48f,
            drag: 1.2f,
            buoyancy: 0.85f,
            priority: 8);
    }

    public void EmitExplosiveHit(Vector3 pos, Vector3 normal, Color groundTint, WeaponVisualClass wClass, bool isRecoilless, bool isAirburst)
    {
        bool isPlasma = wClass == WeaponVisualClass.PlasmaPpc;
        bool isSwarm = wClass == WeaponVisualClass.SwarmSmart;
        bool isThermal = wClass == WeaponVisualClass.ThermalBeam;
        float scale = isRecoilless || wClass == WeaponVisualClass.RocketSalvo
            ? 1.28f
            : (isAirburst ? 1.05f : (isThermal ? 0.58f : 0.90f));

        Vector3 n = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        Vector3 upRef = MathF.Abs(n.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 tangentA = upRef.Cross(n).Normalized();
        Vector3 tangentB = n.Cross(tangentA).Normalized();
        Color gLin = groundTint.SrgbToLinear();

        if (isAirburst)
        {
            // Proximity-fuse flak starburst: brief crisp spark core + 3 asymmetric dark cordite charcoal puffs (NO white marshmallow egg!).
            SpawnEmitter(
                EmitterFireball,
                startPos: pos,
                endPos: pos + n * 0.18f,
                velStart: Vector3.Zero,
                velEnd: Vector3.Up * 0.4f,
                radiusA0: 0.55f * scale,
                radiusA1: 1.25f * scale,
                radiusB0: 0.55f * scale,
                radiusB1: 1.25f * scale,
                density0: 1.55f,
                density1: 0.08f,
                temp0: 1.85f,
                temp1: 0.0f,
                tint0: new Color(0.10f, 0.08f, 0.06f),
                tint1: new Color(0.05f, 0.05f, 0.05f),
                lifetime: 0.095f,
                flowSpeed: 1.2f,
                softness: 0.42f,
                drag: 2.6f,
                buoyancy: 0.35f,
                priority: 8);

            for (int f = 0; f < 3; f++)
            {
                float ang = f * (MathF.Tau / 3f) + NextFloat() * 0.8f;
                Vector3 radDir = (tangentA * MathF.Cos(ang) + tangentB * MathF.Sin(ang) + n * NextSigned() * 0.45f).Normalized();
                Vector3 fPos = pos + radDir * (0.45f * scale);
                SpawnEmitter(
                    EmitterSmoke,
                    startPos: fPos - radDir * 0.18f,
                    endPos: fPos + radDir * 0.30f,
                    velStart: radDir * (3.4f * scale) + Vector3.Up * 0.35f,
                    velEnd: radDir * (1.2f * scale) + Vector3.Up * 0.85f,
                    radiusA0: 0.65f * scale,
                    radiusA1: 1.95f * scale,
                    radiusB0: 0.72f * scale,
                    radiusB1: 2.15f * scale,
                    density0: 1.75f,
                    density1: 0.28f,
                    temp0: f == 0 ? 0.42f : 0.24f,
                    temp1: 0.0f,
                    tint0: new Color(0.065f, 0.065f, 0.070f),
                    tint1: new Color(0.042f, 0.042f, 0.046f),
                    lifetime: 0.92f + f * 0.16f,
                    flowSpeed: 0.85f,
                    softness: 0.45f,
                    drag: 1.9f,
                    buoyancy: 0.45f,
                    priority: 7);
            }

            SpawnVortexRing(
                center0: pos,
                axis: n,
                majorRadius0: 0.95f * scale,
                radialVel: 3.0f,
                driftVel: 0.8f,
                gamma: 12f * scale,
                coreEpsilon: 0.95f * scale,
                decayRate: 0.85f,
                lifetime: 1.3f,
                priority: 6);
            return;
        }

        if (isPlasma || isSwarm || isThermal)
        {
            Color pTint0 = isPlasma
                ? new Color(0.08f, 0.46f, 0.68f)
                : isSwarm
                    ? new Color(0.22f, 0.56f, 0.14f)
                    : new Color(0.14f, 0.24f, 0.30f);

            // Compact hot flash core (short-lived, spherical — NO upright cyan popsicle!).
            SpawnEmitter(
                EmitterPlasmaBurst,
                startPos: pos + n * 0.18f,
                endPos: pos + n * (0.42f * scale),
                velStart: n * 1.1f,
                velEnd: n * 1.8f,
                radiusA0: 0.62f * scale,
                radiusA1: 1.45f * scale,
                radiusB0: 0.66f * scale,
                radiusB1: 1.55f * scale,
                density0: 1.75f,
                density1: 0.10f,
                temp0: 1.95f,
                temp1: 0.0f,
                tint0: pTint0 * 1.25f,
                tint1: new Color(0.06f, 0.10f, 0.14f),
                lifetime: isThermal ? 0.12f : 0.16f,
                flowSpeed: 1.1f,
                softness: 0.44f,
                drag: 2.2f,
                buoyancy: 0.4f,
                priority: 7);

            // 3 low lateral plasma/ozone lobes hugging the impact plane.
            int pLobes = isThermal ? 2 : 3;
            for (int p = 0; p < pLobes; p++)
            {
                float ang = p * (MathF.Tau / pLobes) + NextFloat() * 0.7f;
                Vector3 radDir = tangentA * MathF.Cos(ang) + tangentB * MathF.Sin(ang);
                Vector3 lPos = pos + radDir * (0.55f * scale) + n * ((0.22f + NextFloat() * 0.25f) * scale);
                SpawnEmitter(
                    p == 2 ? EmitterSmoke : EmitterPlasmaBurst,
                    startPos: lPos - radDir * 0.20f,
                    endPos: lPos + radDir * (0.38f * scale) + n * (0.18f * scale),
                    velStart: radDir * (2.6f * scale) + n * (0.9f * scale),
                    velEnd: radDir * (1.2f * scale) + n * (1.5f * scale),
                    radiusA0: 0.58f * scale,
                    radiusA1: 1.85f * scale,
                    radiusB0: 0.62f * scale,
                    radiusB1: 1.95f * scale,
                    density0: p == 2 ? 1.35f : 1.55f,
                    density1: 0.18f,
                    temp0: p == 2 ? 0.35f : 1.25f,
                    temp1: 0.0f,
                    tint0: p == 2 ? new Color(0.06f, 0.08f, 0.10f) : pTint0,
                    tint1: new Color(0.045f, 0.055f, 0.065f),
                    lifetime: isThermal ? 0.42f : 0.72f + p * 0.14f,
                    flowSpeed: 0.85f,
                    softness: 0.45f,
                    drag: 1.6f,
                    buoyancy: 0.55f,
                    priority: 6);
            }
        }
        else
        {
            // Ground HE / recoilless / rocket: cauliflower multi-lobe burst fanning OUT across the surface (NO tall vertical sausage!).
            Color sootTint0 = gLin * 0.20f + new Color(0.055f, 0.048f, 0.044f);
            Color sootTint1 = new(0.042f, 0.040f, 0.038f);

            // Stage 1: brief low white-gold flash hemisphere.
            SpawnEmitter(
                EmitterFireball,
                startPos: pos + n * (0.20f * scale),
                endPos: pos + n * (0.48f * scale),
                velStart: n * 1.4f,
                velEnd: n * 2.0f,
                radiusA0: 0.82f * scale,
                radiusA1: 1.85f * scale,
                radiusB0: 0.88f * scale,
                radiusB1: 1.95f * scale,
                density0: 1.85f,
                density1: 0.12f,
                temp0: 2.05f,
                temp1: 0.0f,
                tint0: sootTint0,
                tint1: sootTint1,
                lifetime: 0.10f,
                flowSpeed: 1.15f,
                softness: 0.42f,
                drag: 2.4f,
                buoyancy: 0.45f,
                priority: isRecoilless ? 9 : 7);

            // Stage 2: 3 asymmetric ground-burst fireball lobes fanning radially outward.
            for (int l = 0; l < 3; l++)
            {
                float ang = l * (MathF.Tau / 3f) + NextFloat() * 0.75f;
                Vector3 radDir = tangentA * MathF.Cos(ang) + tangentB * MathF.Sin(ang);
                float h = (l == 0 ? 0.45f : 0.25f + NextFloat() * 0.28f) * scale;
                Vector3 lPos = pos + radDir * (0.58f * scale) + n * h;
                Vector3 lSpan = radDir * (0.35f * scale) + n * (0.20f * scale);
                SpawnEmitter(
                    EmitterFireball,
                    startPos: lPos - lSpan * 0.45f,
                    endPos: lPos + lSpan * 0.55f,
                    velStart: radDir * (2.6f * scale) + n * (1.5f * scale),
                    velEnd: radDir * (1.4f * scale) + n * (2.1f * scale) + Vector3.Up * 0.9f,
                    radiusA0: (0.78f + l * 0.08f) * scale,
                    radiusA1: (2.25f + l * 0.22f) * scale,
                    radiusB0: (0.85f + l * 0.08f) * scale,
                    radiusB1: (2.45f + l * 0.22f) * scale,
                    density0: 1.95f,
                    density1: 0.34f,
                    temp0: l == 0 ? 1.58f : (1.18f + NextFloat() * 0.25f),
                    temp1: 0.0f,
                    tint0: sootTint0,
                    tint1: sootTint1,
                    lifetime: (isRecoilless || wClass == WeaponVisualClass.RocketSalvo ? 1.35f : 0.95f) + l * 0.18f,
                    flowSpeed: 0.85f,
                    softness: 0.44f,
                    drag: 1.35f,
                    buoyancy: 0.65f,
                    priority: isRecoilless ? 8 : 6);
            }

            // Stage 3: 2 outward-rolling dark soot/dirt skirt puffs wrapping the blast base.
            for (int d = 0; d < 2; d++)
            {
                float ang = d * MathF.PI + 0.6f + NextFloat() * 0.8f;
                Vector3 radDir = tangentA * MathF.Cos(ang) + tangentB * MathF.Sin(ang);
                Vector3 dPos = pos + radDir * (0.95f * scale) + n * (0.12f * scale);
                SpawnEmitter(
                    EmitterSmoke,
                    startPos: dPos - radDir * (0.30f * scale),
                    endPos: dPos + radDir * (0.65f * scale) + n * (0.22f * scale),
                    velStart: radDir * (3.6f * scale) + n * (0.65f * scale),
                    velEnd: radDir * (1.8f * scale) + n * (1.1f * scale),
                    radiusA0: 0.95f * scale,
                    radiusA1: 3.10f * scale,
                    radiusB0: 1.10f * scale,
                    radiusB1: 3.35f * scale,
                    density0: 1.30f,
                    density1: 0.16f,
                    temp0: 0.18f,
                    temp1: 0.0f,
                    tint0: gLin * 0.62f + new Color(0.04f, 0.038f, 0.035f),
                    tint1: gLin * 0.36f,
                    lifetime: 1.55f,
                    flowSpeed: 0.72f,
                    softness: 0.48f,
                    drag: 1.6f,
                    buoyancy: 0.35f,
                    priority: 6);
            }
        }

        if (isRecoilless || wClass is WeaponVisualClass.RocketSalvo or WeaponVisualClass.PlasmaPpc or WeaponVisualClass.Explosive)
        {
            SpawnFlowImpulse(
                FlowShockShell,
                pos,
                n,
                radius0: 0.9f,
                radius1: 10.5f * scale,
                strength0: 42f * scale,
                strength1: 7f,
                shellThickness: 2.6f,
                shockPressure0: 0.52f,
                shockPressure1: 0.0f,
                lifetime: 0.24f,
                priority: 7);
        }

        if (isRecoilless || wClass is WeaponVisualClass.RocketSalvo or WeaponVisualClass.Explosive)
        {
            SpawnVortexRing(
                center0: pos + n * 0.30f,
                axis: n,
                majorRadius0: 1.25f * scale,
                radialVel: 3.4f,
                driftVel: 1.2f,
                gamma: 13f * scale,
                coreEpsilon: 1.35f * scale,
                decayRate: 0.75f,
                lifetime: 1.8f,
                priority: isRecoilless ? 8 : 6);
        }
    }

    public void EmitSwarmLaunchPuff(Vector3 start, Vector3 aimDir, Color groundTint)
    {
        Vector3 dir = aimDir.LengthSquared() > 1e-4f ? aimDir.Normalized() : Vector3.Forward;
        Color gLin = groundTint.SrgbToLinear();
        Color popTint = new(
            Mathf.Lerp(0.46f, gLin.R, 0.20f),
            Mathf.Lerp(0.48f, gLin.G, 0.20f),
            Mathf.Lerp(0.44f, gLin.B, 0.20f));

        SpawnEmitter(
            EmitterSmoke,
            startPos: start - dir * 0.35f,
            endPos: start + dir * 0.95f,
            velStart: -dir * 1.8f + Vector3.Up * 0.9f,
            velEnd: -dir * 0.6f + Vector3.Up * 1.4f,
            radiusA0: 0.42f,
            radiusA1: 1.28f,
            radiusB0: 0.48f,
            radiusB1: 1.45f,
            density0: 1.15f,
            density1: 0.14f,
            temp0: 0.45f,
            temp1: 0f,
            tint0: popTint,
            tint1: popTint * 0.70f,
            lifetime: 0.58f,
            flowSpeed: 0.65f,
            softness: 0.46f,
            drag: 2.2f,
            buoyancy: 0.48f,
            priority: 6);
    }

    public void EmitMuzzleBreechPuff(Vector3 start, Vector3 end, Color groundTint, WeaponVisualClass wClass, bool isRecoilless)
    {
        Vector3 dir = (end - start).LengthSquared() > 1e-4f ? (end - start).Normalized() : Vector3.Forward;
        float scale = isRecoilless ? 1.15f : 0.85f;
        Color gLin = groundTint.SrgbToLinear();
        Color smokeTint = new(
            Mathf.Lerp(0.24f, gLin.R, 0.35f),
            Mathf.Lerp(0.22f, gLin.G, 0.35f),
            Mathf.Lerp(0.20f, gLin.B, 0.35f));

        if (isRecoilless)
        {
            // Small crisp forward muzzle gas seep (NOT a giant forward plume!).
            SpawnEmitter(
                EmitterSmoke,
                startPos: start,
                endPos: start + dir * 0.95f,
                velStart: dir * 2.2f + Vector3.Up * 0.4f,
                velEnd: dir * 1.4f + Vector3.Up * 0.9f,
                radiusA0: 0.42f,
                radiusA1: 1.05f,
                radiusB0: 0.48f,
                radiusB1: 1.25f,
                density0: 0.85f,
                density1: 0.12f,
                temp0: 0.55f,
                temp1: 0f,
                tint0: smokeTint,
                tint1: smokeTint * 0.72f,
                lifetime: 0.45f,
                flowSpeed: 0.6f,
                softness: 0.46f,
                drag: 2.5f,
                buoyancy: 0.45f,
                priority: 6);

            // True high-velocity rearward backblast cone (-dir) from the breech!
            Vector3 backDir = -dir;
            Vector3 breechPos = start - dir * 2.15f;

            // Hot flame exhaust core shooting rearward.
            SpawnEmitter(
                EmitterFireball,
                startPos: breechPos,
                endPos: breechPos + backDir * 2.9f,
                velStart: backDir * 10.5f,
                velEnd: backDir * 14.0f,
                radiusA0: 0.44f,
                radiusA1: 1.05f,
                radiusB0: 0.92f,
                radiusB1: 2.15f,
                density0: 1.75f,
                density1: 0.15f,
                temp0: 1.65f,
                temp1: 0.0f,
                tint0: new Color(0.18f, 0.13f, 0.09f),
                tint1: smokeTint,
                lifetime: 0.24f,
                flowSpeed: 1.15f,
                softness: 0.44f,
                drag: 2.8f,
                buoyancy: 0.25f,
                priority: 8);

            // Expanding dusty propellant backblast cone fanning rearward.
            SpawnEmitter(
                EmitterSmoke,
                startPos: breechPos + backDir * 0.35f,
                endPos: breechPos + backDir * 5.2f,
                velStart: backDir * 7.5f + Vector3.Up * 0.5f,
                velEnd: backDir * 10.5f + Vector3.Up * 1.4f,
                radiusA0: 0.58f,
                radiusA1: 1.45f,
                radiusB0: 1.38f,
                radiusB1: 3.35f,
                density0: 1.45f,
                density1: 0.18f,
                temp0: 0.42f,
                temp1: 0f,
                tint0: gLin * 0.48f + new Color(0.18f, 0.16f, 0.14f),
                tint1: gLin * 0.34f + new Color(0.10f, 0.095f, 0.09f),
                lifetime: 0.88f,
                flowSpeed: 0.85f,
                softness: 0.48f,
                drag: 2.1f,
                buoyancy: 0.45f,
                priority: 7);

            SpawnFlowImpulse(
                FlowShockShell,
                breechPos + backDir * 0.4f,
                backDir,
                radius0: 0.65f,
                radius1: 7.2f,
                strength0: 34f,
                strength1: 5f,
                shellThickness: 1.9f,
                shockPressure0: 0.48f,
                shockPressure1: 0f,
                lifetime: 0.20f,
                priority: 6);

            SpawnVortexRing(
                center0: breechPos + backDir * 0.85f,
                axis: backDir,
                majorRadius0: 0.55f,
                radialVel: 2.2f,
                driftVel: 4.5f,
                gamma: 12f,
                coreEpsilon: 0.72f,
                decayRate: 0.85f,
                lifetime: 0.75f,
                priority: 6);
            return;
        }

        SpawnEmitter(
            EmitterSmoke,
            startPos: start - dir * 0.20f,
            endPos: start + dir * (2.2f * scale),
            velStart: dir * 2.6f + Vector3.Up * 0.7f,
            velEnd: dir * 3.8f + Vector3.Up * 1.2f,
            radiusA0: 0.68f * scale,
            radiusA1: 1.55f * scale,
            radiusB0: 0.72f * scale,
            radiusB1: 1.85f * scale,
            density0: 1.25f,
            density1: 0.16f,
            temp0: 0.35f,
            temp1: 0f,
            tint0: smokeTint,
            tint1: smokeTint * 0.75f,
            lifetime: 0.50f,
            flowSpeed: 0.6f,
            softness: 0.44f,
            drag: 2.2f,
            buoyancy: 0.55f,
            priority: 6);

        if (wClass == WeaponVisualClass.RocketSalvo)
        {
            Vector3 backDir = -dir;
            SpawnFlowImpulse(
                FlowShockShell,
                start,
                backDir,
                radius0: 0.6f,
                radius1: 6.0f * scale,
                strength0: 26f,
                strength1: 4f,
                shellThickness: 1.8f,
                shockPressure0: 0.45f,
                shockPressure1: 0f,
                lifetime: 0.18f,
                priority: 5);

            SpawnVortexRing(
                center0: start + backDir * 0.4f,
                axis: backDir,
                majorRadius0: 0.45f * scale,
                radialVel: 1.8f,
                driftVel: 3.0f,
                gamma: 12f,
                coreEpsilon: 0.60f,
                decayRate: 0.85f,
                lifetime: 0.72f,
                priority: 6);
        }
    }

    public void EmitOrdnanceDetonation(Vector3 pos, Color accentCol, float splashRadius)
    {
        float scale = Math.Clamp(splashRadius / 4.2f, 0.75f, 1.85f);
        // 3 asymmetric fireball lobes + dark soot mantle (NO single upright cylinder!).
        for (int i = 0; i < 3; i++)
        {
            float ang = i * (MathF.Tau / 3f) + NextFloat() * 0.8f;
            Vector3 outDir = new(MathF.Cos(ang), 0.18f, MathF.Sin(ang));
            Vector3 lPos = pos + outDir * (0.65f * scale);
            SpawnEmitter(
                EmitterFireball,
                startPos: lPos - outDir * (0.25f * scale),
                endPos: lPos + outDir * (0.45f * scale),
                velStart: outDir * (2.8f * scale) + Vector3.Up * (0.9f * scale),
                velEnd: outDir * (1.4f * scale) + Vector3.Up * (2.0f * scale),
                radiusA0: (0.95f + i * 0.10f) * scale,
                radiusA1: (2.85f + i * 0.28f) * scale,
                radiusB0: (1.05f + i * 0.10f) * scale,
                radiusB1: (3.15f + i * 0.28f) * scale,
                density0: 2.0f,
                density1: 0.36f,
                temp0: i == 0 ? 1.85f : 1.32f,
                temp1: 0.04f,
                tint0: accentCol * 0.22f + new Color(0.055f, 0.05f, 0.046f),
                tint1: new Color(0.045f, 0.042f, 0.040f),
                lifetime: 1.85f + i * 0.22f,
                flowSpeed: 0.85f,
                softness: 0.42f,
                drag: 1.2f,
                buoyancy: 0.72f,
                priority: 9);
        }

        SpawnFlowImpulse(
            FlowShockShell,
            pos,
            Vector3.Up,
            radius0: 1.0f,
            radius1: Math.Clamp(splashRadius * 3.0f, 9f, 22f),
            strength0: 62f,
            strength1: 10f,
            shellThickness: 3.0f,
            shockPressure0: 0.65f,
            shockPressure1: 0f,
            lifetime: 0.32f,
            priority: 9);

        SpawnFlowImpulse(
            FlowThermalUpdraft,
            pos,
            Vector3.Up,
            radius0: 3.5f * scale,
            radius1: 6.2f * scale,
            strength0: 7.5f,
            strength1: 2.2f,
            shellThickness: 0f,
            shockPressure0: 0f,
            shockPressure1: 0f,
            lifetime: 2.2f,
            priority: 7);

        SpawnVortexRing(
            center0: pos + new Vector3(0f, 0.4f, 0f),
            axis: Vector3.Up,
            majorRadius0: 1.55f * scale,
            radialVel: 3.6f,
            driftVel: 1.6f,
            gamma: 16f * scale,
            coreEpsilon: 1.45f * scale,
            decayRate: 0.68f,
            lifetime: 2.0f,
            priority: 9);
    }

    public void UpdateOrdnanceRibbon(int ordnanceId, Vector3 pos, Vector3 vel, Color accentCol, bool isRocket)
    {
        Vector3 back = vel.LengthSquared() > 1f ? -vel.Normalized() : Vector3.Up;
        Vector3 drift = back * 1.4f + Vector3.Up * 0.55f;
        AdvancePinnedRibbon(
            ribbonKey: (2UL << 32) | (uint)ordnanceId,
            type: isRocket ? EmitterFireball : EmitterSmoke,
            liveHeadPos: pos,
            travelVel: vel,
            driftVel: drift,
            radius0: isRocket ? 0.68f : 0.45f,
            radius1: isRocket ? 2.10f : 1.25f,
            density0: isRocket ? 1.10f : 0.65f,
            density1: 0.05f,
            temp0: isRocket ? 0.88f : 0.10f,
            temp1: 0f,
            tint0: isRocket ? (accentCol * 0.24f + new Color(0.56f, 0.50f, 0.45f)) : accentCol * 0.65f,
            tint1: new Color(0.32f, 0.30f, 0.28f),
            lifetime: isRocket ? 2.15f : 0.55f,
            softness: 0.48f,
            drag: 1.6f,
            buoyancy: 0.45f,
            splitLen: isRocket ? 15.0f : 10.0f,
            maxHeadAge: 0.16f,
            maxCosTurn: 0.985f,
            headPriority: isRocket ? 6 : 5,
            tailPriority: 4);

        if (isRocket &&
            ActiveVortexCount < 42 &&
            !_vortices.HasRecentTubeNear(new System.Numerics.Vector3(pos.X, pos.Y, pos.Z), maxDistance: 4.5f, maxAgeSec: 0.10f))
        {
            Vector3 segEnd = pos + back * 4.5f;
            SpawnVortexTube(
                posA: pos,
                posB: segEnd,
                gamma: 14f,
                coreEpsilon: 0.75f,
                axialVel: -6.0f,
                decayRate: 0.40f,
                lifetime: 1.15f,
                priority: 4);
        }
    }

    public void RetireOrdnanceRibbon(int ordnanceId) =>
        RetireRibbonByKey((2UL << 32) | (uint)ordnanceId);

    public void EmitOrdnanceTrailCapsule(Vector3 tailPos, Vector3 pos, Vector3 vel, Color accentCol, bool isRocket)
    {
        Vector3 back = vel.LengthSquared() > 1f ? -vel.Normalized() : Vector3.Up;
        Vector3 segStart = pos;
        Vector3 segEnd = pos.DistanceSquaredTo(tailPos) > 0.25f ? tailPos : pos + back * 2.2f;
        SpawnEmitter(
            isRocket ? EmitterFireball : EmitterSmoke,
            startPos: segStart,
            endPos: segEnd,
            velStart: back * 1.4f + Vector3.Up * 0.5f,
            velEnd: back * 0.8f + Vector3.Up * 1.1f,
            radiusA0: isRocket ? 0.55f : 0.38f,
            radiusA1: isRocket ? 1.85f : 1.15f,
            radiusB0: isRocket ? 0.72f : 0.48f,
            radiusB1: isRocket ? 2.25f : 1.35f,
            density0: isRocket ? 0.92f : 0.58f,
            density1: 0.06f,
            temp0: isRocket ? 0.75f : 0.10f,
            temp1: 0f,
            tint0: isRocket ? new Color(0.62f, 0.56f, 0.50f) : accentCol * 0.65f,
            tint1: new Color(0.32f, 0.30f, 0.28f),
            lifetime: isRocket ? 0.95f : 0.55f,
            flowSpeed: 0.65f,
            softness: 0.46f,
            drag: 1.6f,
            buoyancy: 0.45f,
            priority: 4);

        if (isRocket &&
            ActiveVortexCount < 42 &&
            !_vortices.HasRecentTubeNear(new System.Numerics.Vector3(segStart.X, segStart.Y, segStart.Z), maxDistance: 2.5f, maxAgeSec: 0.12f))
        {
            SpawnVortexTube(
                posA: segStart,
                posB: segEnd,
                gamma: 14f,
                coreEpsilon: 0.75f,
                axialVel: -6.0f,
                decayRate: 0.40f,
                lifetime: 0.95f,
                priority: 4);
        }
    }

    public void EmitThermalPoolPlume(Vector3 pos, float radius, Color accentCol)
    {
        if (ActiveEmitterCount >= 116)
        {
            return;
        }
        float r = Math.Clamp(radius * 0.55f, 1.4f, 4.5f);
        SpawnEmitter(
            EmitterThermalPool,
            startPos: pos + new Vector3(NextSigned() * r * 0.45f, 0.2f, NextSigned() * r * 0.45f),
            endPos: pos + new Vector3(NextSigned() * r * 0.35f, 2.8f, NextSigned() * r * 0.35f),
            velStart: Vector3.Up * 1.1f,
            velEnd: Vector3.Up * 2.2f,
            radiusA0: r * 0.55f,
            radiusA1: r * 0.85f,
            radiusB0: r * 0.40f,
            radiusB1: r * 0.95f,
            density0: 0.78f,
            density1: 0.10f,
            temp0: 0.85f,
            temp1: 0.15f,
            tint0: accentCol,
            tint1: accentCol * 0.55f,
            lifetime: 0.75f,
            flowSpeed: 0.75f,
            softness: 0.45f,
            drag: 1.0f,
            buoyancy: 0.85f,
            priority: 5);

        SpawnFlowImpulse(
            FlowThermalUpdraft,
            pos,
            Vector3.Up,
            radius0: radius,
            radius1: radius * 1.15f,
            strength0: 7.5f,
            strength1: 7.5f,
            shellThickness: 0f,
            shockPressure0: 0f,
            shockPressure1: 0f,
            lifetime: 0.45f,
            priority: 4);
    }

    public void UpdatePodReentryRibbon(int podId, Vector3 podPos, Vector3 podVel, Vector3 podUp, float heatGlow, bool isContender)
    {
        float podScale = isContender ? 1.0f : 0.72f;
        Vector3 upTrail = podUp.LengthSquared() > 1e-4f ? podUp.Normalized() : Vector3.Up;
        // Anchor wake behind the heatshield shoulder so the front-most capsule bound stays strictly behind y=0 nose.
        Vector3 headTip = podPos + upTrail * (2.25f * podScale);
        Vector3 driftVel = upTrail * 2.4f;
        AdvancePinnedRibbon(
            ribbonKey: (1UL << 32) | (uint)podId,
            type: EmitterRetroPlume,
            liveHeadPos: headTip,
            travelVel: podVel,
            driftVel: driftVel,
            radius0: 1.10f * podScale,
            radius1: 3.35f * podScale,
            density0: 0.72f,
            density1: 0.05f,
            temp0: 0.85f + heatGlow * 0.55f,
            temp1: 0.0f,
            tint0: new Color(0.42f, 0.30f, 0.24f),
            tint1: new Color(0.18f, 0.17f, 0.17f),
            lifetime: 0.58f,
            softness: 0.46f,
            drag: 1.6f,
            buoyancy: 0.4f,
            splitLen: 11.5f,
            maxHeadAge: 0.16f,
            maxCosTurn: 0.985f,
            headPriority: isContender ? 7 : 5,
            tailPriority: isContender ? 6 : 4);

        if (ActiveVortexCount < 44 &&
            !_vortices.HasRecentTubeNear(new System.Numerics.Vector3(headTip.X, headTip.Y, headTip.Z), maxDistance: 4.5f, maxAgeSec: 0.10f))
        {
            SpawnVortexTube(
                posA: headTip,
                posB: headTip + upTrail * (4.5f * podScale),
                gamma: isContender ? 18f : 12f,
                coreEpsilon: 0.95f * podScale,
                axialVel: -8.0f,
                decayRate: 0.55f,
                lifetime: 0.52f,
                priority: isContender ? 7 : 4);
        }
    }

    public void RetirePodReentryRibbon(int podId) =>
        RetireRibbonByKey((1UL << 32) | (uint)podId);

    public void EmitPodRetroPlume(Vector3 podBasePos, float agl, Color groundTint, Vector3 podUp, bool isContender)
    {
        float scale = isContender ? 1.25f : 0.88f;
        float jetLen = MathF.Min(12f * scale, MathF.Max(3.5f, agl * 0.6f));
        Vector3 upDir = podUp.LengthSquared() > 1e-4f ? podUp.Normalized() : Vector3.Up;
        Vector3 refVec = MathF.Abs(upDir.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
        Vector3 tangentA = refVec.Cross(upDir).Normalized();
        Vector3 tangentB = upDir.Cross(tangentA).Normalized();
        Vector3 retroEnd = podBasePos - upDir * jetLen;
        SpawnEmitter(
            EmitterRetroPlume,
            startPos: podBasePos + upDir * (0.35f * scale),
            endPos: retroEnd,
            velStart: -upDir * 8f,
            velEnd: -upDir * 4f + tangentA * (NextSigned() * 2.5f) + tangentB * (NextSigned() * 2.5f),
            radiusA0: 1.55f * scale,
            radiusA1: 2.25f * scale,
            radiusB0: 1.65f * scale,
            radiusB1: 3.4f * scale,
            density0: 1.85f,
            density1: 0.24f,
            temp0: 1.55f,
            temp1: 0.14f,
            tint0: new Color(0.60f, 0.48f, 0.38f),
            tint1: groundTint * 0.72f,
            lifetime: 0.26f,
            flowSpeed: 1.1f,
            softness: 0.40f,
            drag: 1.8f,
            buoyancy: 0.2f,
            priority: isContender ? 9 : 6);

        if (ActiveVortexCount < 44 &&
            !_vortices.HasRecentTubeNear(new System.Numerics.Vector3(podBasePos.X, podBasePos.Y, podBasePos.Z), maxDistance: 3.0f, maxAgeSec: 0.08f))
        {
            SpawnVortexTube(
                posA: podBasePos,
                posB: retroEnd,
                gamma: isContender ? 20f : 14f,
                coreEpsilon: 1.1f * scale,
                axialVel: -10.0f,
                decayRate: 0.70f,
                lifetime: 0.30f,
                priority: isContender ? 8 : 5);
        }

        if (agl < 65f)
        {
            float washT = Math.Clamp(1f - agl / 65f, 0.20f, 1f);
            Vector3 groundPos = podBasePos - new Vector3(0f, MathF.Max(0f, agl), 0f) + new Vector3(0f, 0.6f, 0f);
            SpawnEmitter(
                EmitterSmoke,
                startPos: groundPos + new Vector3(-1.8f * scale, 0f, 0f),
                endPos: groundPos + new Vector3(1.8f * scale, 0.4f, 0f),
                velStart: new Vector3(-3.5f * washT, 1.1f, NextSigned() * 2.2f),
                velEnd: new Vector3(3.5f * washT, 1.3f, NextSigned() * 2.2f),
                radiusA0: 1.2f * scale,
                radiusA1: 2.8f * scale * washT + 0.9f,
                radiusB0: 1.2f * scale,
                radiusB1: 2.8f * scale * washT + 0.9f,
                density0: 0.40f * washT,
                density1: 0.02f,
                temp0: 0.06f,
                temp1: 0f,
                tint0: groundTint,
                tint1: groundTint * 0.78f,
                lifetime: 0.40f,
                flowSpeed: 0.85f,
                softness: 0.48f,
                drag: 1.6f,
                buoyancy: 0.35f,
                priority: isContender ? 8 : 5);

            SpawnFlowImpulse(
                FlowRetroDownwash,
                groundPos,
                Vector3.Down,
                radius0: 14.0f * scale,
                radius1: 18.0f * scale,
                strength0: 42f * washT,
                strength1: 30f * washT,
                shellThickness: 0f,
                shockPressure0: 0.65f * washT,
                shockPressure1: 0.35f * washT,
                lifetime: 0.14f,
                priority: isContender ? 9 : 6);
        }
    }

    public void EmitPodTouchdownPlume(Vector3 pos, Vector3 normal, Color groundTint, bool isContender)
    {
        float scale = isContender ? 1.40f : 0.95f;
        SpawnEmitter(
            EmitterFireball,
            startPos: pos + normal * 0.6f,
            endPos: pos + normal * (2.6f * scale),
            velStart: normal * 1.8f,
            velEnd: normal * 3.4f,
            radiusA0: 1.1f * scale,
            radiusA1: 3.2f * scale,
            radiusB0: 1.3f * scale,
            radiusB1: 3.6f * scale,
            density0: 0.72f,
            density1: 0.05f,
            temp0: 1.15f,
            temp1: 0.0f,
            tint0: groundTint * 0.82f,
            tint1: groundTint * 0.55f,
            lifetime: isContender ? 0.75f : 0.60f,
            flowSpeed: 0.85f,
            softness: 0.46f,
            drag: 1.3f,
            buoyancy: 0.65f,
            priority: isContender ? 10 : 7);

        SpawnFlowImpulse(
            FlowShockShell,
            pos + normal * 0.4f,
            normal,
            radius0: 1.8f,
            radius1: 22.0f * scale,
            strength0: 68f * scale,
            strength1: 12f,
            shellThickness: 3.2f,
            shockPressure0: 1.1f,
            shockPressure1: 0f,
            lifetime: 0.35f,
            priority: 10);

        Vector3 touchAxis = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
        SpawnVortexRing(
            center0: pos + touchAxis * 0.6f,
            axis: touchAxis,
            majorRadius0: 3.2f,
            radialVel: 6.5f,
            driftVel: 1.4f,
            gamma: 38f * (isContender ? 1.0f : 0.75f),
            coreEpsilon: 1.4f * scale,
            decayRate: 0.60f,
            lifetime: 2.4f,
            priority: isContender ? 10 : 7);
    }

    public void EmitBuildingCollapseDust(
        Vector3 pos,
        float radiusM,
        CgaMaterialClass matClass,
        bool isFullCollapse,
        bool isDetachmentStage = false,
        float impactMomentum = 0f,
        GpuSparksSystem? gpuSparks = null)
    {
        float scale = Math.Clamp(radiusM / 4.5f, 0.75f, 2.2f);
        Color dustTint0 = matClass switch
        {
            CgaMaterialClass.FortressStone => new Color(0.38f, 0.35f, 0.31f),
            CgaMaterialClass.Concrete => new Color(0.52f, 0.50f, 0.47f),
            CgaMaterialClass.Masonry => new Color(0.62f, 0.54f, 0.44f),
            CgaMaterialClass.Steel => new Color(0.32f, 0.33f, 0.35f),
            _ => new Color(0.56f, 0.48f, 0.38f)
        };
        Color dustTint1 = dustTint0 * 0.65f;

        if (isDetachmentStage)
        {
            // Light fracture-seam puff as structural assembly tilts/shears away from intact base.
            for (int p = 0; p < 2; p++)
            {
                float ang = p * MathF.PI + NextFloat() * 1.4f;
                Vector3 seamDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
                Vector3 sPos = pos + seamDir * (0.8f * scale) + new Vector3(0f, 0.3f, 0f);
                SpawnEmitter(
                    EmitterSmoke,
                    startPos: sPos,
                    endPos: sPos + seamDir * (1.2f * scale) + Vector3.Up * (1.1f * scale),
                    velStart: seamDir * (2.2f * scale) + Vector3.Up * 0.8f,
                    velEnd: seamDir * (1.1f * scale) + Vector3.Up * 1.5f,
                    radiusA0: 0.95f * scale,
                    radiusA1: Math.Clamp(3.6f * scale, 2.8f, 6.0f),
                    radiusB0: 1.15f * scale,
                    radiusB1: Math.Clamp(4.2f * scale, 3.2f, 6.8f),
                    density0: 0.82f,
                    density1: 0.08f,
                    temp0: 0.05f,
                    temp1: 0f,
                    tint0: dustTint0,
                    tint1: dustTint1,
                    lifetime: 2.3f + NextFloat() * 0.6f,
                    flowSpeed: 0.55f,
                    softness: 0.52f,
                    drag: 1.45f,
                    buoyancy: 0.32f,
                    priority: 6);
            }
            gpuSparks?.EmitDustMotes(
                pos,
                Vector3.Up,
                24,
                new Color(dustTint0.R, dustTint0.G, dustTint0.B, 0.84f),
                4.8f,
                0.068f);
            return;
        }

        float momentumNorm = impactMomentum > 0f
            ? Math.Clamp(MathF.Pow(impactMomentum / 160_000f, 0.35f), 0.85f, 1.55f)
            : (isFullCollapse ? 1.25f : 0.95f);
        float centralRadiusA1 = Math.Clamp(9.0f + 5.0f * ((momentumNorm - 0.85f) / 0.70f), 9.0f, 14.0f);
        float centralLife = 6.2f + NextFloat() * 1.2f; // 6.2 - 7.4s

        SpawnEmitter(
            EmitterSmoke,
            startPos: pos + new Vector3(NextSigned() * 1.4f, 0.6f, NextSigned() * 1.4f),
            endPos: pos + new Vector3(NextSigned() * 2.0f, 4.2f * scale * momentumNorm, NextSigned() * 2.0f),
            velStart: new Vector3(NextSigned() * 1.8f, 2.8f * scale * momentumNorm, NextSigned() * 1.8f),
            velEnd: new Vector3(NextSigned() * 2.6f, 4.4f * scale * momentumNorm, NextSigned() * 2.6f),
            radiusA0: 2.4f * scale,
            radiusA1: centralRadiusA1,
            radiusB0: 2.8f * scale,
            radiusB1: centralRadiusA1 * 1.14f,
            density0: isFullCollapse ? 2.45f : 1.95f,
            density1: 0.14f,
            temp0: isFullCollapse ? 0.38f : 0.18f,
            temp1: 0f,
            tint0: dustTint0,
            tint1: dustTint1,
            lifetime: centralLife,
            flowSpeed: 0.78f,
            softness: 0.50f,
            drag: 1.15f,
            buoyancy: 0.52f,
            priority: isFullCollapse ? 9 : 8);

        // 5 radial street-level rolling dust surge plumes beneath the rising masonry column.
        for (int s = 0; s < 5; s++)
        {
            float ang = s * (MathF.Tau / 5f) + NextFloat() * 0.45f;
            Vector3 outDir = new(MathF.Cos(ang), 0f, MathF.Sin(ang));
            Vector3 sPos = pos + outDir * (1.8f * scale) + new Vector3(0f, 0.45f, 0f);
            float surgeRadiusA1 = Math.Clamp(6.2f * scale * momentumNorm, 5.4f, 10.5f);
            SpawnEmitter(
                EmitterSmoke,
                startPos: sPos - outDir * (0.5f * scale),
                endPos: sPos + outDir * (1.6f * scale),
                velStart: outDir * (6.4f * scale * momentumNorm) + Vector3.Up * 0.55f,
                velEnd: outDir * (2.6f * scale * momentumNorm) + Vector3.Up * 1.35f,
                radiusA0: 1.75f * scale,
                radiusA1: surgeRadiusA1,
                radiusB0: 2.05f * scale,
                radiusB1: surgeRadiusA1 * 1.12f,
                density0: isFullCollapse ? 1.85f : 1.45f,
                density1: 0.12f,
                temp0: 0.10f,
                temp1: 0f,
                tint0: dustTint0,
                tint1: dustTint1,
                lifetime: 6.0f + NextFloat() * 1.3f,
                flowSpeed: 0.72f,
                softness: 0.52f,
                drag: 1.35f,
                buoyancy: 0.28f,
                priority: isFullCollapse ? 8 : 7);
        }

        SpawnFlowImpulse(
            FlowShockShell,
            pos + Vector3.Up * 0.6f,
            Vector3.Up,
            radius0: 1.6f,
            radius1: Math.Clamp(radiusM * 3.2f * momentumNorm, 12f, 30f),
            strength0: 58f * scale * momentumNorm,
            strength1: 10f,
            shellThickness: 3.2f,
            shockPressure0: 0.75f,
            shockPressure1: 0f,
            lifetime: 0.38f,
            priority: 8);

        SpawnVortexRing(
            center0: pos + Vector3.Up * 1.2f,
            axis: Vector3.Up,
            majorRadius0: Math.Clamp(radiusM * 0.65f, 2.8f, 6.5f),
            radialVel: 5.5f * momentumNorm,
            driftVel: 1.8f,
            gamma: 34f * momentumNorm,
            coreEpsilon: 1.8f * scale,
            decayRate: 0.45f,
            lifetime: 3.2f,
            priority: isFullCollapse ? 8 : 7);

        if (gpuSparks is not null)
        {
            int moteCount = Math.Clamp((int)MathF.Round(105f * momentumNorm), 80, 160);
            int ashCount = Math.Clamp((int)MathF.Round(74f * momentumNorm), 60, 100);
            gpuSparks.EmitDustMotes(
                pos + Vector3.Up * 0.5f,
                Vector3.Up,
                moteCount,
                new Color(dustTint0.R, dustTint0.G, dustTint0.B, 0.90f),
                8.5f * momentumNorm,
                0.088f);
            gpuSparks.EmitAshFlakes(
                pos + Vector3.Up * 1.4f,
                ashCount,
                spreadRadius: Math.Clamp(radiusM * 0.85f, 2.2f, 5.5f),
                speed: 3.4f * momentumNorm,
                widthM: 0.082f,
                lifeMin: 2.6f,
                lifeMax: 5.2f);
        }
    }

    public void EmitThermalVentPlume(Vector3 pos, float thermalRatio, Vector3 rearDriftDir = default)
    {
        if (ActiveEmitterCount >= 112)
        {
            return;
        }
        float heatT = Math.Clamp((thermalRatio - 0.72f) / 0.28f, 0f, 1f);
        Vector3 drift = rearDriftDir.LengthSquared() > 1e-4f
            ? rearDriftDir.Normalized()
            : Vector3.Zero;
        SpawnEmitter(
            EmitterSmoke,
            startPos: pos,
            endPos: pos + drift * 0.55f + new Vector3(0f, 0.65f, 0f),
            velStart: drift * 1.4f + new Vector3(NextSigned() * 0.25f, 1.15f, NextSigned() * 0.25f),
            velEnd: drift * 2.1f + new Vector3(NextSigned() * 0.35f, 1.55f, NextSigned() * 0.35f),
            radiusA0: 0.22f,
            radiusA1: 0.45f + heatT * 0.14f,
            radiusB0: 0.25f,
            radiusB1: 0.52f + heatT * 0.16f,
            density0: 0.16f + heatT * 0.06f,
            density1: 0.0f,
            temp0: 0f,
            temp1: 0f,
            tint0: new Color(0.86f, 0.89f, 0.92f),
            tint1: new Color(0.76f, 0.80f, 0.84f),
            lifetime: 0.35f,
            flowSpeed: 0.50f,
            softness: 0.65f,
            drag: 1.8f,
            buoyancy: 0.55f,
            priority: 4);
    }

    public void EmitDamageSmokePlume(Vector3 pos, float coreHpRatio)
    {
        if (ActiveEmitterCount >= 112)
        {
            return;
        }
        float dmgT = Math.Clamp((0.35f - coreHpRatio) / 0.35f, 0f, 1f);
        SpawnEmitter(
            dmgT > 0.35f ? EmitterFireball : EmitterSmoke,
            startPos: pos,
            endPos: pos + new Vector3(0f, 1.8f, 0f),
            velStart: new Vector3(NextSigned() * 0.5f, 2.1f, NextSigned() * 0.5f),
            velEnd: new Vector3(NextSigned() * 0.8f, 3.2f, NextSigned() * 0.8f),
            radiusA0: 0.95f,
            radiusA1: 2.00f + dmgT * 0.65f,
            radiusB0: 1.10f,
            radiusB1: 2.35f + dmgT * 0.75f,
            density0: 1.65f,
            density1: 0.24f,
            temp0: dmgT > 0.30f ? 0.85f + dmgT * 0.55f : 0.12f,
            temp1: 0f,
            tint0: new Color(0.11f, 0.10f, 0.095f),
            tint1: new Color(0.06f, 0.06f, 0.06f),
            lifetime: 0.95f,
            flowSpeed: 0.7f,
            softness: 0.42f,
            drag: 1.1f,
            buoyancy: 0.85f,
            priority: 5);
    }

    public void EmitFootstepOrTirePuff(Vector3 pos, Color groundTint, float scale)
    {
        // Strictly gated under 48 active emitters so combat explosions never drop slots and desert stays within GPU budget
        if (ActiveEmitterCount >= 48)
        {
            return;
        }
        Color gLin = groundTint.SrgbToLinear();
        SpawnEmitter(
            EmitterSmoke,
            startPos: pos,
            endPos: pos + new Vector3(NextSigned() * 0.4f, 0.45f, NextSigned() * 0.4f),
            velStart: new Vector3(NextSigned() * 1.1f, 0.9f, NextSigned() * 1.1f),
            velEnd: new Vector3(NextSigned() * 1.4f, 1.4f, NextSigned() * 1.4f),
            radiusA0: 0.48f * scale,
            radiusA1: 1.55f * scale,
            radiusB0: 0.58f * scale,
            radiusB1: 1.75f * scale,
            density0: 0.38f,
            density1: 0.04f,
            temp0: 0f,
            temp1: 0f,
            tint0: gLin * 1.1f,
            tint1: gLin * 0.75f,
            lifetime: 0.44f,
            flowSpeed: 0.45f,
            softness: 0.50f,
            drag: 2.0f,
            buoyancy: 0.35f,
            priority: 1);
    }

    private int FindOrEvictEmitterSlot(int priority)
    {
        int oldestIdx = -1;
        int lowestPri = int.MaxValue;
        float oldestAge = -1f;
        for (int i = 0; i < MaxEmitters; i++)
        {
            if (!_emitters[i].Active)
            {
                return i;
            }
            // Active pinned ribbon heads keep a +100 effective priority shield so live trails aren't severed mid-flight
            int effPri = _emitters[i].Priority + (_emitters[i].IsPinnedHead ? 100 : 0);
            if (effPri < lowestPri ||
                (effPri == lowestPri && _emitters[i].Age > oldestAge))
            {
                lowestPri = effPri;
                oldestAge = _emitters[i].Age;
                oldestIdx = i;
            }
        }
        return lowestPri <= priority ? oldestIdx : -1;
    }

    private int FindOrEvictImpulseSlot(int priority)
    {
        int oldestIdx = -1;
        int lowestPri = int.MaxValue;
        float oldestAge = -1f;
        for (int i = 0; i < MaxFlowImpulses; i++)
        {
            if (!_impulses[i].Active)
            {
                return i;
            }
            if (_impulses[i].Priority < lowestPri ||
                (_impulses[i].Priority == lowestPri && _impulses[i].Age > oldestAge))
            {
                lowestPri = _impulses[i].Priority;
                oldestAge = _impulses[i].Age;
                oldestIdx = i;
            }
        }
        return lowestPri <= priority ? oldestIdx : -1;
    }

    private int CountActiveEmitters()
    {
        int count = 0;
        for (int i = 0; i < MaxEmitters; i++)
        {
            if (_emitters[i].Active) count++;
        }
        return count;
    }

    private int CountActiveImpulses()
    {
        int count = 0;
        for (int i = 0; i < MaxFlowImpulses; i++)
        {
            if (_impulses[i].Active) count++;
        }
        return count;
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
}
