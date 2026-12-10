using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RustToDust.Client;

/// <summary>
/// std430-aligned 64-byte analytical Mixwell vortex brush uploaded to GPU SSBO (<c>u_vortices</c>).
/// Supports Regularized Vortex Rings (<c>TypeBits = 0u</c>) and Helical Line / Wake Vortices (<c>TypeBits = 1u</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuVortexBrush
{
    public float PosAX, PosAY, PosAZ, BoundRadius;
    public float EndOrAxisX, EndOrAxisY, EndOrAxisZ, RingMajorR;
    public float Gamma, CoreEpsilon, TauInt, AxialOrRadialVel;
    public uint TypeBits;
    public float Reserve, AgeNorm, Weight;
}

/// <summary>
/// Pure-.NET CPU authority managing up to <see cref="MaxVortexBrushes"/> analytical Mixwell
/// Reverse-Drift Function (RDF) brushes with priority+age eviction and deterministic <c>tauInt</c> decay.
/// Kept Godot-free so xUnit headless tests and the Godot client share the exact packing &amp; lifetime code.
/// </summary>
public sealed class VortexBrushPool
{
    public const int MaxVortexBrushes = 48;
    public const int VortexStrideBytes = 64;

    public const uint TypeRing = 0u;
    public const uint TypeTube = 1u;

    private struct VortexSlot
    {
        public bool Active;
        public uint Type;
        public int Priority;
        public Vector3 PosA;
        public Vector3 EndOrAxis;
        public float RingR0;
        public float RadialVel;
        public float DriftVel;
        public float AxialVel;
        public float Gamma;
        public float CoreEpsilon;
        public float DecayRate;
        public float BoundRadius;
        public float Weight;
        public float Age;
        public float Lifetime;
    }

    private readonly VortexSlot[] _slots = new VortexSlot[MaxVortexBrushes];
    private readonly object _sync = new();
    private readonly byte[] _packedBytes = new byte[MaxVortexBrushes * VortexStrideBytes];
    private int _packedCount;

    public int ActiveCount { get; private set; }

    public void ClearAll()
    {
        Array.Clear(_slots, 0, _slots.Length);
        ActiveCount = 0;
        lock (_sync)
        {
            _packedCount = 0;
            Array.Clear(_packedBytes, 0, _packedBytes.Length);
        }
    }

    public bool SpawnRing(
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
        int priority = 5)
    {
        if (!IsFinite(center0) || !IsFinite(axis))
        {
            return false;
        }
        int slot = FindOrEvictSlot(priority);
        if (slot < 0)
        {
            return false;
        }

        Vector3 unitAxis = axis.LengthSquared() > 1e-6f ? Vector3.Normalize(axis) : Vector3.UnitY;
        float r0 = MathF.Max(0.15f, float.IsFinite(majorRadius0) ? majorRadius0 : 1.0f);
        float eps = MathF.Max(0.15f, float.IsFinite(coreEpsilon) ? coreEpsilon : 0.75f);
        float life = MathF.Max(0.05f, float.IsFinite(lifetime) ? lifetime : 1.0f);
        float vRad = float.IsFinite(radialVel) ? radialVel : 0f;
        float dec = MathF.Max(0f, float.IsFinite(decayRate) ? decayRate : 0f);
        float minBound = r0 + MathF.Max(3.5f, eps * 3.0f);
        float bRad = float.IsFinite(boundRadius) && boundRadius > minBound ? boundRadius : minBound;

        _slots[slot] = new VortexSlot
        {
            Active = true,
            Type = TypeRing,
            Priority = priority,
            PosA = center0,
            EndOrAxis = unitAxis,
            RingR0 = r0,
            RadialVel = vRad,
            DriftVel = float.IsFinite(driftVel) ? driftVel : 0f,
            AxialVel = 0f,
            Gamma = float.IsFinite(gamma) ? gamma : 0f,
            CoreEpsilon = eps,
            DecayRate = dec,
            BoundRadius = bRad,
            Weight = Math.Clamp(float.IsFinite(weight) ? weight : 1f, 0f, 2f),
            Age = 0f,
            Lifetime = life
        };
        ActiveCount = CountActive();
        PackCurrentSnapshot();
        return true;
    }

