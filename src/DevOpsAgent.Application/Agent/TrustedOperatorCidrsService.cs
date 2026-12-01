using System.Net;
using System.Net.Sockets;
using DevOpsAgent.Application.Abstractions;

namespace DevOpsAgent.Application.Agent;

/// <summary>
/// Persists owner-defined trusted IP addresses and CIDR ranges (such as VPN exit IPs and WireGuard/OpenVPN subnets)
/// so <see cref="BanTargetGuard"/> refuses <c>block_ip</c> targeting the operator even before an authenticated request arrives.
/// </summary>
public sealed class TrustedOperatorCidrsService(IAppSettingRepository settings)
{
    public const string SettingKey = "agent.trusted-operator-cidrs";

    public async Task<string> GetRawAsync(CancellationToken cancellationToken) =>
        (await settings.GetAsync(SettingKey, cancellationToken)) ?? string.Empty;

    public async Task<IReadOnlyList<TrustedCidr>> ListAsync(CancellationToken cancellationToken)
    {
        var raw = await GetRawAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return TryParseAll(raw, out var parsed, out _) ? parsed : [];
    }

    public async Task<string> SaveAsync(string raw, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (!TryParseAll(raw, out var parsed, out var error))
            throw new ArgumentException(error, nameof(raw));

        var canonical = string.Join('\n', parsed.Select(item => item.Canonical));
        await settings.SetAsync(SettingKey, canonical, cancellationToken);
        return canonical;
    }

    public async Task<bool> ContainsAsync(IPAddress address, CancellationToken cancellationToken)
    {
        var normalized = Normalize(address);
        var entries = await ListAsync(cancellationToken);
        return entries.Any(entry => entry.Contains(normalized));
    }

    public static bool TryParseAll(string raw, out IReadOnlyList<TrustedCidr> cidrs, out string? error)
    {
        var tokens = raw.Split(['\r', '\n', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<TrustedCidr>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            if (!TryParseSingle(token, out var parsed))
            {
                cidrs = [];
                error = $"Invalid IP or CIDR range '{token}'. Use e.g. 203.0.113.10 or 10.8.0.0/24.";
                return false;
            }

            if (seen.Add(parsed.Canonical)) list.Add(parsed);
        }

        cidrs = list;
        error = null;
        return true;
    }

    private static bool TryParseSingle(string token, out TrustedCidr cidr)
    {
        var slash = token.IndexOf('/');
        if (slash < 0)
        {
            if (!IPAddress.TryParse(token, out var ip))
            {
                cidr = default;
                return false;
            }
            var normalized = Normalize(ip);
            var prefix = normalized.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            cidr = new TrustedCidr(normalized, prefix, normalized.ToString());
            return true;
        }

        var addrPart = token[..slash];
        var prefixPart = token[(slash + 1)..];
        if (!IPAddress.TryParse(addrPart, out var baseIp) || !int.TryParse(prefixPart, out var prefixLen))
        {
            cidr = default;
            return false;
        }

        var norm = Normalize(baseIp);
        var maxPrefix = norm.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLen < 0 || prefixLen > maxPrefix)
        {
            cidr = default;
            return false;
        }

        var masked = Mask(norm, prefixLen);
        cidr = new TrustedCidr(masked, prefixLen, $"{masked}/{prefixLen}");
        return true;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress Mask(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;
        for (var i = fullBytes; i < bytes.Length; i++)
        {
            if (i == fullBytes && remainingBits > 0)
            {
                var mask = (byte)(0xFF << (8 - remainingBits));
                bytes[i] = (byte)(bytes[i] & mask);
            }
            else
            {
                bytes[i] = 0;
            }
        }
        return new IPAddress(bytes);
    }

    public readonly record struct TrustedCidr(IPAddress Network, int PrefixLength, string Canonical)
    {
        public bool Contains(IPAddress candidate)
        {
            var norm = Normalize(candidate);
            if (norm.AddressFamily != Network.AddressFamily) return false;

            var netBytes = Network.GetAddressBytes();
            var candBytes = norm.GetAddressBytes();
            var fullBytes = PrefixLength / 8;
            var remainingBits = PrefixLength % 8;

            for (var i = 0; i < fullBytes; i++)
            {
                if (netBytes[i] != candBytes[i]) return false;
            }

            if (remainingBits > 0)
            {
                var mask = (byte)(0xFF << (8 - remainingBits));
                if ((netBytes[fullBytes] & mask) != (candBytes[fullBytes] & mask)) return false;
            }

            return true;
        }
    }
}
