using System;

namespace RustToDust.DirectoryService
{
    public sealed class DirectoryHeartbeatRequest
    {
        public Guid? ServerId { get; set; }
        public string? LeaseToken { get; set; }
        public string Name { get; set; } = "Rust to Dust";
        public string? PublicHost { get; set; }
        public int UdpPort { get; set; }
        public string Map { get; set; } = "desert";
        public int Seed { get; set; } = 42;
        public int Humans { get; set; }
        public int MaxHumans { get; set; } = 12;
        public string Phase { get; set; } = "Active";
        public int Wave { get; set; }
        public int ProtocolVersion { get; set; } = 14;
        public bool HasPassword { get; set; }
        public string? ServerPeerId { get; set; }
        public int PingPort { get; set; }
    }

    public sealed class DirectoryHeartbeatResponse
    {
        public Guid ServerId { get; set; }
        public string LeaseToken { get; set; } = string.Empty;
        public int TtlSeconds { get; set; }
    }

    public sealed class DirectoryServerView
    {
        public Guid ServerId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string PublicHost { get; set; } = string.Empty;
        public int UdpPort { get; set; }
        public string Map { get; set; } = string.Empty;
        public int Seed { get; set; }
        public int Humans { get; set; }
        public int MaxHumans { get; set; }
        public string Phase { get; set; } = string.Empty;
        public int Wave { get; set; }
        public int ProtocolVersion { get; set; }
        public bool HasPassword { get; set; }
        public string? ServerPeerId { get; set; }
        public int PingPort { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }
}
