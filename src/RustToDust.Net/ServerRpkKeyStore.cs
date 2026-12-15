using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GameCult.Networking.Quic;

namespace RustToDust.Net
{
    /// <summary>
    /// Persists a 32-byte Ed25519 RPK seed for dedicated and listen-host servers
    /// inside a writable state/scar directory (chmod 0600 on Unix).
    /// </summary>
    public static class ServerRpkKeyStore
    {
        public const string DefaultServerFileName = "server_rpk.seed";
        public const string DefaultListenHostFileName = "host_rpk.seed";

        public static byte[] LoadOrCreateSeed(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("RPK seed file path cannot be empty.", nameof(filePath));
            }

            string fullPath = Path.GetFullPath(filePath);
            if (File.Exists(fullPath))
            {
                byte[] existing = LoadExistingSeed(fullPath);
                ValidateSeed(existing);
                return existing;
            }

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] seed = RandomNumberGenerator.GetBytes(QuicRpkIdentity.SeedSize);
            try
            {
                ValidateSeed(seed);
                string tmpPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllBytes(tmpPath, seed);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    File.Move(tmpPath, fullPath, overwrite: true);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }
                return seed;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(seed);
                throw;
            }
        }

        private static byte[] LoadExistingSeed(string fullPath)
        {
            byte[] raw = File.ReadAllBytes(fullPath);
            if (raw.Length == QuicRpkIdentity.SeedSize)
            {
                return raw;
            }

            string text = Encoding.UTF8.GetString(raw).Trim();
            if (text.Length == QuicRpkIdentity.SeedSize * 2)
            {
                byte[] decoded = new byte[QuicRpkIdentity.SeedSize];
                if (TryDecodeHex(text, decoded))
                {
                    return decoded;
                }
            }

            throw new InvalidDataException(
                $"Invalid RPK seed file '{fullPath}': expected {QuicRpkIdentity.SeedSize} raw bytes or 64 hex chars, got {raw.Length} bytes.");
        }

        private static void ValidateSeed(byte[] seed)
        {
            using var identity = QuicRpkIdentity.FromSeed(seed);
            if (!identity.PeerId.IsValid)
            {
                throw new InvalidOperationException("Derived RPK PeerId was invalid.");
            }
        }

        private static bool TryDecodeHex(string hex, byte[] dest)
        {
            if (hex.Length != dest.Length * 2)
            {
                return false;
            }
            for (int i = 0; i < dest.Length; i++)
            {
                if (!TryNibble(hex[i * 2], out int hi) || !TryNibble(hex[i * 2 + 1], out int lo))
                {
                    return false;
                }
                dest[i] = (byte)((hi << 4) | lo);
            }
            return true;
        }

        private static bool TryNibble(char c, out int value)
        {
            if (c >= '0' && c <= '9') { value = c - '0'; return true; }
            if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
            if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
            value = 0;
            return false;
        }
    }
}
