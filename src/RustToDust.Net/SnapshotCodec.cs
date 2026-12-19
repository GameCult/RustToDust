using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using MessagePack;
using RustToDust.Core;

namespace RustToDust.Net
{
    public enum LatestPacketKind : byte
    {
        CorePvs = 1,
        SpectatorOrbitHalf = 2,
        RadarContacts = 3,
        DroneSwarmState = 4,
        ClientInput = 16
    }

    public readonly record struct ClientInputPacket(
        uint MatchGeneration,
        uint InputSeq,
        uint ClientSendMs,
        PlayerInput Input,
        ushort InteractSeq = 0);

    public struct NetContenderState
    {
        public byte SlotId;
        public bool Alive;
        public bool IsHuman;
        public bool Fire;
        public bool Brake;
        public bool Snap;
        public ContenderLifecycle Lifecycle;
        public bool PodRetroBurn;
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
        public bool AwaitingLoadBarrier;
        public int? WinnerContenderId;
        public byte DetectedByCount;
        public int InArcWeapons;
        public int OutOfArcWeapons;
        public int DisabledWeapons;
        public bool AllWeaponsOutOfArc;
        public ushort ContenderPvsMask;
        public byte CurrentWaveIndex;
        public ushort NextWaveAtTick;
        public bool RespawnCutoffReached;

        public bool LocalAlive;
        public ContenderLifecycle LocalLifecycle;
        public OrbitalPodPhase LocalPodPhase;
        public bool LocalIsScrambling;
        public byte LocalDriveGearState;
        public Vector3 LocalPos;
        public Quaternion LocalRot;
        public Vector3 LocalVel;
        public Vector3 LocalAngVel;
        public float LocalCoreHp;
        public float LocalMaxThermalRatio;
        public float LocalHoTRemainingSec;
        public byte LocalHoTStatePacked;
        public float LocalTargetHoverAltY;
        public ushort AuthoritativeLockedTargetStableId;
        public byte LockProgressByte;
        public byte TargetLockFlags;
        public byte LocalStoredRepairPacked;
        public byte LocalChassisSwapProgressByte;
        public byte LocalRepairChannelPacked;
        public byte[] LocalCellTempsQuantized = Array.Empty<byte>();
        public float[] LocalMountedTemps = Array.Empty<float>();
        public float[] LocalMountedCooldowns = Array.Empty<float>();
        public bool[] LocalMountedThermalLocked = Array.Empty<bool>();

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

    public struct NetCameraDroneRecord
    {
        public ushort DroneId;
        public Vector3 Pos;
        public Vector3 Vel;
        public float Yaw;
        public float Pitch;
        public CameraDroneLifecycle Lifecycle;
        public CameraDroneIntensity Intensity;
        public byte HealthQuarter;
        public bool SpotlightOn;
    }

    public sealed class DecodedDroneSwarmSnapshot
    {
        public uint MatchGeneration;
        public uint SnapshotSeq;
        public byte PageFlags; // 0 = NearLive, 1..4 = FarChunkIndex 0..3
        public byte LocalClearanceAggroByte;
        public ushort TotalActiveCount;
        public List<NetCameraDroneRecord> Drones = new();
    }

    public readonly record struct ServerPingSummary(
        ulong ClientNonce,
        ushort ProtocolVersion,
        ArenaMapKind MapKind,
        MatchPhase Phase,
        byte Humans,
        byte MaxHumans,
        byte WaveIndex,
        bool AcceptingJoin,
        bool HasPassword,
        int Seed,
        string ServerName);

    public static class SnapshotCodec
    {
        public const int MaxLatestDatagramBytes = 1152;
        public const int PingPacketBytes = 32;
        public const byte PingWireVersion = 1;
        public const byte PingKindRequest = 1;
        public const byte PingKindResponse = 2;
        public const int MaxLatestPayloadBytes = MaxLatestDatagramBytes; // 1152 bytes over QUIC RFC 9221 datagram
        public const int DroneSwarmHeaderBytes = 14;
        public const int DroneSwarmRecordBytes = 14;
        public const int MaxDroneSwarmRecordsPerPacket = (MaxLatestPayloadBytes - DroneSwarmHeaderBytes) / DroneSwarmRecordBytes; // 81 records
        private const float MaxWirePelvisOffsetM = 1.27f;
        private const float MaxWireLeanRad = 15f * (MathF.PI / 180f);

