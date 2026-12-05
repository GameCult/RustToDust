using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using GameCult.Mesh;
using MessagePack;
using RustToDust.Core;

namespace RustToDust.Net
{
    public enum LatestPacketKind : byte
    {
        CorePvs = 1,
        SpectatorOrbitHalf = 2,
        RadarContacts = 3,
        ClientInput = 16
    }

    public readonly record struct ClientInputPacket(
        uint MatchGeneration,
        uint InputSeq,
        uint ClientSendMs,
        PlayerInput Input);

    public struct NetContenderState
    {
        public byte SlotId;
        public bool Alive;
        public bool IsHuman;
        public bool Fire;
        public bool Brake;
        public bool Snap;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public float AimYaw;
        public float AimPitchDeg;
        public float Throttle;
        public float Steer;
        public float CoreHpRatio;
        public float MaxThermalRatio;
    }

    public struct NetSpectatorState
    {
        public byte Id;
        public bool Alive;
        public SpectatorStance Stance;
        public bool Snap;
        public sbyte TargetContenderId;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
    }

    public struct NetWalkerEntry
    {
        public bool IsContender;
        public byte EntityId;
        public WalkerVisualSnapshot Snapshot;
    }

    public struct NetRadarContact
    {
        public byte EntityId;
        public bool Visible;
        public bool FaintHorizon;
        public bool HasEverBeenSeen;
        public float LastSeenAge;
        public float LastSeenX;
        public float LastSeenZ;
    }

    public sealed class DecodedCorePvsSnapshot
    {
        public uint MatchGeneration;
        public uint SnapshotSeq;
        public uint SimTick;
        public float SimTime;
        public uint AckedInputSeq;
        public uint EchoSendMs;
        public float SafeRadius;
        public MatchPhase Phase;
        public int? WinnerContenderId;
        public byte DetectedByCount;
        public int InArcWeapons;
        public int OutOfArcWeapons;
        public int DisabledWeapons;
        public bool AllWeaponsOutOfArc;
        public ushort ContenderPvsMask;

        public bool LocalAlive;
        public Vector3 LocalPos;
        public Quaternion LocalRot;
        public Vector3 LocalVel;
        public Vector3 LocalAngVel;
        public float LocalCoreHp;
        public float LocalMaxThermalRatio;
        public byte[] LocalCellTempsQuantized = Array.Empty<byte>();
        public float[] LocalMountedTemps = Array.Empty<float>();
        public float[] LocalMountedCooldowns = Array.Empty<float>();

        public List<NetContenderState> Contenders = new();
        public List<NetWalkerEntry> Walkers = new();
        public List<NetSpectatorState> CombatSpectators = new();
    }

    public sealed class DecodedSpectatorOrbitSnapshot
    {
        public uint MatchGeneration;
        public uint SnapshotSeq;
        public byte HalfIndex;
        public List<NetSpectatorState> Spectators = new();
    }

    public sealed class DecodedRadarContactsSnapshot
    {
        public uint MatchGeneration;
        public uint SnapshotSeq;
        public List<NetRadarContact> Contenders = new();
        public List<NetRadarContact> Spectators = new();
    }

    public static class SnapshotCodec
    {
        public const int MaxLatestDatagramBytes = 1152;
        public const string ChannelLatest = "latest";
        public const string ChannelSchema = "schema";
        public const string SchemaLatestId = "rtd.snap";
        public const string SchemaInputId = "rtd.in";
        public const string SchemaEventsId = "rtd.evt";
        public const string BodyMatchId = "m";

        // CultMeshRealtimeWireProtocol fixed header (37) + "latest" (6) + "rtd.snap" (8) + "m" (1) = 52 bytes
        public const int CultMeshLatestOverheadBytes = 52;
        public const int MaxLatestPayloadBytes = MaxLatestDatagramBytes - CultMeshLatestOverheadBytes; // 1100 bytes

