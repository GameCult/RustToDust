using System;
using System.Globalization;
using System.Net;
using GameCult.Networking.Quic;

namespace RustToDust.Net
{
    public readonly record struct ParsedEndpointPin(
        string Host,
        int Port,
        QuicPeerId? PinnedPeerId,
        string CanonicalHostKey);

    /// <summary>
    /// Parses <c>host</c>, <c>host:port</c>, <c>host:port@&lt;64-hex-peerId&gt;</c>,
    /// and <c>[ipv6]:port@&lt;64-hex-peerId&gt;</c> URIs, rejecting malformed <c>@pins</c> fail-closed.
    /// </summary>
    public static class EndpointPinParser
    {
        public static ParsedEndpointPin Parse(string endpointText, int defaultPort = 3076)
        {
            if (!TryParse(endpointText, defaultPort, out var parsed, out string? error))
            {
                throw new FormatException(error ?? $"Invalid endpoint '{endpointText}'.");
            }
            return parsed;
        }

        public static bool TryParse(
            string? endpointText,
            int defaultPort,
            out ParsedEndpointPin parsed,
            out string? error)
        {
            parsed = default;
            if (defaultPort is < 1 or > 65535)
            {
                error = $"Invalid default port {defaultPort}.";
                return false;
            }

            string trimmed = (endpointText ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                error = "Server endpoint cannot be empty.";
                return false;
            }

            string hostPortPart = trimmed;
            QuicPeerId? pinnedPeerId = null;

            int atIdx = trimmed.IndexOf('@');
            if (atIdx >= 0)
            {
                if (trimmed.IndexOf('@', atIdx + 1) >= 0)
                {
                    error = "Endpoint may contain at most one '@<peerId>' suffix.";
                    return false;
                }

                hostPortPart = trimmed[..atIdx].Trim();
                string pinPart = trimmed[(atIdx + 1)..].Trim();
                if (string.IsNullOrEmpty(hostPortPart))
                {
                    error = "Host cannot be empty before '@<peerId>'.";
                    return false;
                }
                if (!QuicPeerId.TryParse(pinPart, out var parsedPin))
                {
                    error = "Malformed '@<peerId>' pin (expected 64 hexadecimal characters).";
                    return false;
                }
                pinnedPeerId = parsedPin;
            }

            string host;
            int port = defaultPort;

            if (hostPortPart.StartsWith('['))
            {
                int closeBracket = hostPortPart.IndexOf(']');
                if (closeBracket <= 1)
                {
                    error = $"Malformed bracketed IPv6 endpoint '{endpointText}'.";
                    return false;
                }

                string inner = hostPortPart[1..closeBracket].Trim();
                if (!IPAddress.TryParse(inner, out var ipv6))
                {
                    error = $"Invalid IPv6 address '[{inner}]'.";
                    return false;
                }
                host = ipv6.ToString();

                string remainder = hostPortPart[(closeBracket + 1)..].Trim();
                if (!string.IsNullOrEmpty(remainder))
                {
                    if (!remainder.StartsWith(':') ||
                        !int.TryParse(remainder[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
                        port is < 1 or > 65535)
                    {
                        error = $"Invalid port in endpoint '{endpointText}'.";
                        return false;
                    }
                }
            }
            else
            {
                int firstColon = hostPortPart.IndexOf(':');
                int lastColon = hostPortPart.LastIndexOf(':');
                if (firstColon >= 0 && firstColon == lastColon)
                {
                    host = hostPortPart[..firstColon].Trim();
                    string portStr = hostPortPart[(firstColon + 1)..].Trim();
                    if (string.IsNullOrEmpty(host))
                    {
                        error = $"Missing host in endpoint '{endpointText}'.";
                        return false;
                    }
                    if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
                        port is < 1 or > 65535)
                    {
                        error = $"Invalid port in endpoint '{endpointText}'.";
                        return false;
                    }
                }
                else if (firstColon >= 0)
                {
                    if (!IPAddress.TryParse(hostPortPart, out var rawIpv6))
                    {
                        error = $"Invalid IPv6 or port syntax in endpoint '{endpointText}'.";
                        return false;
                    }
                    host = rawIpv6.ToString();
                }
                else
                {
                    host = hostPortPart;
                }
            }

            if (string.IsNullOrWhiteSpace(host))
            {
                error = "Host cannot be empty.";
                return false;
            }

            string canonicalKey = KnownHostsStore.CanonicalKey(host, port);
            parsed = new ParsedEndpointPin(host, port, pinnedPeerId, canonicalKey);
            error = null;
            return true;
        }
    }
}