    public bool SpawnTube(
        Vector3 posA,
        Vector3 posB,
        float gamma,
        float coreEpsilon,
        float axialVel,
        float decayRate,
        float lifetime,
        float boundRadius = 0f,
        float weight = 1f,
        int priority = 4)
    {
        if (!IsFinite(posA) || !IsFinite(posB))
        {
            return false;
        }
        Vector3 ab = posB - posA;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-4f)
        {
            return false;
        }

        int slot = FindOrEvictSlot(priority);
        if (slot < 0)
        {
            return false;
        }

        float segLen = MathF.Sqrt(lenSq);
        float eps = MathF.Max(0.15f, float.IsFinite(coreEpsilon) ? coreEpsilon : 0.75f);
        float life = MathF.Max(0.05f, float.IsFinite(lifetime) ? lifetime : 0.75f);
        float minBound = 0.5f * segLen + MathF.Max(2.5f, eps * 3.0f);
        float bRad = float.IsFinite(boundRadius) && boundRadius > minBound ? boundRadius : minBound;

        _slots[slot] = new VortexSlot
        {
            Active = true,
            Type = TypeTube,
            Priority = priority,
            PosA = posA,
            EndOrAxis = posB,
            RingR0 = 0f,
            RadialVel = 0f,
            DriftVel = 0f,
            AxialVel = float.IsFinite(axialVel) ? axialVel : 0f,
            Gamma = float.IsFinite(gamma) ? gamma : 0f,
            CoreEpsilon = eps,
            DecayRate = MathF.Max(0f, float.IsFinite(decayRate) ? decayRate : 0f),
            BoundRadius = bRad,
            Weight = Math.Clamp(float.IsFinite(weight) ? weight : 1f, 0f, 2f),
            Age = 0f,
            Lifetime = life
        };
        ActiveCount = CountActive();
        PackCurrentSnapshot();
        return true;
    }

    public bool HasRecentTubeNear(Vector3 posA, float maxDistance, float maxAgeSec)
    {
        float maxDistSq = maxDistance * maxDistance;
        for (int i = 0; i < MaxVortexBrushes; i++)
        {
            ref readonly VortexSlot s = ref _slots[i];
            if (!s.Active || s.Type != TypeTube || s.Age > maxAgeSec)
            {
                continue;
            }
            if (Vector3.DistanceSquared(s.PosA, posA) <= maxDistSq)
            {
                return true;
            }
        }
        return false;
    }

    public void Step(float dt)
    {
        float stepDt = float.IsFinite(dt) && dt > 0f ? Math.Clamp(dt, 0f, 0.05f) : 0f;
        for (int i = 0; i < MaxVortexBrushes; i++)
        {
            ref VortexSlot s = ref _slots[i];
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
                }
            }
        }
        ActiveCount = CountActive();
        PackCurrentSnapshot();
    }

    public int CopySnapshot(byte[] dstBytes)
    {
        ArgumentNullException.ThrowIfNull(dstBytes);
        lock (_sync)
        {
            int count = _packedCount;
            if (count > 0)
            {
                int bytes = count * VortexStrideBytes;
                if (dstBytes.Length < bytes)
                {
                    throw new ArgumentException($"Destination buffer too small ({dstBytes.Length} < {bytes}).", nameof(dstBytes));
                }
                Buffer.BlockCopy(_packedBytes, 0, dstBytes, 0, bytes);
            }
            return count;
        }
    }

    public int CopyBrushes(Span<GpuVortexBrush> dst)
    {
        lock (_sync)
        {
            int count = _packedCount;
            if (count > 0)
            {
                var src = MemoryMarshal.Cast<byte, GpuVortexBrush>(_packedBytes.AsSpan(0, count * VortexStrideBytes));
                src.CopyTo(dst);
            }
            return count;
        }
    }

    private void PackCurrentSnapshot()
    {
        Span<int> order = stackalloc int[MaxVortexBrushes];
        int orderCount = 0;
        for (int i = 0; i < MaxVortexBrushes; i++)
        {
            ref readonly VortexSlot s = ref _slots[i];
            if (!s.Active)
            {
                continue;
            }

            float ageNorm = Math.Clamp(s.Age / MathF.Max(0.01f, s.Lifetime), 0f, 1f);
            float w = s.Weight;
            if (ageNorm > 0.75f)
            {
                w *= 1f - (ageNorm - 0.75f) / 0.25f;
            }
            if (w <= 0.002f)
            {
                continue;
            }

            int ins = orderCount;
            while (ins > 0)
            {
                int prevIdx = order[ins - 1];
                ref readonly VortexSlot prev = ref _slots[prevIdx];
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
            orderCount++;
        }

        Span<GpuVortexBrush> gpu = stackalloc GpuVortexBrush[MaxVortexBrushes];
        int count = 0;
        for (int k = 0; k < orderCount; k++)
        {
            ref readonly VortexSlot s = ref _slots[order[k]];

            float ageNorm = Math.Clamp(s.Age / MathF.Max(0.01f, s.Lifetime), 0f, 1f);
            float w = s.Weight;
            if (ageNorm > 0.75f)
            {
                w *= 1f - (ageNorm - 0.75f) / 0.25f;
            }

            float tau = s.Age;
            float tauInt = s.DecayRate >= 1e-4f
                ? (1f - MathF.Exp(-s.DecayRate * tau)) / s.DecayRate
                : tau;

            if (s.Type == TypeRing)
            {
                Vector3 center = s.PosA + s.EndOrAxis * (s.DriftVel * tauInt);
                float majorR = MathF.Max(0.10f, s.RingR0 + s.RadialVel * tauInt);
                float boundR = MathF.Max(s.BoundRadius, majorR + MathF.Max(3.5f, s.CoreEpsilon * 3.0f));
                gpu[count++] = new GpuVortexBrush
                {
                    PosAX = center.X,
                    PosAY = center.Y,
                    PosAZ = center.Z,
                    BoundRadius = boundR,
                    EndOrAxisX = s.EndOrAxis.X,
                    EndOrAxisY = s.EndOrAxis.Y,
                    EndOrAxisZ = s.EndOrAxis.Z,
                    RingMajorR = majorR,
                    Gamma = s.Gamma,
                    CoreEpsilon = s.CoreEpsilon,
                    TauInt = tauInt,
                    AxialOrRadialVel = s.RadialVel,
                    TypeBits = TypeRing,
                    Reserve = 0f,
                    AgeNorm = ageNorm,
                    Weight = w
                };
            }
            else
            {
                gpu[count++] = new GpuVortexBrush
                {
                    PosAX = s.PosA.X,
                    PosAY = s.PosA.Y,
                    PosAZ = s.PosA.Z,
                    BoundRadius = s.BoundRadius,
                    EndOrAxisX = s.EndOrAxis.X,
                    EndOrAxisY = s.EndOrAxis.Y,
                    EndOrAxisZ = s.EndOrAxis.Z,
                    RingMajorR = 0f,
                    Gamma = s.Gamma,
                    CoreEpsilon = s.CoreEpsilon,
                    TauInt = tauInt,
                    AxialOrRadialVel = s.AxialVel,
                    TypeBits = TypeTube,
                    Reserve = 0f,
                    AgeNorm = ageNorm,
                    Weight = w
                };
            }
        }

        lock (_sync)
        {
            _packedCount = count;
            if (count > 0)
            {
                MemoryMarshal.AsBytes(gpu.Slice(0, count)).CopyTo(_packedBytes);
            }
        }
    }

    private int FindOrEvictSlot(int priority)
    {
        int victimIdx = -1;
        int lowestPri = int.MaxValue;
        float bestNormAge = -1f;
        for (int i = 0; i < MaxVortexBrushes; i++)
        {
            if (!_slots[i].Active)
            {
                return i;
            }
            float normAge = _slots[i].Age / MathF.Max(0.01f, _slots[i].Lifetime);
            if (_slots[i].Priority < lowestPri ||
                (_slots[i].Priority == lowestPri && normAge > bestNormAge))
            {
                lowestPri = _slots[i].Priority;
                bestNormAge = normAge;
                victimIdx = i;
            }
        }
        if (victimIdx < 0 || lowestPri > priority)
        {
            return -1;
        }
        if (lowestPri == priority && bestNormAge < 0.35f)
        {
            return -1;
        }
        return victimIdx;
    }

    private int CountActive()
    {
        int count = 0;
        for (int i = 0; i < MaxVortexBrushes; i++)
        {
            if (_slots[i].Active) count++;
        }
        return count;
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
