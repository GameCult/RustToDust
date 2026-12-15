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
    private readonly VortexBrushPool _vortices = new();
    private readonly Dictionary<ulong, PinnedRibbonState> _ribbons = new(32);
    private readonly List<ulong> _staleRibbonKeys = new(16);

    private readonly object _sync = new();
    private readonly byte[] _emitterBytes = new byte[MaxEmitters * EmitterStrideBytes];
    private readonly byte[] _impulseBytes = new byte[MaxFlowImpulses * ImpulseStrideBytes];
    private int _packedEmitterCount;
    private int _packedImpulseCount;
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
            Array.Clear(_emitterBytes, 0, _emitterBytes.Length);
            Array.Clear(_impulseBytes, 0, _impulseBytes.Length);
        }
    }

    public void Step(float dt)
    {
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        _elapsedTime += stepDt;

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
            float tempA = MathF.Max(0f, Mathf.Lerp(s.Temp0, s.Temp1, MathF.Pow(tA, 1.45f)));
            float tempB = s.RibbonId != 0 ? MathF.Max(0f, Mathf.Lerp(s.Temp0, s.Temp1, MathF.Pow(tB, 1.45f))) : tempA;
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
        // Primary fireball -> rising billowing soot capsule (3.5s)
        SpawnEmitter(
            EmitterFireball,
            startPos: pos + new Vector3(0f, 0.4f, 0f),
            endPos: pos + new Vector3(NextSigned() * 0.4f, 2.2f * scale, NextSigned() * 0.4f),
            velStart: new Vector3(NextSigned() * 0.6f, 1.4f, NextSigned() * 0.6f),
            velEnd: new Vector3(NextSigned() * 0.9f, 3.8f * scale, NextSigned() * 0.9f),
            radiusA0: 1.8f * scale,
            radiusA1: 5.2f * scale,
            radiusB0: 2.2f * scale,
            radiusB1: 6.4f * scale,
            density0: 2.35f,
            density1: 0.80f,
            temp0: 1.95f,
            temp1: 0.10f,
            tint0: new Color(0.10f, 0.08f, 0.07f),
            tint1: new Color(0.05f, 0.048f, 0.048f),
            lifetime: 3.4f,
            flowSpeed: 0.85f,
            softness: 0.42f,
            drag: 0.95f,
            buoyancy: 0.90f,
            priority: 10);

        // Low ground dust skirt pushed outward by blast
        SpawnEmitter(
            EmitterSmoke,
            startPos: pos - new Vector3(1.5f, 0.1f, 0f),
            endPos: pos + new Vector3(1.5f, 0.2f, 0f),
            velStart: Vector3.Up * 0.5f,
            velEnd: Vector3.Up * 1.1f,
            radiusA0: 2.4f * scale,
            radiusA1: 6.8f * scale,
            radiusB0: 2.4f * scale,
            radiusB1: 6.8f * scale,
            density0: 0.80f,
            density1: 0.10f,
            temp0: 0.30f,
            temp1: 0f,
            tint0: gLin * 0.85f,
            tint1: gLin * 0.50f,
            lifetime: 2.2f,
            flowSpeed: 0.65f,
            softness: 0.48f,
            drag: 1.4f,
            buoyancy: 0.25f,
            priority: 9);

        // Expanding radial ShockShell (~90 m/s) + buoyant ThermalUpdraft column
        SpawnFlowImpulse(
            FlowShockShell,
            pos,
            Vector3.Up,
            radius0: 1.6f * scale,
            radius1: 24.0f * scale,
            strength0: 90f,
            strength1: 14f,
            shellThickness: 3.4f,
            shockPressure0: 1.4f,
            shockPressure1: 0.0f,
            lifetime: 0.40f,
            priority: 10);

        SpawnFlowImpulse(
            FlowThermalUpdraft,
            pos,
            Vector3.Up,
            radius0: 5.5f * scale,
            radius1: 8.5f * scale,
            strength0: 13.5f,
            strength1: 3.5f,
            shellThickness: 0f,
            shockPressure0: 0f,
            shockPressure1: 0f,
            lifetime: 3.2f,
            priority: 9);

        SpawnVortexRing(
            center0: pos + new Vector3(0f, 0.8f, 0f),
            axis: Vector3.Up,
            majorRadius0: 2.0f * scale,
            radialVel: 4.2f,
            driftVel: 2.4f,
            gamma: 42f * scale,
            coreEpsilon: 1.6f * scale,
            decayRate: 0.55f,
            lifetime: 3.6f,
            priority: 10);
    }

    public void EmitExplosiveHit(Vector3 pos, Vector3 normal, Color groundTint, WeaponVisualClass wClass, bool isRecoilless, bool isAirburst)
    {
        bool isPlasma = wClass == WeaponVisualClass.PlasmaPpc;
        bool isSwarm = wClass == WeaponVisualClass.SwarmSmart;
        bool isThermal = wClass == WeaponVisualClass.ThermalBeam;
        float scale = isRecoilless || wClass == WeaponVisualClass.RocketSalvo
            ? 1.35f
            : (isAirburst ? 1.15f : (isThermal ? 0.58f : 0.90f));

        uint type = (isPlasma || isSwarm || isThermal) ? EmitterPlasmaBurst : EmitterFireball;
        Color gLin = groundTint.SrgbToLinear();
        Color tint0 = isPlasma
            ? new Color(0.10f, 0.52f, 0.72f)
            : isSwarm
                ? new Color(0.24f, 0.62f, 0.14f)
                : isThermal
                    ? new Color(0.12f, 0.22f, 0.28f)
                    : gLin * 0.30f + new Color(0.05f, 0.045f, 0.04f);
        Color tint1 = new(0.05f, 0.048f, 0.045f);

        float temp0 = (isPlasma || isThermal) ? 1.65f : (isAirburst || isRecoilless || wClass == WeaponVisualClass.RocketSalvo ? 2.10f : 1.70f);
        float life = (isRecoilless || wClass == WeaponVisualClass.RocketSalvo) ? 1.55f : (isThermal ? 0.50f : 0.95f);

        SpawnEmitter(
            type,
            startPos: pos + normal * 0.25f,
            endPos: pos + normal * (1.2f * scale) + Vector3.Up * (0.9f * scale),
            velStart: normal * 1.4f,
            velEnd: normal * 2.4f + Vector3.Up * 1.8f,
            radiusA0: 0.9f * scale,
            radiusA1: 2.8f * scale,
            radiusB0: 1.1f * scale,
            radiusB1: 3.4f * scale,
            density0: 1.85f,
            density1: 0.26f,
            temp0: temp0,
            temp1: 0.0f,
            tint0: tint0,
            tint1: tint1,
            lifetime: life,
            flowSpeed: 0.75f,
            softness: 0.42f,
            drag: 1.4f,
            buoyancy: 0.65f,
            priority: isRecoilless ? 8 : 6);

        if (isRecoilless || wClass is WeaponVisualClass.RocketSalvo or WeaponVisualClass.PlasmaPpc or WeaponVisualClass.Explosive)
        {
            SpawnFlowImpulse(
                FlowShockShell,
                pos,
                normal,
                radius0: 0.8f,
                radius1: 11.0f * scale,
                strength0: 54f * scale,
                strength1: 8f,
                shellThickness: 2.4f,
                shockPressure0: 1.05f,
                shockPressure1: 0.0f,
                lifetime: 0.26f,
                priority: 7);
        }

        if (isRecoilless || isAirburst || wClass is WeaponVisualClass.RocketSalvo or WeaponVisualClass.Explosive)
        {
            Vector3 ringAxis = normal.LengthSquared() > 1e-4f ? normal.Normalized() : Vector3.Up;
            SpawnVortexRing(
                center0: pos + ringAxis * 0.35f,
                axis: ringAxis,
                majorRadius0: 1.1f * scale,
                radialVel: 3.2f,
                driftVel: 1.8f,
                gamma: 28f * scale,
                coreEpsilon: 1.0f * scale,
                decayRate: 0.70f,
                lifetime: 2.1f,
                priority: isRecoilless ? 8 : 6);
        }
    }

    public void EmitMuzzleBreechPuff(Vector3 start, Vector3 end, Color groundTint, WeaponVisualClass wClass, bool isRecoilless)
    {
        Vector3 dir = (end - start).LengthSquared() > 1e-4f ? (end - start).Normalized() : Vector3.Forward;
        float scale = isRecoilless ? 1.25f : 0.85f;
        Color gLin = groundTint.SrgbToLinear();
        Color smokeTint = new(
            Mathf.Lerp(0.24f, gLin.R, 0.35f),
            Mathf.Lerp(0.22f, gLin.G, 0.35f),
            Mathf.Lerp(0.20f, gLin.B, 0.35f));

        SpawnEmitter(
            EmitterSmoke,
            startPos: start - dir * 0.25f,
            endPos: start + dir * (2.6f * scale),
            velStart: dir * 2.8f + Vector3.Up * 0.8f,
            velEnd: dir * 4.2f + Vector3.Up * 1.4f,
            radiusA0: 0.78f * scale,
            radiusA1: 1.75f * scale,
            radiusB0: 0.75f * scale,
            radiusB1: 2.15f * scale,
            density0: 1.35f,
            density1: 0.18f,
            temp0: isRecoilless ? 0.65f : 0.35f,
            temp1: 0f,
            tint0: smokeTint,
            tint1: smokeTint * 0.75f,
            lifetime: isRecoilless ? 0.82f : 0.50f,
            flowSpeed: 0.6f,
            softness: 0.44f,
            drag: 2.2f,
            buoyancy: 0.55f,
            priority: 6);

        if (isRecoilless || wClass == WeaponVisualClass.RocketSalvo)
        {
            // Backblast / recoil puff & impulse
            SpawnFlowImpulse(
                FlowShockShell,
                start,
                dir,
                radius0: 0.6f,
                radius1: 6.5f * scale,
                strength0: 28f,
                strength1: 4f,
                shellThickness: 1.8f,
                shockPressure0: 0.55f,
                shockPressure1: 0f,
                lifetime: 0.18f,
                priority: 5);

            SpawnVortexRing(
                center0: start + dir * 0.4f,
                axis: dir,
                majorRadius0: 0.45f * scale,
                radialVel: 1.8f,
                driftVel: 3.2f,
                gamma: 16f,
                coreEpsilon: 0.55f,
                decayRate: 0.85f,
                lifetime: 0.75f,
                priority: 6);
        }
    }

    public void EmitOrdnanceDetonation(Vector3 pos, Color accentCol, float splashRadius)
    {
        float scale = Math.Clamp(splashRadius / 4.2f, 0.75f, 1.85f);
        SpawnEmitter(
            EmitterFireball,
            startPos: pos,
            endPos: pos + Vector3.Up * (1.8f * scale),
            velStart: Vector3.Up * 1.4f,
            velEnd: Vector3.Up * 3.2f,
            radiusA0: 1.2f * scale,
            radiusA1: 3.8f * scale,
            radiusB0: 1.4f * scale,
            radiusB1: 4.5f * scale,
            density0: 2.15f,
            density1: 0.42f,
            temp0: 2.05f,
            temp1: 0.10f,
            tint0: accentCol * 0.32f + new Color(0.07f, 0.06f, 0.055f),
            tint1: new Color(0.055f, 0.05f, 0.048f),
            lifetime: 2.1f,
            flowSpeed: 0.8f,
            softness: 0.40f,
            drag: 1.1f,
            buoyancy: 0.85f,
            priority: 9);

        SpawnFlowImpulse(
            FlowShockShell,
            pos,
            Vector3.Up,
            radius0: 1.0f,
            radius1: Math.Clamp(splashRadius * 3.2f, 9f, 24f),
            strength0: 76f,
            strength1: 12f,
            shellThickness: 2.8f,
            shockPressure0: 1.25f,
            shockPressure1: 0f,
            lifetime: 0.34f,
            priority: 9);

        SpawnFlowImpulse(
            FlowThermalUpdraft,
            pos,
            Vector3.Up,
            radius0: 3.5f * scale,
            radius1: 6.0f * scale,
            strength0: 9.5f,
            strength1: 2.5f,
            shellThickness: 0f,
            shockPressure0: 0f,
            shockPressure1: 0f,
            lifetime: 2.2f,
            priority: 7);

        SpawnVortexRing(
            center0: pos + new Vector3(0f, 0.4f, 0f),
            axis: Vector3.Up,
            majorRadius0: 1.4f * scale,
            radialVel: 3.6f,
            driftVel: 2.0f,
            gamma: 28f * scale,
            coreEpsilon: 1.15f * scale,
            decayRate: 0.65f,
            lifetime: 2.1f,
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
            tint0: isRocket ? new Color(0.64f, 0.58f, 0.52f) : accentCol * 0.65f,
            tint1: new Color(0.32f, 0.30f, 0.28f),
            lifetime: isRocket ? 1.25f : 0.55f,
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

    public void UpdatePodReentryRibbon(int podId, Vector3 podPos, Vector3 podVel, float heatGlow, bool isContender)
    {
        float scale = isContender ? 1.25f : 0.85f;
        float speed = podVel.Length();
        Vector3 upTrail = speed > 1f ? (-podVel / speed) : Vector3.Up;
        // Pin head forward of the heatshield nose with radius > hull radius so plasma/smoke wraps camera-facing flanks up to sceneDepth.
        Vector3 headTip = podPos - upTrail * (0.55f * scale);
        Vector3 driftVel = upTrail * 2.4f;
        AdvancePinnedRibbon(
            ribbonKey: (1UL << 32) | (uint)podId,
            type: EmitterRetroPlume,
            liveHeadPos: headTip,
            travelVel: podVel,
            driftVel: driftVel,
            radius0: 1.92f * scale,
            radius1: 2.65f * scale,
            density0: 0.96f,
            density1: 0.08f,
            temp0: 1.08f + heatGlow * 0.45f,
            temp1: 0.02f,
            tint0: new Color(0.56f, 0.44f, 0.36f),
            tint1: new Color(0.28f, 0.26f, 0.25f),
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
                posB: headTip + upTrail * (4.5f * scale),
                gamma: isContender ? 18f : 12f,
                coreEpsilon: 0.95f * scale,
                axialVel: -8.0f,
                decayRate: 0.55f,
                lifetime: 0.52f,
                priority: isContender ? 7 : 4);
        }
    }

    public void RetirePodReentryRibbon(int podId) =>
        RetireRibbonByKey((1UL << 32) | (uint)podId);

    public void EmitPodReentryPlume(Vector3 podPos, Vector3 podVel, float heatGlow, bool isContender)
    {
        float scale = isContender ? 1.25f : 0.85f;
        float speed = podVel.Length();
        Vector3 upTrail = speed > 1f ? (-podVel / speed) : Vector3.Up;
        // ArenaRenderer emits reentry plumes every 0.085s (~6.5-8.0m spacing at descent speed): match tail overlap so capsules fuse cleanly.
        float trailLen = MathF.Max(4.5f * scale, speed * 0.095f + 0.8f * scale);
        SpawnEmitter(
            EmitterRetroPlume,
            startPos: podPos + upTrail * (0.55f * scale),
            endPos: podPos + upTrail * trailLen,
            velStart: upTrail * 2.5f,
            velEnd: upTrail * 4.0f,
            radiusA0: 0.75f * scale,
            radiusA1: 1.85f * scale,
            radiusB0: 1.15f * scale,
            radiusB1: 2.65f * scale,
            density0: 0.90f,
            density1: 0.08f,
            temp0: 0.72f + heatGlow * 0.45f,
            temp1: 0.04f,
            tint0: new Color(0.55f, 0.42f, 0.34f),
            tint1: new Color(0.28f, 0.26f, 0.25f),
            lifetime: 0.42f,
            flowSpeed: 0.90f,
            softness: 0.42f,
            drag: 1.6f,
            buoyancy: 0.4f,
            priority: isContender ? 7 : 4);

        Vector3 reentryA = podPos + upTrail * 0.8f;
        Vector3 reentryB = podPos + upTrail * (4.5f * scale);
        if (ActiveVortexCount < 44 &&
            !_vortices.HasRecentTubeNear(new System.Numerics.Vector3(reentryA.X, reentryA.Y, reentryA.Z), maxDistance: 3.0f, maxAgeSec: 0.10f))
        {
            SpawnVortexTube(
                posA: reentryA,
                posB: reentryB,
                gamma: isContender ? 18f : 12f,
                coreEpsilon: 0.95f * scale,
                axialVel: -8.0f,
                decayRate: 0.55f,
                lifetime: 0.45f,
                priority: isContender ? 7 : 4);
        }
    }

    public void EmitPodRetroPlume(Vector3 podBasePos, float agl, Color groundTint, bool isContender)
    {
        float scale = isContender ? 1.25f : 0.88f;
        float jetLen = MathF.Min(12f * scale, MathF.Max(3.5f, agl * 0.6f));
        SpawnEmitter(
            EmitterRetroPlume,
            startPos: podBasePos + Vector3.Up * (0.35f * scale),
            endPos: podBasePos - new Vector3(0f, jetLen, 0f),
            velStart: new Vector3(0f, -8f, 0f),
            velEnd: new Vector3(NextSigned() * 2.5f, -4f, NextSigned() * 2.5f),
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

        Vector3 retroEnd = podBasePos - new Vector3(0f, jetLen, 0f);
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
                radiusA0: 1.6f * scale,
                radiusA1: 4.8f * scale * washT + 1.4f,
                radiusB0: 1.6f * scale,
                radiusB1: 4.8f * scale * washT + 1.4f,
                density0: 0.82f * washT,
                density1: 0.08f,
                temp0: 0.10f,
                temp1: 0f,
                tint0: groundTint,
                tint1: groundTint * 0.78f,
                lifetime: 0.72f,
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
            radiusA0: 1.6f * scale,
            radiusA1: 5.5f * scale,
            radiusB0: 1.9f * scale,
            radiusB1: 6.2f * scale,
            density0: 1.85f,
            density1: 0.30f,
            temp0: 1.35f,
            temp1: 0.0f,
            tint0: groundTint * 0.82f,
            tint1: groundTint * 0.55f,
            lifetime: isContender ? 1.85f : 1.15f,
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

    public void EmitBuildingCollapseDust(Vector3 pos, float radiusM, CgaMaterialClass matClass, bool isFullCollapse)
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

        SpawnEmitter(
            EmitterSmoke,
            startPos: pos + new Vector3(NextSigned() * 1.2f, 0.5f, NextSigned() * 1.2f),
            endPos: pos + new Vector3(NextSigned() * 1.6f, 2.4f * scale, NextSigned() * 1.6f),
            velStart: new Vector3(NextSigned() * 1.5f, 1.8f * scale, NextSigned() * 1.5f),
            velEnd: new Vector3(NextSigned() * 2.2f, 3.2f * scale, NextSigned() * 2.2f),
            radiusA0: 1.8f * scale,
            radiusA1: 5.8f * scale,
            radiusB0: 2.2f * scale,
            radiusB1: 6.8f * scale,
            density0: isFullCollapse ? 2.05f : 1.55f,
            density1: 0.18f,
            temp0: isFullCollapse ? 0.35f : 0.15f,
            temp1: 0f,
            tint0: dustTint0,
            tint1: dustTint1,
            lifetime: isFullCollapse ? 3.2f : 2.2f,
            flowSpeed: 0.75f,
            softness: 0.48f,
            drag: 1.25f,
            buoyancy: 0.45f,
            priority: isFullCollapse ? 9 : 7);

        SpawnFlowImpulse(
            FlowShockShell,
            pos + Vector3.Up * 0.6f,
            Vector3.Up,
            radius0: 1.4f,
            radius1: Math.Clamp(radiusM * 3.0f, 10f, 26f),
            strength0: 58f * scale,
            strength1: 10f,
            shellThickness: 2.8f,
            shockPressure0: 1.05f,
            shockPressure1: 0f,
            lifetime: 0.32f,
            priority: 8);
    }

    public void EmitThermalVentPlume(Vector3 pos, float thermalRatio)
    {
        if (ActiveEmitterCount >= 112)
        {
            return;
        }
        float heatT = Math.Clamp((thermalRatio - 0.85f) / 0.25f, 0f, 1f);
        SpawnEmitter(
            EmitterSmoke,
            startPos: pos,
            endPos: pos + new Vector3(0f, 1.4f, 0f),
            velStart: new Vector3(NextSigned() * 0.6f, 2.2f, NextSigned() * 0.6f),
            velEnd: new Vector3(NextSigned() * 0.8f, 3.0f, NextSigned() * 0.8f),
            radiusA0: 0.85f,
            radiusA1: 1.55f + heatT * 0.4f,
            radiusB0: 0.95f,
            radiusB1: 1.75f + heatT * 0.5f,
            density0: 0.62f,
            density1: 0.06f,
            temp0: 0.25f + heatT * 0.45f,
            temp1: 0f,
            tint0: new Color(0.82f, 0.72f - heatT * 0.22f, 0.62f - heatT * 0.35f),
            tint1: new Color(0.45f, 0.42f, 0.40f),
            lifetime: 0.65f,
            flowSpeed: 0.6f,
            softness: 0.45f,
            drag: 1.5f,
            buoyancy: 0.75f,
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