        public static byte[] SerializeSchemaMessage(ISchemaWireMessage msg) =>
            MessagePackSerializer.Serialize<ISchemaWireMessage>(msg);

        public static ISchemaWireMessage DeserializeSchemaMessage(ReadOnlyMemory<byte> payload) =>
            MessagePackSerializer.Deserialize<ISchemaWireMessage>(payload);

        public static byte[] EncodeClientInput(in ClientInputPacket pkt)
        {
            byte[] buf = new byte[41];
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
            if (pkt.Input.InteractHold) flags |= 8;
            if (pkt.Input.UseRepairPatch) flags |= 16;
            if (pkt.Input.UseNanokit) flags |= 32;
            span[31] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32), pkt.InteractSeq);
            span[34] = WeaponGroupRules.SanitizeCommandMask(pkt.Input.FireGroupMask);
            span[35] = (byte)(((byte)pkt.Input.TargetOp & 0x07) | ((pkt.Input.TargetOpSeq & 0x1F) << 3));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(36), pkt.Input.ExplicitTargetStableId);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(38), pkt.Input.ExplicitDropId);
            span[40] = pkt.Input.UseRepairSeq;
            return buf; // 41 B
        }

        public static bool TryDecodeClientInput(ReadOnlySpan<byte> span, out ClientInputPacket pkt)
        {
            if (span.Length < 32 || span[0] != (byte)LatestPacketKind.ClientInput)
            {
                pkt = default;
                return false;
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
            ushort interactSeq = span.Length >= 34
                ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(32))
                : (ushort)0;
            byte fireGroupMask = span.Length >= 35
                ? WeaponGroupRules.SanitizeCommandMask(span[34])
                : ((flags & 1) != 0 ? WeaponGroupRules.AlphaStrikeBit : (byte)0);
            TargetSelectionOp targetOp = TargetSelectionOp.None;
            byte targetOpSeq = 0;
            if (span.Length >= 36)
            {
                byte rawOp = (byte)(span[35] & 0x07);
                targetOp = rawOp <= (byte)TargetSelectionOp.Clear ? (TargetSelectionOp)rawOp : TargetSelectionOp.None;
                targetOpSeq = (byte)((span[35] >> 3) & 0x1F);
            }
            ushort explicitTargetId = span.Length >= 38
                ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(36))
                : (ushort)0;
            ushort explicitDropId = span.Length >= 40
                ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(38))
                : (ushort)0;
            byte useRepairSeq = span.Length >= 41
                ? span[40]
                : (byte)0;
            pkt = new ClientInputPacket(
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
                    vert,
                    fireGroupMask,
                    targetOp,
                    targetOpSeq,
                    explicitTargetId,
                    InteractHold: (flags & 8) != 0,
                    UseRepairPatch: (flags & 16) != 0,
                    ExplicitDropId: explicitDropId,
                    UseRepairSeq: useRepairSeq,
                    UseNanokit: (flags & 32) != 0),
                interactSeq);
            return true;
        }

        public static ClientInputPacket DecodeClientInput(ReadOnlySpan<byte> span)
        {
            if (!TryDecodeClientInput(span, out var pkt))
            {
                throw new InvalidOperationException("Invalid ClientInput packet.");
            }
            return pkt;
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
            IReadOnlyList<NetSpectatorState> combatSpectators,
            bool awaitingLoadBarrier = false) =>
            EncodeCorePvs(
                matchGeneration,
                snapshotSeq,
                simTick,
                simTime,
                ackedInputSeq,
                echoSendMs,
                safeRadius,
                phase,
                winnerContenderId,
                detectedByCount,
                contenderPvsMask,
                localContender,
                localAngVel,
                pvsContenders,
                pvsWalkers,
                combatSpectators,
                out _,
                awaitingLoadBarrier: awaitingLoadBarrier);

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
            IReadOnlyList<NetSpectatorState> combatSpectators,
            out int combatSpecsWritten,
            byte currentWaveIndex = 0,
            ushort nextWaveAtTick = ushort.MaxValue,
            bool respawnCutoffReached = false,
            OrbitalPodPhase localPodPhase = OrbitalPodPhase.Freefall,
            bool awaitingLoadBarrier = false)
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

            byte phaseByte = phase switch
            {
                MatchPhase.Completed => 1,
                MatchPhase.Lobby => 2,
                _ => 0
            };
            if (winnerContenderId.HasValue) phaseByte |= 0x04;
            if (awaitingLoadBarrier) phaseByte |= 0x08;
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
            buf[offset++] = (byte)((currentWaveIndex & 0x07) | (respawnCutoffReached ? 0x80 : 0));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(offset), nextWaveAtTick); offset += 2;

            // Local prediction + telemetry block
            byte localDriveGearState = localContender.DriveReversalHoldTimer > 0f
                ? (byte)3
                : (localContender.DriveGearSign > 0
                    ? (byte)1
                    : (localContender.DriveGearSign < 0 ? (byte)2 : (byte)0));
            byte localFlags = (byte)(
                (localContender.Alive ? 1 : 0) |
                (((byte)localContender.Lifecycle & 0x03) << 1) |
                (((byte)localPodPhase & 0x03) << 3) |
                (localContender.IsScrambling ? (1 << 5) : 0) |
                ((localDriveGearState & 0x03) << 6));
            buf[offset++] = localFlags;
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
            buf[offset++] = (byte)Math.Clamp((int)MathF.Round(MathF.Max(0f, localContender.ActiveHoTRemainingSec) * 10f), 0, 255);
            int hotPauseSteps = Math.Clamp((int)MathF.Round(MathF.Max(0f, localContender.ActiveHoTPauseSec) / 0.05f), 0, 63);
            buf[offset++] = (byte)((((byte)localContender.ActiveHoTKind & 0x03) << 6) | (hotPauseSteps & 0x3F));
            float targetHoverAltY = float.IsFinite(localContender.TargetHoverAltY) ? localContender.TargetHoverAltY : 0f;
            short qHoverAltY = (short)Math.Clamp((int)MathF.Round(targetHoverAltY * 32f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(offset), qHoverAltY); offset += 2;

            ushort lockedTargetId = (ushort)Math.Clamp(localContender.TargetLock.LockedStableId, 0UL, ushort.MaxValue);
            byte lockProgressByte = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(localContender.TargetLock.LockProgress, 0f, 1f) * 255f), 0, 255);
            int ghostSteps = Math.Clamp((int)MathF.Round(MathF.Max(0f, localContender.TargetLock.LosLostGraceRemaining) / 0.05f), 0, 63);
            byte targetLockFlags = (byte)(
                (localContender.TargetLock.HasLiveLos ? 1 : 0) |
                (localContender.TargetLock.IncomingMissileLock ? 2 : 0) |
                ((ghostSteps & 0x3F) << 2));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(offset), lockedTargetId); offset += 2;
            buf[offset++] = lockProgressByte;
            buf[offset++] = targetLockFlags;
            buf[offset++] = (byte)(((localContender.StoredNanokits & 0x0F) << 4) | (localContender.StoredRepairPatches & 0x0F));
            float swapFrac = localContender.ChassisSwapChannelSec > 0f
                ? Math.Clamp(localContender.ChassisSwapChannelSec / MatchState.ChassisSwapChannelDurationSec, 0f, 1f)
                : 0f;
            buf[offset++] = (byte)Math.Clamp((int)MathF.Round(swapFrac * 255f), 0, 255);
            FieldRepairKind chKind = localContender.RepairChannelKind;
            float chDur = MatchState.GetRepairChannelDurationSec(chKind);
            int qChProg = (chKind != FieldRepairKind.None && chDur > 0f)
                ? Math.Clamp((int)MathF.Round(Math.Clamp(localContender.RepairChannelElapsedSec / chDur, 0f, 1f) * 63f), 0, 63)
                : 0;
            buf[offset++] = (byte)((((byte)chKind & 0x03) << 6) | (qChProg & 0x3F));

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

            int mountedCount = Math.Min(16, grid.Mounted.Count);
            buf[offset++] = (byte)mountedCount;
            for (int i = 0; i < mountedCount; i++)
            {
                var m = grid.Mounted[i];
                int qTemp = (int)MathF.Round((m.CurrentTemp - ChassisGrid.AmbientTemp) * 0.5f);
                buf[offset++] = (byte)Math.Clamp(qTemp, 0, 255);
                int qCd = Math.Clamp((int)MathF.Round(m.Cooldown * 25f), 0, 127);
                buf[offset++] = (byte)(qCd | (m.ThermalLocked ? 0x80 : 0));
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
                flags |= (byte)(((byte)c.Lifecycle & 0x03) << 5);
                if (c.PodRetroBurn) flags |= 128;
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
                int bytesNeeded = 7 + legCount * 13;
                if (offset + bytesNeeded > MaxLatestPayloadBytes - 1)
                {
                    break;
                }
                buf[offset++] = (byte)((w.IsContender ? 0x80 : 0x00) | (w.EntityId & 0x7F));
                buf[offset++] = (byte)legCount;
                buf[offset++] = EncodeSnorm8(w.Snapshot.PelvisOffset.X / MaxWirePelvisOffsetM);
                buf[offset++] = EncodeSnorm8(w.Snapshot.PelvisOffset.Y / MaxWirePelvisOffsetM);
                buf[offset++] = EncodeSnorm8(w.Snapshot.PelvisOffset.Z / MaxWirePelvisOffsetM);
                buf[offset++] = EncodeSnorm8(w.Snapshot.LeanPitch / MaxWireLeanRad);
                buf[offset++] = EncodeSnorm8(w.Snapshot.LeanRoll / MaxWireLeanRad);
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
            combatSpecsWritten = specsWritten;

            return buf.Slice(0, offset).ToArray();
        }

        public static bool TryDecodeCorePvs(ReadOnlySpan<byte> span, out DecodedCorePvsSnapshot res)
        {
            res = null!;
            if (span.Length < 100 || span[0] != (byte)LatestPacketKind.CorePvs)
            {
                return false;
            }
            int offset = 1;
            var decoded = new DecodedCorePvsSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            decoded.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            decoded.SimTick = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            decoded.SimTime = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;
            decoded.AckedInputSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            decoded.EchoSendMs = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            decoded.SafeRadius = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;

            byte phaseByte = span[offset++];
            decoded.Phase = (phaseByte & 0x03) switch
            {
                1 => MatchPhase.Completed,
                2 => MatchPhase.Lobby,
                _ => MatchPhase.Active
            };
            decoded.AwaitingLoadBarrier = (phaseByte & 0x08) != 0;
            sbyte winnerRaw = (sbyte)span[offset++];
            decoded.WinnerContenderId = (phaseByte & 0x04) != 0 ? winnerRaw : null;
            decoded.DetectedByCount = span[offset++];

            ushort arc = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;
            decoded.InArcWeapons = arc & 0xF;
            decoded.OutOfArcWeapons = (arc >> 4) & 0xF;
            decoded.DisabledWeapons = (arc >> 8) & 0xF;
            decoded.AllWeaponsOutOfArc = (arc & (1 << 12)) != 0;
            decoded.ContenderPvsMask = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;
            byte waveByte = span[offset++];
            decoded.CurrentWaveIndex = (byte)(waveByte & 0x07);
            decoded.RespawnCutoffReached = (waveByte & 0x80) != 0;
            decoded.NextWaveAtTick = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;

            byte localFlags = span[offset++];
            decoded.LocalAlive = (localFlags & 1) != 0;
            decoded.LocalLifecycle = (ContenderLifecycle)((localFlags >> 1) & 0x03);
            decoded.LocalPodPhase = (OrbitalPodPhase)((localFlags >> 3) & 0x03);
            decoded.LocalIsScrambling = (localFlags & (1 << 5)) != 0;
            decoded.LocalDriveGearState = (byte)((localFlags >> 6) & 0x03);
            decoded.LocalPos = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            decoded.LocalRot = ReadQuatSnorm16(span.Slice(offset)); offset += 8;
            decoded.LocalVel = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            decoded.LocalAngVel = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 4)),
                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset + 8)));
            offset += 12;
            decoded.LocalCoreHp = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset)); offset += 4;
            decoded.LocalMaxThermalRatio = span[offset++] / 255f * 1.5f;
            decoded.LocalHoTRemainingSec = span[offset++] * 0.1f;
            decoded.LocalHoTStatePacked = span[offset++];
            decoded.LocalTargetHoverAltY = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset)) / 32f; offset += 2;
            decoded.AuthoritativeLockedTargetStableId = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)); offset += 2;
            decoded.LockProgressByte = span[offset++];
            decoded.TargetLockFlags = span[offset++];
            decoded.LocalStoredRepairPacked = span[offset++];
            decoded.LocalChassisSwapProgressByte = span[offset++];
            decoded.LocalRepairChannelPacked = span[offset++];

            if (offset >= span.Length) return false;
            int cellCount = span[offset++];
            if (cellCount > 64 || offset + cellCount >= span.Length) return false;
            decoded.LocalCellTempsQuantized = span.Slice(offset, cellCount).ToArray();
            offset += cellCount;

            int mountedCount = span[offset++];
            if (mountedCount > 16 || offset + mountedCount * 2 >= span.Length) return false;
            decoded.LocalMountedTemps = new float[mountedCount];
            decoded.LocalMountedCooldowns = new float[mountedCount];
            decoded.LocalMountedThermalLocked = new bool[mountedCount];
            for (int i = 0; i < mountedCount; i++)
            {
                decoded.LocalMountedTemps[i] = ChassisGrid.AmbientTemp + span[offset++] * 2.0f;
                byte cdPacked = span[offset++];
                decoded.LocalMountedCooldowns[i] = (cdPacked & 0x7F) / 25f;
                decoded.LocalMountedThermalLocked[i] = (cdPacked & 0x80) != 0;
            }

            int contenderCount = span[offset++];
            if (contenderCount > MatchState.ContenderCount || offset + contenderCount * 35 >= span.Length) return false;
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

                decoded.Contenders.Add(new NetContenderState
                {
                    SlotId = slotId,
                    Alive = (flags & 1) != 0,
                    IsHuman = (flags & 2) != 0,
                    Fire = (flags & 4) != 0,
                    Brake = (flags & 8) != 0,
                    Snap = (flags & 16) != 0,
                    Lifecycle = (ContenderLifecycle)((flags >> 5) & 0x03),
                    PodRetroBurn = (flags & 128) != 0,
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
                if (offset + 2 > span.Length) return false;
                byte tag = span[offset++];
                bool isContender = (tag & 0x80) != 0;
                byte entityId = (byte)(tag & 0x7F);
                int legCount = span[offset++];
                if (legCount > 4 || offset + 5 + legCount * 13 > span.Length) return false;
                var snap = new WalkerVisualSnapshot
                {
                    LegCount = legCount,
                    PelvisOffset = new Vector3(
                        DecodeSnorm8(span[offset]) * MaxWirePelvisOffsetM,
                        DecodeSnorm8(span[offset + 1]) * MaxWirePelvisOffsetM,
                        DecodeSnorm8(span[offset + 2]) * MaxWirePelvisOffsetM),
                    LeanPitch = DecodeSnorm8(span[offset + 3]) * MaxWireLeanRad,
                    LeanRoll = DecodeSnorm8(span[offset + 4]) * MaxWireLeanRad
                };
                offset += 5;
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
                decoded.Walkers.Add(new NetWalkerEntry
                {
                    IsContender = isContender,
                    EntityId = entityId,
                    Snapshot = snap
                });
            }

            if (offset >= span.Length) return false;
            int specCount = span[offset++];
            if (offset + specCount * 26 > span.Length) return false;
            for (int i = 0; i < specCount; i++)
            {
                decoded.CombatSpectators.Add(ReadCompactSpectator(span.Slice(offset)));
                offset += 26;
            }

            res = decoded;
            return true;
        }

        public static DecodedCorePvsSnapshot DecodeCorePvs(ReadOnlySpan<byte> span)
        {
            if (!TryDecodeCorePvs(span, out var res))
            {
                throw new InvalidOperationException("Invalid CorePvs snapshot packet.");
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

        public static bool TryDecodeSpectatorOrbitHalf(ReadOnlySpan<byte> span, out DecodedSpectatorOrbitSnapshot res)
        {
            res = null!;
            if (span.Length < 11 || span[0] != (byte)LatestPacketKind.SpectatorOrbitHalf)
            {
                return false;
            }
            int offset = 1;
            var decoded = new DecodedSpectatorOrbitSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            decoded.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            decoded.HalfIndex = span[offset++];
            int count = span[offset++];
            if (offset + count * 26 > span.Length)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                decoded.Spectators.Add(ReadCompactSpectator(span.Slice(offset)));
                offset += 26;
            }
            res = decoded;
            return true;
        }

        public static DecodedSpectatorOrbitSnapshot DecodeSpectatorOrbitHalf(ReadOnlySpan<byte> span)
        {
            if (!TryDecodeSpectatorOrbitHalf(span, out var res))
            {
                throw new InvalidOperationException("Invalid SpectatorOrbitHalf packet.");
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

        public static bool TryDecodeRadarContacts(ReadOnlySpan<byte> span, out DecodedRadarContactsSnapshot res)
        {
            res = null!;
            if (span.Length < 11 || span[0] != (byte)LatestPacketKind.RadarContacts)
            {
                return false;
            }
            int offset = 1;
            var decoded = new DecodedRadarContactsSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)),
            };
            offset += 4;
            decoded.SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset)); offset += 4;
            int cCount = span[offset++];
            if (offset + cCount * 11 >= span.Length)
            {
                return false;
            }
            for (int i = 0; i < cCount; i++)
            {
                decoded.Contenders.Add(ReadRadarContact(span.Slice(offset)));
                offset += 11;
            }
            int sCount = span[offset++];
            if (offset + sCount * 11 > span.Length)
            {
                return false;
            }
            for (int i = 0; i < sCount; i++)
            {
                decoded.Spectators.Add(ReadRadarContact(span.Slice(offset)));
                offset += 11;
            }
            res = decoded;
            return true;
        }

        public static DecodedRadarContactsSnapshot DecodeRadarContacts(ReadOnlySpan<byte> span)
        {
            if (!TryDecodeRadarContacts(span, out var res))
            {
                throw new InvalidOperationException("Invalid RadarContacts packet.");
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

        public static byte[] EncodeDroneSwarmState(
            uint matchGeneration,
            uint snapshotSeq,
            byte pageFlags,
            byte localClearanceAggroByte,
            CameraDroneSwarm swarm,
            ReadOnlySpan<ushort> droneIds)
        {
            int count = Math.Min(droneIds.Length, MaxDroneSwarmRecordsPerPacket);
            byte[] buf = new byte[DroneSwarmHeaderBytes + count * DroneSwarmRecordBytes];
            var span = buf.AsSpan();
            span[0] = (byte)LatestPacketKind.DroneSwarmState;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(1, 4), matchGeneration);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5, 4), snapshotSeq);
            span[9] = pageFlags;
            span[10] = localClearanceAggroByte;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(11, 2), (ushort)swarm.Count);
            span[13] = (byte)count;

            int offset = DroneSwarmHeaderBytes;
            for (int i = 0; i < count; i++)
            {
                WriteCompactCameraDrone(span.Slice(offset, DroneSwarmRecordBytes), swarm, droneIds[i]);
                offset += DroneSwarmRecordBytes;
            }
            return buf;
        }

        public static bool TryDecodeDroneSwarmState(ReadOnlySpan<byte> payload, out DecodedDroneSwarmSnapshot result)
        {
            if (payload.Length < DroneSwarmHeaderBytes || payload[0] != (byte)LatestPacketKind.DroneSwarmState)
            {
                result = null!;
                return false;
            }

            byte entryCount = payload[13];
            int expectedBytes = DroneSwarmHeaderBytes + entryCount * DroneSwarmRecordBytes;
            if (entryCount > MaxDroneSwarmRecordsPerPacket || payload.Length != expectedBytes)
            {
                result = null!;
                return false;
            }

            var res = new DecodedDroneSwarmSnapshot
            {
                MatchGeneration = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4)),
                SnapshotSeq = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(5, 4)),
                PageFlags = payload[9],
                LocalClearanceAggroByte = payload[10],
                TotalActiveCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(11, 2)),
                Drones = new List<NetCameraDroneRecord>(entryCount)
            };

            int offset = DroneSwarmHeaderBytes;
            for (int i = 0; i < entryCount; i++)
            {
                res.Drones.Add(ReadCompactCameraDrone(payload.Slice(offset, DroneSwarmRecordBytes)));
                offset += DroneSwarmRecordBytes;
            }

            result = res;
            return true;
        }

        public static byte[] EncodeInitialDroneSwarmBlob(CameraDroneSwarm swarm)
        {
            int count = swarm.Count;
            byte[] buf = new byte[2 + count * DroneSwarmRecordBytes];
            var span = buf.AsSpan();
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), (ushort)count);
            int offset = 2;
            for (int i = 0; i < count; i++)
            {
                WriteCompactCameraDrone(span.Slice(offset, DroneSwarmRecordBytes), swarm, (ushort)i);
                offset += DroneSwarmRecordBytes;
            }
            return buf;
        }

        public static ushort DecodeInitialDroneSwarmBlob(ReadOnlySpan<byte> blob, List<NetCameraDroneRecord> dest)
        {
            dest.Clear();
            if (blob.Length < 2)
            {
                return 0;
            }
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(0, 2));
            int available = (blob.Length - 2) / DroneSwarmRecordBytes;
            int readCount = Math.Min(count, Math.Min(available, CameraDroneSwarm.MaxCapacity));
            int offset = 2;
            for (int i = 0; i < readCount; i++)
            {
                dest.Add(ReadCompactCameraDrone(blob.Slice(offset, DroneSwarmRecordBytes)));
                offset += DroneSwarmRecordBytes;
            }
            return (ushort)readCount;
        }

        private static void WriteCompactCameraDrone(Span<byte> dst, CameraDroneSwarm swarm, ushort droneId)
        {
            int i = droneId;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(0, 2), droneId);
            short qx = (short)Math.Clamp((int)MathF.Round(Math.Clamp(swarm.PosX[i] / 2048f, -1f, 1f) * 32767f), -32767, 32767);
            ushort qy = (ushort)Math.Clamp((int)MathF.Round(Math.Clamp((swarm.PosY[i] + 64f) / 1024f, 0f, 1f) * 65535f), 0, 65535);
            short qz = (short)Math.Clamp((int)MathF.Round(Math.Clamp(swarm.PosZ[i] / 2048f, -1f, 1f) * 32767f), -32767, 32767);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(2, 2), qx);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), qy);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(6, 2), qz);

            float velScale = (CameraDroneLifecycle)swarm.Lifecycle[i] == CameraDroneLifecycle.Reentry ? 1.0f : 0.35f;
            float invVelScale = 1f / velScale;
            dst[8] = (byte)(sbyte)Math.Clamp((int)MathF.Round(swarm.VelX[i] * invVelScale), -127, 127);
            dst[9] = (byte)(sbyte)Math.Clamp((int)MathF.Round(swarm.VelY[i] * invVelScale), -127, 127);
            dst[10] = (byte)(sbyte)Math.Clamp((int)MathF.Round(swarm.VelZ[i] * invVelScale), -127, 127);

            float normYaw = MatchRules.NormalizeAngle(swarm.Yaw[i]);
            dst[11] = (byte)Math.Clamp((int)MathF.Round(((normYaw + MathF.PI) / MathF.Tau) * 255f), 0, 255);
            dst[12] = (byte)(sbyte)Math.Clamp((int)MathF.Round(Math.Clamp(swarm.Pitch[i] / (MathF.PI * 0.5f), -1f, 1f) * 127f), -127, 127);

            byte flags = (byte)(
                (swarm.Lifecycle[i] & 0x03) |
                ((swarm.Intensity[i] & 0x03) << 2) |
                ((swarm.GetHealthQuarter(i) & 0x03) << 4) |
                (swarm.SpotlightOn[i] != 0 ? 64 : 0));
            dst[13] = flags;
        }

        private static NetCameraDroneRecord ReadCompactCameraDrone(ReadOnlySpan<byte> src)
        {
            ushort droneId = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(0, 2));
            float x = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(2, 2)) / 32767f * 2048f;
            float y = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(4, 2)) / 65535f * 1024f - 64f;
            float z = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(6, 2)) / 32767f * 2048f;
            byte flags = src[13];
            var lifecycle = (CameraDroneLifecycle)(flags & 0x03);
            float velScale = lifecycle == CameraDroneLifecycle.Reentry ? 1.0f : 0.35f;
            float vx = (sbyte)src[8] * velScale;
            float vy = (sbyte)src[9] * velScale;
            float vz = (sbyte)src[10] * velScale;
            float yaw = (src[11] / 255f) * MathF.Tau - MathF.PI;
            float pitch = ((sbyte)src[12] / 127f) * (MathF.PI * 0.5f);
            return new NetCameraDroneRecord
            {
                DroneId = droneId,
                Pos = new Vector3(x, y, z),
                Vel = new Vector3(vx, vy, vz),
                Yaw = yaw,
                Pitch = pitch,
                Lifecycle = lifecycle,
                Intensity = (CameraDroneIntensity)((flags >> 2) & 0x03),
                HealthQuarter = (byte)((flags >> 4) & 0x03),
                SpotlightOn = (flags & 64) != 0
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

        public static bool HasPingMagic(ReadOnlySpan<byte> buf) =>
            buf.Length >= 4 &&
            buf[0] == (byte)'R' &&
            buf[1] == (byte)'T' &&
            buf[2] == (byte)'D' &&
            buf[3] == (byte)'P';

        public static byte[] EncodePing(ulong clientNonce)
        {
            byte[] buf = new byte[PingPacketBytes];
            buf[0] = (byte)'R';
            buf[1] = (byte)'T';
            buf[2] = (byte)'D';
            buf[3] = (byte)'P';
            buf[4] = PingWireVersion;
            buf[5] = PingKindRequest;
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), clientNonce);
            return buf;
        }

        public static bool TryDecodePing(ReadOnlySpan<byte> buf, out ulong clientNonce)
        {
            if (buf.Length < 16 ||
                !HasPingMagic(buf) ||
                buf[4] != PingWireVersion ||
                buf[5] != PingKindRequest)
            {
                clientNonce = 0;
                return false;
            }
            clientNonce = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(8, 8));
            return true;
        }

        public static byte[] EncodePong(in ServerPingSummary summary)
        {
            string rawName = string.IsNullOrWhiteSpace(summary.ServerName) ? "Rust to Dust" : summary.ServerName.Trim();
            Span<byte> utf8Buf = stackalloc byte[48];
            Encoding.UTF8.GetEncoder().Convert(rawName.AsSpan(), utf8Buf, flush: true, out _, out int nameBytes, out _);

            byte[] buf = new byte[27 + nameBytes];
            var span = buf.AsSpan();
            span[0] = (byte)'R';
            span[1] = (byte)'T';
            span[2] = (byte)'D';
            span[3] = (byte)'P';
            span[4] = PingWireVersion;
            span[5] = PingKindResponse;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), summary.ProtocolVersion);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8, 8), summary.ClientNonce);
            span[16] = (byte)summary.MapKind;
            span[17] = summary.Phase switch
            {
                MatchPhase.Completed => 1,
                MatchPhase.Lobby => 2,
                _ => 0
            };
            span[18] = summary.Humans;
            span[19] = summary.MaxHumans;
            span[20] = summary.WaveIndex;
            byte flags = 0;
            if (summary.AcceptingJoin) flags |= 1;
            if (summary.HasPassword) flags |= 2;
            span[21] = flags;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(22, 4), summary.Seed);
            span[26] = (byte)nameBytes;
            if (nameBytes > 0)
            {
                utf8Buf.Slice(0, nameBytes).CopyTo(span.Slice(27));
            }
            return buf;
        }

        public static bool TryDecodePong(ReadOnlySpan<byte> buf, out ServerPingSummary summary)
        {
            if (buf.Length < 27 ||
                !HasPingMagic(buf) ||
                buf[4] != PingWireVersion ||
                buf[5] != PingKindResponse)
            {
                summary = default;
                return false;
            }

            int nameLen = buf[26];
            if (nameLen > 64 || 27 + nameLen > buf.Length)
            {
                summary = default;
                return false;
            }

            ushort proto = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(6, 2));
            ulong nonce = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(8, 8));
            ArenaMapKind mapKind = (ArenaMapKind)buf[16];
            MatchPhase phase = buf[17] switch
            {
                1 => MatchPhase.Completed,
                2 => MatchPhase.Lobby,
                _ => MatchPhase.Active
            };
            byte humans = buf[18];
            byte maxHumans = buf[19];
            byte waveIndex = buf[20];
            byte flags = buf[21];
            int seed = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(22, 4));
            string name = nameLen > 0 ? Encoding.UTF8.GetString(buf.Slice(27, nameLen)) : "Rust to Dust";

            summary = new ServerPingSummary(
                nonce,
                proto,
                mapKind,
                phase,
                humans,
                maxHumans,
                waveIndex,
                AcceptingJoin: (flags & 1) != 0,
                HasPassword: (flags & 2) != 0,
                seed,
                name);
            return true;
        }
    }
}