        public static byte[] WrapLatest(ReadOnlySpan<byte> payload, long producerEpoch, long sequence, string schemaId = SchemaLatestId)
        {
            var frame = new CultMeshRealtimeFrame
            {
                ChannelId = ChannelLatest,
                SchemaId = schemaId,
                BodyId = BodyMatchId,
                ProducerEpoch = producerEpoch,
                Sequence = sequence,
                Delivery = CultMeshRealtimeDelivery.LatestOnly,
                Payload = payload.ToArray()
            };
            byte[] encoded = CultMeshRealtimeWireProtocol.EncodeFrame(frame);
            if (encoded.Length > MaxLatestDatagramBytes)
            {
                throw new InvalidOperationException(
                    $"Latest packet exceeded {MaxLatestDatagramBytes}B MTU cap ({encoded.Length}B).");
            }
            return encoded;
        }

        public static byte[] WrapSchema(ReadOnlySpan<byte> payload, long producerEpoch, long sequence, string schemaId = SchemaEventsId)
        {
            var frame = new CultMeshRealtimeFrame
            {
                ChannelId = ChannelSchema,
                SchemaId = schemaId,
                BodyId = BodyMatchId,
                ProducerEpoch = producerEpoch,
                Sequence = sequence,
                Delivery = CultMeshRealtimeDelivery.ReliableOrdered,
                Payload = payload.ToArray()
            };
            return CultMeshRealtimeWireProtocol.EncodeFrame(frame);
        }

        public static CultMeshRealtimeFrame Unwrap(byte[] wireBytes) =>
            CultMeshRealtimeWireProtocol.DecodeFrame(wireBytes);

        public static byte[] SerializeSchemaMessage(ISchemaWireMessage msg) =>
            MessagePackSerializer.Serialize<ISchemaWireMessage>(msg);

        public static ISchemaWireMessage DeserializeSchemaMessage(ReadOnlyMemory<byte> payload) =>
            MessagePackSerializer.Deserialize<ISchemaWireMessage>(payload);

