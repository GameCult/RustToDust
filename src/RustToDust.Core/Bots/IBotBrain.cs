using System;
using System.Diagnostics;
using System.Numerics;

namespace RustToDust.Core.Bots
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class BotMetadataAttribute : Attribute
    {
        public bool IsCalibration { get; init; }
        public string Architecture { get; init; } = string.Empty;
        public string Strategy { get; init; } = string.Empty;
        public bool IsFrozenAnchor { get; init; }
    }

    public readonly record struct BotSlotTelemetry(
        long TotalDecisionStopwatchTicks,
        int DecisionCalls,
        double MaxDecisionMs)
    {
        public double TotalCpuMs => TotalDecisionStopwatchTicks * (1000.0 / Stopwatch.Frequency);
        public double AvgCpuMsPerTick => DecisionCalls > 0 ? TotalCpuMs / DecisionCalls : 0.0;
    }

    public interface IBotWorldQuery
    {
        float MaxSensorRangeMeters { get; }
        float SampleTerrainHeight(float x, float z);
        (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z);
        bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz);
        bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance);
        bool IsPointBlocked(float x, float z, float padding = 0f);
    }

    public interface IBotBrain
    {
        string Id { get; }
        void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind);
        BotDecision Decide(in BotObservation obs);
    }
}
