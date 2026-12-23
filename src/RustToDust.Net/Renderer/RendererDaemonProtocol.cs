using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using GameCult.Networking.Quic;
using MessagePack;

namespace RustToDust.Net.Renderer
{
    /// <summary>
    /// Stable identifier for a logical match stream cached by the renderer daemon.
    /// </summary>
    public readonly record struct StreamId(Guid Value)
    {
        // Fixed UUIDv5 namespace for RustToDust renderer streams (RFC 4122).
        private static readonly Guid StreamNamespace = new("6c4d9f10-3a2b-4e8d-9b71-2a5f6c8e1d40");

        public bool IsEmpty => Value == Guid.Empty;

        public static StreamId NewRandom() => new(Guid.NewGuid());

        /// <summary>
        /// Derives a deterministic RFC 4122 UUIDv5 (SHA-1) from <paramref name="name"/>.
        /// </summary>
        public static StreamId FromName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Stream name cannot be null or whitespace.", nameof(name));
            }

            byte[] nsBytes = StreamNamespace.ToByteArray();
            SwapGuidByteOrder(nsBytes);

            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] input = new byte[nsBytes.Length + nameBytes.Length];
            Buffer.BlockCopy(nsBytes, 0, input, 0, nsBytes.Length);
            Buffer.BlockCopy(nameBytes, 0, input, nsBytes.Length, nameBytes.Length);

            byte[] hash = SHA1.HashData(input);
            byte[] guidBytes = new byte[16];
            Buffer.BlockCopy(hash, 0, guidBytes, 0, 16);

            // Version 5 (0101xxxx) and RFC 4122 variant (10xxxxxx)
            guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
            guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);

            SwapGuidByteOrder(guidBytes);
            return new StreamId(new Guid(guidBytes));
        }

        public override string ToString() => Value.ToString("D");

        private static void SwapGuidByteOrder(byte[] bytes)
        {
            (bytes[0], bytes[3]) = (bytes[3], bytes[0]);
            (bytes[1], bytes[2]) = (bytes[2], bytes[1]);
            (bytes[4], bytes[5]) = (bytes[5], bytes[4]);
            (bytes[6], bytes[7]) = (bytes[7], bytes[6]);
        }
    }

    public enum RenderCameraKind : byte
    {
        Chase = 0,
        FreePose = 1,
        PatronDrone = 2
    }

    public enum RenderOverlayMode : byte
    {
        Clean = 0,
        PlayerHud = 1
    }

    public enum RenderOutputFormat : byte
    {
        Png = 0,
        Jpeg = 1,
        RawRgb24 = 2
    }

    public enum RenderStatus : byte
    {
        Ok = 0,
        NeedKeyframe = 1,
        InvalidRequest = 2,
        BusyTimeout = 3,
        InternalError = 4
    }

    [MessagePackObject]
    public sealed class RenderCameraSpec
    {
        public const float DefaultFovDeg = 58f;
        public const float MinFovDeg = 10f;
        public const float MaxFovDeg = 150f;
        public const float MinZoom = 0.25f;
        public const float MaxZoom = 4.0f;

        [Key(0)] public int CameraSlot { get; set; }
        [Key(1)] public RenderCameraKind Kind { get; set; }
        [Key(2)] public int ContenderId { get; set; }
        [Key(3)] public int DroneId { get; set; }
        [Key(4)] public float PosX { get; set; }
        [Key(5)] public float PosY { get; set; }
        [Key(6)] public float PosZ { get; set; }
        [Key(7)] public float LookX { get; set; }
        [Key(8)] public float LookY { get; set; }
        [Key(9)] public float LookZ { get; set; }
        [Key(10)] public float? YawRad { get; set; }
        [Key(11)] public float? PitchRad { get; set; }
        [Key(12)] public float FovDeg { get; set; } = DefaultFovDeg;
        [Key(13)] public float Zoom { get; set; } = 1f;
        [Key(14)] public RenderOverlayMode Overlay { get; set; } = RenderOverlayMode.Clean;
        [Key(15)] public bool ForceTemporalReset { get; set; }

        public static RenderCameraSpec Chase(
            int cameraSlot,
            int contenderId,
            float? yawRad = null,
            float? pitchRad = null,
            float fovDeg = DefaultFovDeg,
            float zoom = 1f,
            RenderOverlayMode overlay = RenderOverlayMode.Clean,
            bool forceTemporalReset = false) =>
            new()
            {
                CameraSlot = cameraSlot,
                Kind = RenderCameraKind.Chase,
                ContenderId = contenderId,
                YawRad = yawRad,
                PitchRad = pitchRad,
                FovDeg = fovDeg,
                Zoom = zoom,
                Overlay = overlay,
                ForceTemporalReset = forceTemporalReset
            };

        public static RenderCameraSpec FreePose(
            int cameraSlot,
            float posX,
            float posY,
            float posZ,
            float lookX,
            float lookY,
            float lookZ,
            float fovDeg = DefaultFovDeg,
            RenderOverlayMode overlay = RenderOverlayMode.Clean,
            bool forceTemporalReset = false) =>
            new()
            {
                CameraSlot = cameraSlot,
                Kind = RenderCameraKind.FreePose,
                PosX = posX,
                PosY = posY,
                PosZ = posZ,
                LookX = lookX,
                LookY = lookY,
                LookZ = lookZ,
                FovDeg = fovDeg,
                Zoom = 1f,
                Overlay = overlay,
                ForceTemporalReset = forceTemporalReset
            };

        public static RenderCameraSpec PatronDrone(
            int cameraSlot,
            int droneId,
            float fovDeg = DefaultFovDeg,
            RenderOverlayMode overlay = RenderOverlayMode.Clean,
            bool forceTemporalReset = false) =>
            new()
            {
                CameraSlot = cameraSlot,
                Kind = RenderCameraKind.PatronDrone,
                DroneId = droneId,
                FovDeg = fovDeg,
                Zoom = 1f,
                Overlay = overlay,
                ForceTemporalReset = forceTemporalReset
            };

        public bool TryValidate(out string? error)
        {
            if (Kind is not (RenderCameraKind.Chase or RenderCameraKind.FreePose or RenderCameraKind.PatronDrone))
            {
                error = $"Unknown RenderCameraKind '{(byte)Kind}'.";
                return false;
            }
            if (Overlay is not (RenderOverlayMode.Clean or RenderOverlayMode.PlayerHud))
            {
                error = $"Unknown RenderOverlayMode '{(byte)Overlay}'.";
                return false;
            }
            if (!float.IsFinite(FovDeg) || FovDeg < MinFovDeg || FovDeg > MaxFovDeg)
            {
                error = $"Camera FovDeg must be finite in [{MinFovDeg}..{MaxFovDeg}], got {FovDeg}.";
                return false;
            }
            if (!float.IsFinite(Zoom) || Zoom < MinZoom || Zoom > MaxZoom)
            {
                error = $"Camera Zoom must be finite in [{MinZoom}..{MaxZoom}], got {Zoom}.";
                return false;
            }
            if (YawRad.HasValue && !float.IsFinite(YawRad.Value))
            {
                error = "Camera YawRad must be finite.";
                return false;
            }
            if (PitchRad.HasValue && !float.IsFinite(PitchRad.Value))
            {
                error = "Camera PitchRad must be finite.";
                return false;
            }
            if (Kind == RenderCameraKind.FreePose)
            {
                if (!float.IsFinite(PosX) || !float.IsFinite(PosY) || !float.IsFinite(PosZ) ||
                    !float.IsFinite(LookX) || !float.IsFinite(LookY) || !float.IsFinite(LookZ))
                {
                    error = "FreePose camera position and look target must be finite.";
                    return false;
                }
            }

            error = null;
            return true;
        }
    }

    [MessagePackObject]
    public sealed class RenderOutputSpec
    {
        public const int MinWidth = 64;
        public const int MaxWidth = 3840;
        public const int MinHeight = 64;
        public const int MaxHeight = 2160;
        public const int MinJpegQuality = 1;
        public const int MaxJpegQuality = 100;
        public const int DefaultJpegQuality = 88;

        [Key(0)] public int Width { get; set; } = 1280;
        [Key(1)] public int Height { get; set; } = 720;
        [Key(2)] public RenderOutputFormat Format { get; set; } = RenderOutputFormat.Png;
        [Key(3)] public int JpegQuality { get; set; } = DefaultJpegQuality;

        public bool TryValidate(out string? error)
        {
            if (Width < MinWidth || Width > MaxWidth || (Width & 1) != 0)
            {
                error = $"Output Width must be an even integer in [{MinWidth}..{MaxWidth}], got {Width}.";
                return false;
            }
            if (Height < MinHeight || Height > MaxHeight || (Height & 1) != 0)
            {
                error = $"Output Height must be an even integer in [{MinHeight}..{MaxHeight}], got {Height}.";
                return false;
            }
            if (Format is not (RenderOutputFormat.Png or RenderOutputFormat.Jpeg or RenderOutputFormat.RawRgb24))
            {
                error = $"Unknown RenderOutputFormat '{(byte)Format}'.";
                return false;
            }
            if (JpegQuality < MinJpegQuality || JpegQuality > MaxJpegQuality)
            {
                error = $"Output JpegQuality must be in [{MinJpegQuality}..{MaxJpegQuality}], got {JpegQuality}.";
                return false;
            }

            error = null;
            return true;
        }
    }

    [MessagePackObject]
    public sealed class RenderBatchRequest
    {
        public const ushort CurrentProtocolVersion = 1;
        public const int MaxCamerasPerBatch = 8;

        [Key(0)] public ushort ProtocolVersion { get; set; } = CurrentProtocolVersion;
        [Key(1)] public Guid StreamId { get; set; }
        [Key(2)] public RenderMatchSnapshotDto Snapshot { get; set; } = null!;
        [Key(3)] public List<RenderCameraSpec> Cameras { get; set; } = new();
        [Key(4)] public RenderOutputSpec Output { get; set; } = new();

        public bool TryValidate(out string? error)
        {
            if (ProtocolVersion != CurrentProtocolVersion)
            {
                error = $"Unsupported ProtocolVersion {ProtocolVersion} (expected {CurrentProtocolVersion}).";
                return false;
            }
            if (StreamId == Guid.Empty)
            {
                error = "StreamId cannot be empty.";
                return false;
            }
            if (Snapshot is null)
            {
                error = "Snapshot cannot be null.";
                return false;
            }
            if (Snapshot.Kind == RenderSnapshotKind.Keyframe && Snapshot.Keyframe is null)
            {
                error = "Keyframe snapshot must include Keyframe payload.";
                return false;
            }
            if (Cameras is null || Cameras.Count < 1 || Cameras.Count > MaxCamerasPerBatch)
            {
                error = $"Cameras must contain between 1 and {MaxCamerasPerBatch} entries.";
                return false;
            }
            for (int i = 0; i < Cameras.Count; i++)
            {
                if (Cameras[i] is null)
                {
                    error = $"Cameras[{i}] cannot be null.";
                    return false;
                }
                if (!Cameras[i].TryValidate(out string? camErr))
                {
                    error = $"Cameras[{i}]: {camErr}";
                    return false;
                }
            }
            if (Output is null)
            {
                error = "Output cannot be null.";
                return false;
            }
            if (!Output.TryValidate(out string? outErr))
            {
                error = outErr;
                return false;
            }
            if (Output.Format == RenderOutputFormat.RawRgb24)
            {
                long rawBytes = (long)Cameras.Count * Output.Width * Output.Height * 3L;
                long maxRawBytes = RenderStreamFraming.MaxMessageBytes - 65536L;
                if (rawBytes > maxRawBytes)
                {
                    error =
                        $"RawRgb24 batch payload ({Cameras.Count}x {Output.Width}x{Output.Height}x3 = {rawBytes} bytes) " +
                        $"exceeds max framed response budget ({maxRawBytes} bytes). Reduce camera count, resolution, or use Png/Jpeg.";
                    return false;
                }
            }

            error = null;
            return true;
        }
    }

    [MessagePackObject]
    public sealed class RenderedFrameDto
    {
        [Key(0)] public int CameraSlot { get; set; }
        [Key(1)] public int Width { get; set; }
        [Key(2)] public int Height { get; set; }
        [Key(3)] public RenderOutputFormat Format { get; set; }
        [Key(4)] public byte[] Payload { get; set; } = Array.Empty<byte>();
        [Key(5)] public float RenderMs { get; set; }
        [Key(6)] public float EncodeMs { get; set; }
    }

    [MessagePackObject]
    public sealed class RenderBatchResponse
    {
        [Key(0)] public RenderStatus Status { get; set; }
        [Key(1)] public string? Error { get; set; }
        [Key(2)] public List<RenderedFrameDto> Frames { get; set; } = new();
        [Key(3)] public float WorldSyncMs { get; set; }
    }

    public static class RendererDaemonCodec
    {
        public static byte[] SerializeRequest(RenderBatchRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return MessagePackSerializer.Serialize(request);
        }

        public static RenderBatchRequest DeserializeRequest(ReadOnlyMemory<byte> payload) =>
            MessagePackSerializer.Deserialize<RenderBatchRequest>(payload);

        public static byte[] SerializeResponse(RenderBatchResponse response)
        {
            ArgumentNullException.ThrowIfNull(response);
            return MessagePackSerializer.Serialize(response);
        }

        public static RenderBatchResponse DeserializeResponse(ReadOnlyMemory<byte> payload) =>
            MessagePackSerializer.Deserialize<RenderBatchResponse>(payload);
    }

    /// <summary>
    /// Fail-closed CultNet QUIC server trust policy builder shared by <c>RendererDaemonHost</c>
    /// and unit tests. Non-loopback binds refuse to start without an explicit client RPK allowlist
    /// or explicit <c>--allow-any-client-rpk-insecure</c> opt-in.
    /// </summary>
    public static class RendererDaemonServerSecurity
    {
        public static QuicTrustPolicy BuildServerTrustPolicy(
            IPAddress listenAddress,
            IReadOnlyList<QuicPeerId>? allowedClientPeers,
            bool allowAnyClientRpkInsecure,
            out bool isLoopbackOpenDevMode)
        {
            ArgumentNullException.ThrowIfNull(listenAddress);
            isLoopbackOpenDevMode = false;

            if (allowedClientPeers is { Count: > 0 })
            {
                for (int i = 0; i < allowedClientPeers.Count; i++)
                {
                    if (!allowedClientPeers[i].IsValid)
                    {
                        throw new ArgumentException($"Allowed client peer at index {i} is not a valid QuicPeerId.", nameof(allowedClientPeers));
                    }
                }
                return QuicTrustPolicy.AllowList(allowedClientPeers);
            }

            if (allowAnyClientRpkInsecure)
            {
                return QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
            }

            if (IPAddress.IsLoopback(listenAddress))
            {
                // Ergonomic local dev on loopback when no allowlist is specified.
                isLoopbackOpenDevMode = true;
                return QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
            }

            throw new InvalidOperationException(
                $"Refusing to bind RendererDaemon on non-loopback address '{listenAddress}' without --allow-client-rpk <64-hex> " +
                "(or explicit --allow-any-client-rpk-insecure).");
        }
    }
}