        public static byte[] EncodeClientInput(in ClientInputPacket pkt)
        {
            byte[] buf = new byte[36];
            var span = buf.AsSpan();
            span[0] = (byte)LatestPacketKind.ClientInput;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(1), pkt.MatchGeneration);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5), pkt.InputSeq);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(9), pkt.ClientSendMs);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(13), pkt.Input.AimWorldX);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(17), pkt.Input.AimWorldY);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(21), pkt.Input.AimWorldZ);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(25), EncodeSnorm16(pkt.Input.Throttle));
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(27), EncodeSnorm16(pkt.Input.Steer));
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(29), EncodeSnorm16(pkt.Input.VerticalThrottle));
            byte flags = 0;
            if (pkt.Input.Fire) flags |= 1;
            if (pkt.Input.Brake) flags |= 2;
            if (pkt.Input.InteractPickup) flags |= 4;
            span[31] = flags;
            return buf; // 32-36 B
        }

        public static ClientInputPacket DecodeClientInput(ReadOnlySpan<byte> span)
        {
            if (span.Length < 32 || span[0] != (byte)LatestPacketKind.ClientInput)
            {
                throw new InvalidOperationException("Invalid ClientInput packet.");
            }
            uint gen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(1));
            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(5));
            uint sendMs = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(9));
            float ax = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(13));
            float ay = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(17));
            float az = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(21));
            float throttle = DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(25)));
            float steer = DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(27)));
            float vert = DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(29)));
            byte flags = span[31];
            return new ClientInputPacket(
                gen,
                seq,
                sendMs,
                new PlayerInput(
                    throttle,
                    steer,
                    ax,
                    az,
                    (flags & 1) != 0,
                    (flags & 4) != 0,
                    (flags & 2) != 0,
                    ay,
                    vert));
        }

        public static byte[] EncodeCorePvs(
            uint matchGeneration,
            uint snapshotSeq,
            uint simTick,
            float simTime,
            uint ackedInputSeq,
            uint echoSendMs,
            float safeRadius,
            MatchPhase phase,
            int? winnerContenderId,
            byte detectedByCount,
            ushort contenderPvsMask,
            ContenderState localContender,
            Vector3 localAngVel,
            IReadOnlyList<NetContenderState> pvsContenders,
            IReadOnlyList<NetWalkerEntry> pvsWalkers,
            IReadOnlyList<NetSpectatorState> combatSpectators)
        {
            Span<byte> buf = stackalloc byte[MaxLatestPayloadBytes];
            int offset = 0;

            buf[offset++] = (byte)LatestPacketKind.CorePvs;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), matchGeneration); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), snapshotSeq); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), simTick); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), simTime); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), ackedInputSeq); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), echoSendMs); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), safeRadius); offset += 4;

            byte phaseByte = (byte)(phase == MatchPhase.Completed ? 1 : 0);
            if (winnerContenderId.HasValue) phaseByte |= 2;
            buf[offset++] = phaseByte;
            buf[offset++] = (byte)(sbyte)(winnerContenderId ?? -1);
            buf[offset++] = detectedByCount;

            ushort arc = (ushort)(
                (Math.Clamp(localContender.InArcWeaponCount, 0, 15)) |
                (Math.Clamp(localContender.OutOfArcWeaponCount, 0, 15) << 4) |
                (Math.Clamp(localContender.DisabledWeaponCount, 0, 15) << 8) |
                (localContender.AllWeaponsOutOfArc ? (1 << 12) : 0));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(offset), arc); offset += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(offset), contenderPvsMask); offset += 2;

            // Local prediction + telemetry block
            buf[offset++] = (byte)(localContender.Alive ? 1 : 0);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.X); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.Y); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.Z); offset += 4;
            WriteQuatSnorm16(buf.Slice(offset), new Quaternion(localContender.CurrRotX, localContender.CurrRotY, localContender.CurrRotZ, localContender.CurrRotW));
            offset += 8;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.VelX); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.VelY); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.VelZ); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localAngVel.X); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localAngVel.Y); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localAngVel.Z); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), localContender.Grid.CoreHp); offset += 4;
            buf[offset++] = EncodeRatioByte(localContender.MaxThermalRatio, maxVal: 1.5f);

            int cellCountPos = offset++;
            int cellCount = 0;
            var grid = localContender.Grid;
            for (int y = 0; y < grid.Spec.Height && cellCount < 64; y++)
            {
                for (int x = 0; x < grid.Spec.Width && cellCount < 64; x++)
                {
                    if (!grid.Spec.IsActive(x, y)) continue;
                    int qTemp = (int)MathF.Round((grid.Temperature[x, y] - ChassisGrid.AmbientTemp) * 0.5f);
                    buf[offset++] = (byte)Math.Clamp(qTemp, 0, 255);
                    cellCount++;
                }
            }
            buf[cellCountPos] = (byte)cellCount;

            int mountedCount = Math.Min(8, grid.Mounted.Count);
            buf[offset++] = (byte)mountedCount;
            for (int i = 0; i < mountedCount; i++)
            {
                var m = grid.Mounted[i];
                int qTemp = (int)MathF.Round((m.CurrentTemp - ChassisGrid.AmbientTemp) * 0.5f);
                buf[offset++] = (byte)Math.Clamp(qTemp, 0, 255);
                int qCd = (int)MathF.Round(m.Cooldown * 25f);
                buf[offset++] = (byte)Math.Clamp(qCd, 0, 255);
            }

            // PVS Contenders (each 35 B)
            int contenderCountPos = offset++;
            int contendersWritten = 0;
            for (int i = 0; i < pvsContenders.Count; i++)
            {
                if (offset + 35 > MaxLatestPayloadBytes - 2)
                {
                    break;
                }
                var c = pvsContenders[i];
                buf[offset++] = c.SlotId;
                byte flags = 0;
                if (c.Alive) flags |= 1;
                if (c.IsHuman) flags |= 2;
                if (c.Fire) flags |= 4;
                if (c.Brake) flags |= 8;
                if (c.Snap) flags |= 16;
                buf[offset++] = flags;
                BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), c.Pos.X); offset += 4;
                BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), c.Pos.Y); offset += 4;
                BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(offset), c.Pos.Z); offset += 4;
                WriteQuatSnorm16(buf.Slice(offset), c.Rot); offset += 8;
                WriteVelShort(buf.Slice(offset), c.Vel); offset += 6;
                BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeAngleShort(c.AimYaw)); offset += 2;
                buf[offset++] = (byte)(sbyte)Math.Clamp(MathF.Round(c.AimPitchDeg), -90, 90);
                buf[offset++] = EncodeSnorm8(c.Throttle);
                buf[offset++] = EncodeSnorm8(c.Steer);
                buf[offset++] = EncodeRatioByte(c.CoreHpRatio, 1.0f);
                buf[offset++] = EncodeRatioByte(c.MaxThermalRatio, 1.5f);
                contendersWritten++;
            }
            buf[contenderCountPos] = (byte)contendersWritten;

            // Walkers (capped strictly by remaining MTU budget!)
            int walkerCountPos = offset++;
            int walkersWritten = 0;
            for (int i = 0; i < pvsWalkers.Count; i++)
            {
                var w = pvsWalkers[i];
                int legCount = Math.Clamp(w.Snapshot.LegCount, 0, 4);
                int bytesNeeded = 2 + legCount * 13;
                if (offset + bytesNeeded > MaxLatestPayloadBytes - 1)
                {
                    break;
                }
                buf[offset++] = (byte)((w.IsContender ? 0x80 : 0x00) | (w.EntityId & 0x7F));
                buf[offset++] = (byte)legCount;
                for (int l = 0; l < legCount; l++)
                {
                    var ang = w.Snapshot.LegAngles[l];
                    BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeWalkerAngle(ang.HipPitch)); offset += 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeWalkerAngle(ang.HipRoll)); offset += 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeWalkerAngle(ang.KneeFlex)); offset += 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeWalkerAngle(ang.HockFlex)); offset += 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), EncodeWalkerAngle(ang.AnklePitch)); offset += 2;
                    WriteOctNormal(buf.Slice(offset), w.Snapshot.FootNormal[l]); offset += 2;
                    buf[offset++] = (byte)Math.Clamp((int)MathF.Round(w.Snapshot.LoadG[l] * 50f), 0, 255);
                }
                walkersWritten++;
            }
            buf[walkerCountPos] = (byte)walkersWritten;

            // Active Combat Spectators (26 B each, capped strictly by remaining MTU budget!)
            int combatSpecCountPos = offset++;
            int specsWritten = 0;
            for (int i = 0; i < combatSpectators.Count; i++)
            {
                if (offset + 26 > MaxLatestPayloadBytes)
                {
                    break;
                }
                WriteCompactSpectator(buf.Slice(offset), combatSpectators[i]);
                offset += 26;
                specsWritten++;
            }
            buf[combatSpecCountPos] = (byte)specsWritten;

            return buf.Slice(0, offset).ToArray();
        }

        public static DecodedCorePvsSnapshot DecodeCorePvs(ReadOnlySpan<byte> span)
        {
            if (span.Length < 40 || span[0] != (byte)LatestPacketKind.CorePvs)
            {
                throw new InvalidOperationException("Invalid CorePvs snapshot packet.");
            }
            int offset = 1;
            var res = new DecodedCorePvsSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            res.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            res.SimTick = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            res.SimTime = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;
            res.AckedInputSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            res.EchoSendMs = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            res.SafeRadius = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;

            byte phaseByte = span[offset++];
            res.Phase = (phaseByte & 1) != 0 ? MatchPhase.Completed : MatchPhase.Active;
            sbyte winnerRaw = (sbyte)span[offset++];
            res.WinnerContenderId = (phaseByte & 2) != 0 ? winnerRaw : null;
            res.DetectedByCount = span[offset++];

            ushort arc = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;
            res.InArcWeapons = arc & 0xF;
            res.OutOfArcWeapons = (arc >> 4) & 0xF;
            res.DisabledWeapons = (arc >> 8) & 0xF;
            res.AllWeaponsOutOfArc = (arc & (1 << 12)) != 0;
            res.ContenderPvsMask = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;

            res.LocalAlive = (span[offset++] & 1) != 0;
            res.LocalPos = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            res.LocalRot = ReadQuatSnorm16(span.Slice(offset)); offset += 8;
            res.LocalVel = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            res.LocalAngVel = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            res.LocalCoreHp = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;
            res.LocalMaxThermalRatio = span[offset++] / 255f * 1.5f;

            int cellCount = span[offset++];
            res.LocalCellTempsQuantized = span.Slice(offset, cellCount).ToArray();
            offset += cellCount;

            int mountedCount = span[offset++];
            res.LocalMountedTemps = new float[mountedCount];
            res.LocalMountedCooldowns = new float[mountedCount];
            for (int i = 0; i < mountedCount; i++)
            {
                res.LocalMountedTemps[i] = ChassisGrid.AmbientTemp + span[offset++] * 2.0f;
                res.LocalMountedCooldowns[i] = span[offset++] / 25f;
            }

            int contenderCount = span[offset++];
            for (int i = 0; i < contenderCount; i++)
            {
                byte slotId = span[offset++];
                byte flags = span[offset++];
                Vector3 pos = new(
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
                offset += 12;
                Quaternion rot = ReadQuatSnorm16(span.Slice(offset)); offset += 8;
                Vector3 vel = ReadVelShort(span.Slice(offset)); offset += 6;
                float aimYaw = DecodeAngleShort(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset))); offset += 2;
                float aimPitch = (sbyte)span[offset++];
                float throttle = DecodeSnorm8(span[offset++]);
                float steer = DecodeSnorm8(span[offset++]);
                float coreRatio = span[offset++] / 255f;
                float thermalRatio = span[offset++] / 255f * 1.5f;

                res.Contenders.Add(new NetContenderState
                {
                    SlotId = slotId,
                    Alive = (flags & 1) != 0,
                    IsHuman = (flags & 2) != 0,
                    Fire = (flags & 4) != 0,
                    Brake = (flags & 8) != 0,
                    Snap = (flags & 16) != 0,
                    Pos = pos,
                    Rot = rot,
                    Vel = vel,
                    AimYaw = aimYaw,
                    AimPitchDeg = aimPitch,
                    Throttle = throttle,
                    Steer = steer,
                    CoreHpRatio = coreRatio,
                    MaxThermalRatio = thermalRatio
                });
            }

            int walkerCount = span[offset++];
            for (int i = 0; i < walkerCount; i++)
            {
                byte tag = span[offset++];
                bool isContender = (tag & 0x80) != 0;
                byte entityId = (byte)(tag & 0x7F);
                int legCount = span[offset++];
                var snap = new WalkerVisualSnapshot { LegCount = legCount };
                for (int l = 0; l < legCount; l++)
                {
                    snap.LegAngles[l] = new WalkerLegAngles
                    {
                        HipPitch = DecodeWalkerAngle(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset))),
                        HipRoll = DecodeWalkerAngle(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset + 2))),
                        KneeFlex = DecodeWalkerAngle(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset + 4))),
                        HockFlex = DecodeWalkerAngle(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset + 6))),
                        AnklePitch = DecodeWalkerAngle(BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset + 8)))
                    };
                    offset += 10;
                    snap.FootNormal[l] = ReadOctNormal(span.Slice(offset)); offset += 2;
                    snap.LoadG[l] = span[offset++] / 50f;
                }
                res.Walkers.Add(new NetWalkerEntry
                {
                    IsContender = isContender,
                    EntityId = entityId,
                    Snapshot = snap
                });
            }

            int specCount = span[offset++];
            for (int i = 0; i < specCount; i++)
            {
                res.CombatSpectators.Add(ReadCompactSpectator(span.Slice(offset)));
                offset += 26;
            }

            return res;
        }

        public static byte[] EncodeSpectatorOrbitHalf(
            uint matchGeneration,
            uint snapshotSeq,
            byte halfIndex,
            IReadOnlyList<NetSpectatorState> spectators)
        {
            Span<byte> buf = stackalloc byte[MaxLatestPayloadBytes];
            int offset = 0;
            buf[offset++] = (byte)LatestPacketKind.SpectatorOrbitHalf;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), matchGeneration); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), snapshotSeq); offset += 4;
            buf[offset++] = halfIndex;
            int countPos = offset++;
            int count = 0;
            for (int i = 0; i < spectators.Count; i++)
            {
                if (offset + 26 > MaxLatestPayloadBytes)
                {
                    break;
                }
                WriteCompactSpectator(buf.Slice(offset), spectators[i]);
                offset += 26;
                count++;
            }
            buf[countPos] = (byte)count;
            return buf.Slice(0, offset).ToArray();
        }

        public static DecodedSpectatorOrbitSnapshot DecodeSpectatorOrbitHalf(ReadOnlySpan<byte> span)
        {
            if (span.Length < 11 || span[0] != (byte)LatestPacketKind.SpectatorOrbitHalf)
            {
                throw new InvalidOperationException("Invalid SpectatorOrbitHalf packet.");
            }
            int offset = 1;
            var res = new DecodedSpectatorOrbitSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            res.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            res.HalfIndex = span[offset++];
            int count = span[offset++];
            for (int i = 0; i < count; i++)
            {
                res.Spectators.Add(ReadCompactSpectator(span.Slice(offset)));
                offset += 26;
            }
            return res;
        }

        public static byte[] EncodeRadarContacts(
            uint matchGeneration,
            uint snapshotSeq,
            IReadOnlyList<NetRadarContact> contenders,
            IReadOnlyList<NetRadarContact> spectators)
        {
            Span<byte> buf = stackalloc byte[MaxLatestPayloadBytes];
            int offset = 0;
            buf[offset++] = (byte)LatestPacketKind.RadarContacts;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), matchGeneration); offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(offset), snapshotSeq); offset += 4;

            int cPos = offset++;
            int cWritten = 0;
            for (int i = 0; i < contenders.Count; i++)
            {
                if (offset + 11 > MaxLatestPayloadBytes - 1) break;
                WriteRadarContact(buf.Slice(offset), contenders[i]);
                offset += 11;
                cWritten++;
            }
            buf[cPos] = (byte)cWritten;

            int sPos = offset++;
            int sWritten = 0;
            for (int i = 0; i < spectators.Count; i++)
            {
                if (offset + 11 > MaxLatestPayloadBytes) break;
                WriteRadarContact(buf.Slice(offset), spectators[i]);
                offset += 11;
                sWritten++;
            }
            buf[sPos] = (byte)sWritten;
            return buf.Slice(0, offset).ToArray();
        }

        public static DecodedRadarContactsSnapshot DecodeRadarContacts(ReadOnlySpan<byte> span)
        {
            if (span.Length < 11 || span[0] != (byte)LatestPacketKind.RadarContacts)
            {
                throw new InvalidOperationException("Invalid RadarContacts packet.");
            }
            int offset = 1;
            var res = new DecodedRadarContactsSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            res.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            int cCount = span[offset++];
            for (int i = 0; i < cCount; i++)
            {
                res.Contenders.Add(ReadRadarContact(span.Slice(offset)));
                offset += 11;
            }
            int sCount = span[offset++];
            for (int i = 0; i < sCount; i++)
            {
                res.Spectators.Add(ReadRadarContact(span.Slice(offset)));
                offset += 11;
            }
            return res;
        }

        private static void WriteRadarContact(Span<byte> dst, in NetRadarContact c)
        {
            dst[0] = c.EntityId;
            byte flags = 0;
            if (c.Visible) flags |= 1;
            if (c.FaintHorizon) flags |= 2;
            if (c.HasEverBeenSeen) flags |= 4;
            dst[1] = flags;
            int ageSteps = float.IsFinite(c.LastSeenAge) ? (int)MathF.Round(c.LastSeenAge / 0.025f) : 255;
            dst[2] = (byte)Math.Clamp(ageSteps, 0, 255);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(3), c.LastSeenX);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(7), c.LastSeenZ);
        }

        private static NetRadarContact ReadRadarContact(ReadOnlySpan<byte> src)
        {
            byte id = src[0];
            byte flags = src[1];
            byte ageSteps = src[2];
            return new NetRadarContact
            {
                EntityId = id,
                Visible = (flags & 1) != 0,
                FaintHorizon = (flags & 2) != 0,
                HasEverBeenSeen = (flags & 4) != 0,
                LastSeenAge = ageSteps >= 255 ? float.PositiveInfinity : ageSteps * 0.025f,
                LastSeenX = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(3)),
                LastSeenZ = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(7))
            };
        }

        private static void WriteCompactSpectator(Span<byte> dst, in NetSpectatorState s)
        {
            dst[0] = s.Id;
            byte flags = (byte)((s.Alive ? 1 : 0) | (((byte)s.Stance & 3) << 1) | (s.Snap ? 8 : 0));
            dst[1] = flags;
            dst[2] = (byte)s.TargetContenderId;
            WriteInt24(dst.Slice(3), s.Pos.X);
            WriteInt24(dst.Slice(6), s.Pos.Y);
            WriteInt24(dst.Slice(9), s.Pos.Z);
            WriteQuatSnorm16(dst.Slice(12), s.Rot);
            WriteVelShort(dst.Slice(20), s.Vel);
        }

        private static NetSpectatorState ReadCompactSpectator(ReadOnlySpan<byte> src)
        {
            byte id = src[0];
            byte flags = src[1];
            sbyte target = (sbyte)src[2];
            Vector3 pos = new(ReadInt24(src.Slice(3)), ReadInt24(src.Slice(6)), ReadInt24(src.Slice(9)));
            Quaternion rot = ReadQuatSnorm16(src.Slice(12));
            Vector3 vel = ReadVelShort(src.Slice(20));
            return new NetSpectatorState
            {
                Id = id,
                Alive = (flags & 1) != 0,
                Stance = (SpectatorStance)((flags >> 1) & 3),
                Snap = (flags & 8) != 0,
                TargetContenderId = target,
                Pos = pos,
                Rot = rot,
                Vel = vel
            };
        }

        private static short EncodeSnorm16(float v) =>
            (short)Math.Clamp(MathF.Round(Math.Clamp(v, -1f, 1f) * 32767f), -32767, 32767);

        private static float DecodeSnorm16(short v) => v / 32767f;

        private static byte EncodeSnorm8(float v) =>
            (byte)(sbyte)Math.Clamp(MathF.Round(Math.Clamp(v, -1f, 1f) * 127f), -127, 127);

        private static float DecodeSnorm8(byte b) => (sbyte)b / 127f;

        private static byte EncodeRatioByte(float v, float maxVal) =>
            (byte)Math.Clamp((int)MathF.Round((Math.Clamp(v, 0f, maxVal) / maxVal) * 255f), 0, 255);

        private static short EncodeAngleShort(float rad) =>
            (short)Math.Clamp((int)MathF.Round(MatchRules.NormalizeAngle(rad) / MathF.PI * 32767f), -32767, 32767);

        private static float DecodeAngleShort(short v) => (v / 32767f) * MathF.PI;

        private static short EncodeWalkerAngle(float rad) =>
            (short)Math.Clamp((int)MathF.Round(rad * 4096f), short.MinValue, short.MaxValue);

        private static float DecodeWalkerAngle(short v) => v / 4096f;

        private static void WriteQuatSnorm16(Span<byte> dst, Quaternion q)
        {
            if (q.LengthSquared() < 1e-6f) q = Quaternion.Identity;
            else q = Quaternion.Normalize(q);
            BinaryPrimitives.WriteInt16LittleEndian(dst, EncodeSnorm16(q.X));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(2), EncodeSnorm16(q.Y));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(4), EncodeSnorm16(q.Z));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(6), EncodeSnorm16(q.W));
        }

        private static Quaternion ReadQuatSnorm16(ReadOnlySpan<byte> src)
        {
            var q = new Quaternion(
                DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(src)),
                DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(src.Slice(2))),
                DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(src.Slice(4))),
                DecodeSnorm16(BinaryPrimitives.ReadInt16LittleEndian(src.Slice(6))));
            return q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q);
        }

        private static void WriteVelShort(Span<byte> dst, Vector3 v)
        {
            BinaryPrimitives.WriteInt16LittleEndian(dst, (short)Math.Clamp((int)MathF.Round(v.X * 100f), -32767, 32767));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(2), (short)Math.Clamp((int)MathF.Round(v.Y * 100f), -32767, 32767));
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(4), (short)Math.Clamp((int)MathF.Round(v.Z * 100f), -32767, 32767));
        }

        private static Vector3 ReadVelShort(ReadOnlySpan<byte> src) => new(
            BinaryPrimitives.ReadInt16LittleEndian(src) / 100f,
            BinaryPrimitives.ReadInt16LittleEndian(src.Slice(2)) / 100f,
            BinaryPrimitives.ReadInt16LittleEndian(src.Slice(4)) / 100f);

        private static void WriteInt24(Span<byte> dst, float meters)
        {
            int scaled = Math.Clamp((int)MathF.Round(meters * 256f), -8388607, 8388607);
            dst[0] = (byte)(scaled & 0xFF);
            dst[1] = (byte)((scaled >> 8) & 0xFF);
            dst[2] = (byte)((scaled >> 16) & 0xFF);
        }

        private static float ReadInt24(ReadOnlySpan<byte> src)
        {
            int v = src[0] | (src[1] << 8) | (src[2] << 16);
            if ((v & 0x800000) != 0)
            {
                v |= unchecked((int)0xFF000000);
            }
            return v / 256f;
        }

        private static void WriteOctNormal(Span<byte> dst, Vector3 n)
        {
            if (n.LengthSquared() < 1e-6f) n = Vector3.UnitY;
            else n = Vector3.Normalize(n);
            float sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
            float ox = n.X / sum;
            float oy = n.Z / sum;
            if (n.Y < 0f)
            {
                float sx = (1f - MathF.Abs(oy)) * (ox >= 0f ? 1f : -1f);
                float sy = (1f - MathF.Abs(ox)) * (oy >= 0f ? 1f : -1f);
                ox = sx;
                oy = sy;
            }
            dst[0] = EncodeSnorm8(ox);
            dst[1] = EncodeSnorm8(oy);
        }

        private static Vector3 ReadOctNormal(ReadOnlySpan<byte> src)
        {
            float ox = DecodeSnorm8(src[0]);
            float oy = DecodeSnorm8(src[1]);
            float ny = 1f - MathF.Abs(ox) - MathF.Abs(oy);
            if (ny < 0f)
            {
                float oldOx = ox;
                ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
            }
            var v = new Vector3(ox, ny, oy);
            return v.LengthSquared() < 1e-6f ? Vector3.UnitY : Vector3.Normalize(v);
        }
    }
}
