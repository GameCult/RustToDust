using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RustToDust.Core
{
    public sealed record SionCrossingRamp(
        float X,
        float Z,
        float YawRad,
        float HalfLen,
        float HalfWidth,
        string Kind,
        string Reason);

    public sealed record SionRoadBuildingOverlapRecord(
        int BuildingId,
        float X,
        float Z,
        int AreaSqM,
        bool SeversRoad,
        bool Bypassed);

    public sealed record SionRejectedCrossing(
        float X,
        float Z,
        float YawRad,
        float HalfLen,
        float HalfWidth,
        string Kind,
        string Reason,
        string RejectReason);

    public sealed record SionCrossingDocument(
        int Version,
        string GeneratorHash,
        IReadOnlyList<SionCrossingRamp> Ramps,
        IReadOnlyList<SionRoadBuildingOverlapRecord> RoadBuildingOverlaps,
        IReadOnlyList<SionRejectedCrossing> Rejected);

    public sealed class SionCrossingCatalog
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static readonly SionCrossingCatalog Empty = new(
            version: 1,
            generatorHash: string.Empty,
            ramps: Array.Empty<SionCrossingRamp>(),
            roadBuildingOverlaps: Array.Empty<SionRoadBuildingOverlapRecord>(),
            rejected: Array.Empty<SionRejectedCrossing>(),
            brushes: Array.Empty<TerrainBrush>(),
            assetHash: string.Empty);

        private readonly TerrainBrush[] _brushes;

        private SionCrossingCatalog(
            int version,
            string generatorHash,
            IReadOnlyList<SionCrossingRamp> ramps,
            IReadOnlyList<SionRoadBuildingOverlapRecord> roadBuildingOverlaps,
            IReadOnlyList<SionRejectedCrossing> rejected,
            TerrainBrush[] brushes,
            string assetHash)
        {
            Version = version;
            GeneratorHash = generatorHash;
            Ramps = ramps;
            RoadBuildingOverlaps = roadBuildingOverlaps;
            Rejected = rejected;
            _brushes = brushes;
            AssetHash = assetHash;
        }

        public int Version { get; }
        public string GeneratorHash { get; }
        public IReadOnlyList<SionCrossingRamp> Ramps { get; }
        public IReadOnlyList<SionRoadBuildingOverlapRecord> RoadBuildingOverlaps { get; }
        public IReadOnlyList<SionRejectedCrossing> Rejected { get; }
        public IReadOnlyList<TerrainBrush> Brushes => _brushes;
        public int Count => _brushes.Length;
        public string AssetHash { get; }

        public static SionCrossingCatalog LoadJson(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionCrossingCatalog ParseBytes(byte[] raw, string sourceName = "crossings_sion.json")
        {
            var doc = JsonSerializer.Deserialize<SionCrossingDocument>(raw, JsonOptions)
                ?? throw new InvalidDataException($"Invalid crossings JSON in '{sourceName}'.");

            if (doc.Version != 1)
            {
                throw new InvalidDataException($"Unsupported crossings version {doc.Version} in '{sourceName}'.");
            }

            var ramps = doc.Ramps ?? Array.Empty<SionCrossingRamp>();
            var overlaps = doc.RoadBuildingOverlaps ?? Array.Empty<SionRoadBuildingOverlapRecord>();
            var rejected = doc.Rejected ?? Array.Empty<SionRejectedCrossing>();
            var brushes = BuildBrushes(ramps);
            byte[] normalized = NormalizeLineEndingsLf(raw);
            string assetHash = Convert.ToHexString(SHA256.HashData(normalized)).Substring(0, 16).ToLowerInvariant();
            return new SionCrossingCatalog(
                doc.Version,
                doc.GeneratorHash ?? string.Empty,
                ramps,
                overlaps,
                rejected,
                brushes,
                assetHash);
        }

        private static byte[] NormalizeLineEndingsLf(byte[] raw)
        {
            int crCount = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == (byte)'\r')
                {
                    crCount++;
                }
            }
            if (crCount == 0)
            {
                return raw;
            }
            byte[] normalized = new byte[raw.Length - crCount];
            int dst = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                byte b = raw[i];
                if (b != (byte)'\r')
                {
                    normalized[dst++] = b;
                }
            }
            return normalized;
        }

        public static SionCrossingCatalog FromDocument(SionCrossingDocument doc)
        {
            ArgumentNullException.ThrowIfNull(doc);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, JsonOptions) + "\n");
            return ParseBytes(bytes, "in-memory");
        }

        public static TerrainBrush ToTerrainBrush(SionCrossingRamp ramp)
        {
            bool isRoad = ramp.Kind is "road-grade" or "road-bypass";
            float r = isRoad ? 0.38f : 0.50f;
            float g = isRoad ? 0.39f : 0.47f;
            float b = isRoad ? 0.42f : 0.42f;
            return new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Ramp,
                X: ramp.X,
                Z: ramp.Z,
                RotationRad: ramp.YawRad,
                RadiusX: ramp.HalfLen,
                RadiusZ: ramp.HalfWidth,
                HeightDelta: 0f,
                Roughness: 0.90f,
                Metallic: 1.0f,
                AlbedoR: r,
                AlbedoG: g,
                AlbedoB: b,
                Dynamic: false);
        }

        private static TerrainBrush[] BuildBrushes(IReadOnlyList<SionCrossingRamp> ramps)
        {
            if (ramps.Count == 0)
            {
                return Array.Empty<TerrainBrush>();
            }
            var brushes = new TerrainBrush[ramps.Count];
            for (int i = 0; i < ramps.Count; i++)
            {
                brushes[i] = ToTerrainBrush(ramps[i]);
            }
            return brushes;
        }
    }
}
