using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum OutpostPieceKind
    {
        CommsBunker,
        BlastWall,
        HescoBastion,
        SolarGeneratorShed,
        SupplyContainer,
        RadarMast,
        VehicleBarricade
    }

    public readonly record struct DesertOutpostSpec(
        int Index,
        float CenterX,
        float CenterZ,
        float PadRadius,
        float RotationRad);

    public readonly record struct DesertOutpostPiece(
        int OutpostIndex,
        OutpostPieceKind Kind,
        float X,
        float Y,
        float Z,
        float HalfX,
        float HalfY,
        float HalfZ,
        float RotationRad,
        int VariantSeed,
        bool EmitsCoverBox);

    /// <summary>
    /// Single deterministic authority for Desert Recon Outpost compounds: owns both
    /// tactical architecture descriptors and exact physics <see cref="ArenaBoxSpec"/>
    /// cover boxes seated on cohesive compound-wide hardpan pads.
    /// </summary>
    public static class DesertOutpostLayout
    {
        public const float DefaultPadRadius = 74f;
        public const float DefaultPadHeightDelta = 0.35f;

        private readonly record struct PieceTemplate(
            OutpostPieceKind Kind,
            float LocalX,
            float LocalZ,
            float HalfX,
            float HalfY,
            float HalfZ,
            bool EmitsCoverBox);

        public static (
            IReadOnlyList<DesertOutpostSpec> Outposts,
            IReadOnlyList<DesertOutpostPiece> Pieces,
            IReadOnlyList<ArenaBoxSpec> RawCoverBoxes) BuildOutposts()
        {
            ReadOnlySpan<(float Cx, float Cz, int QuarterTurns)> compoundSpecs = stackalloc (float, float, int)[]
            {
                ( 148f,   56f, 0), // Outpost 0: r ~ 158m inner-east recon command (axis-aligned for deterministic LoS tests)
                (-192f, -144f, 1), // Outpost 1: r ~ 240m inner-northwest gate outpost
                ( 295f, -210f, 2), // Outpost 2: r ~ 362m northeast saddle outpost
                (-365f,  230f, 1), // Outpost 3: r ~ 431m southwest rockfold relay
                ( 125f,  660f, 2), // Outpost 4: r ~ 672m south arroyo crossing fort
                (-745f, -185f, 0), // Outpost 5: r ~ 768m west flank monolith outpost
                ( 720f,  465f, 3), // Outpost 6: r ~ 857m southeast ridge bunker
                (-490f,  795f, 1), // Outpost 7: r ~ 934m south-southwest rim bastion
                ( 585f, -825f, 2), // Outpost 8: r ~ 1011m northeast outer watchpost
            };

            // Perimeter walls leave >= 22m N/S and >= 16m E/W vehicle entry lanes.
            // Piece 0 (CommsBunker, HalfY=2.8f) at Outpost 0 becomes ArenaCoverBoxes[0].
            ReadOnlySpan<PieceTemplate> templates = stackalloc PieceTemplate[]
            {
                new(OutpostPieceKind.CommsBunker,         0.0f,   0.0f, 5.6f, 2.80f, 2.40f, true),
                new(OutpostPieceKind.BlastWall,         -18.5f, -23.5f, 7.2f, 2.10f, 1.35f, true),
                new(OutpostPieceKind.BlastWall,          18.5f, -23.5f, 7.2f, 2.10f, 1.35f, true),
                new(OutpostPieceKind.BlastWall,         -18.5f,  23.5f, 7.2f, 2.10f, 1.35f, true),
                new(OutpostPieceKind.BlastWall,          18.5f,  23.5f, 7.2f, 2.10f, 1.35f, true),
                new(OutpostPieceKind.HescoBastion,      -25.5f,  10.5f, 1.6f, 1.55f, 6.20f, true),
                new(OutpostPieceKind.SolarGeneratorShed, 16.0f,  12.5f, 3.8f, 1.85f, 2.80f, true),
                new(OutpostPieceKind.SupplyContainer,   -16.5f, -12.0f, 4.2f, 1.65f, 1.75f, true),
                new(OutpostPieceKind.VehicleBarricade,  -12.5f,  14.5f, 2.8f, 0.95f, 1.15f, true),
                new(OutpostPieceKind.RadarMast,           2.4f,   0.2f, 0.7f, 3.20f, 0.70f, false),
            };

            var outposts = new List<DesertOutpostSpec>(compoundSpecs.Length);
            var pieces = new List<DesertOutpostPiece>(compoundSpecs.Length * templates.Length);
            var coverBoxes = new List<ArenaBoxSpec>(compoundSpecs.Length * (templates.Length - 1));

            for (int c = 0; c < compoundSpecs.Length; c++)
            {
                var (cx, cz, qTurns) = compoundSpecs[c];
                int normTurns = ((qTurns % 4) + 4) % 4;
                float rotRad = normTurns * (MathF.PI * 0.5f);
                outposts.Add(new DesertOutpostSpec(c, cx, cz, DefaultPadRadius, rotRad));

                bool swapAxes = (normTurns & 1) != 0;
                for (int k = 0; k < templates.Length; k++)
                {
                    var tpl = templates[k];
                    RotateQuarterTurns(tpl.LocalX, tpl.LocalZ, normTurns, out float rx, out float rz);
                    float wx = cx + rx;
                    float wz = cz + rz;
                    float hx = swapAxes ? tpl.HalfZ : tpl.HalfX;
                    float hz = swapAxes ? tpl.HalfX : tpl.HalfZ;

                    var piece = new DesertOutpostPiece(
                        OutpostIndex: c,
                        Kind: tpl.Kind,
                        X: wx,
                        Y: tpl.HalfY,
                        Z: wz,
                        HalfX: hx,
                        HalfY: tpl.HalfY,
                        HalfZ: hz,
                        RotationRad: rotRad,
                        VariantSeed: c * 31 + k,
                        EmitsCoverBox: tpl.EmitsCoverBox);
                    pieces.Add(piece);

                    if (tpl.EmitsCoverBox)
                    {
                        coverBoxes.Add(new ArenaBoxSpec(wx, tpl.HalfY, wz, hx, tpl.HalfY, hz, IsBoundary: false));
                    }
                }
            }

            return (outposts, pieces, coverBoxes);
        }

        public static IReadOnlyList<DesertOutpostPiece> SeatPiecesOnTerrain(
            IReadOnlyList<DesertOutpostPiece> rawPieces,
            TerrainField terrain,
            IReadOnlyList<ArenaBoxSpec> seatedCoverBoxes)
        {
            var seated = new DesertOutpostPiece[rawPieces.Count];
            var bunkerTopByOutpost = new Dictionary<int, float>();

            int coverIdx = 0;
            for (int i = 0; i < rawPieces.Count; i++)
            {
                var p = rawPieces[i];
                if (p.EmitsCoverBox)
                {
                    var box = seatedCoverBoxes[coverIdx++];
                    seated[i] = p with { Y = box.Y };
                    if (p.Kind == OutpostPieceKind.CommsBunker)
                    {
                        bunkerTopByOutpost[p.OutpostIndex] = box.Y + box.HalfY;
                    }
                }
                else
                {
                    seated[i] = p;
                }
            }

            for (int i = 0; i < seated.Length; i++)
            {
                var p = seated[i];
                if (!p.EmitsCoverBox)
                {
                    float baseY = bunkerTopByOutpost.TryGetValue(p.OutpostIndex, out float topY)
                        ? topY
                        : terrain.SampleHeight(p.X, p.Z);
                    seated[i] = p with { Y = baseY + p.HalfY };
                }
            }

            return seated;
        }

        private static void RotateQuarterTurns(float x, float z, int turns, out float rx, out float rz)
        {
            switch (turns)
            {
                case 1:
                    rx = -z;
                    rz = x;
                    break;
                case 2:
                    rx = -x;
                    rz = -z;
                    break;
                case 3:
                    rx = z;
                    rz = -x;
                    break;
                default:
                    rx = x;
                    rz = z;
                    break;
            }
        }
    }
}
