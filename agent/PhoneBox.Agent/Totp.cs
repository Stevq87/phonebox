using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace PhoneBox.Agent;

/// <summary>RFC 6238 TOTP (HMAC-SHA1) used by Google Authenticator. Secrets never leave this class as codes only.</summary>
public static class Totp
{
    public sealed record AccountView(string Id, string Label, string? Issuer, string Code, int Digits, int Period, int Remaining);

    /// <summary>Codes for the panel: label and the current digits only — the Base32 secret stays on this computer.</summary>
    public static IReadOnlyList<AccountView> Snapshot(IEnumerable<TotpAccount> accounts, DateTimeOffset? now = null)
    {
        var t = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var list = new List<AccountView>();
        foreach (var a in accounts)
        {
            if (string.IsNullOrWhiteSpace(a.Secret) || string.IsNullOrWhiteSpace(a.Id)) continue;
            if (!TryCode(a.Secret, t, a.Digits, a.Period, out var code, out var remaining)) continue;
            list.Add(new AccountView(a.Id, string.IsNullOrWhiteSpace(a.Label) ? "Account" : a.Label, a.Issuer, code, a.Digits, a.Period, remaining));
        }
        return list;
    }

    public static bool TryCode(string secret, long unixSeconds, int digits, int period, out string code, out int remaining)
    {
        code = "";
        remaining = 0;
        digits = digits is < 6 or > 8 ? 6 : digits;
        period = period is < 10 or > 120 ? 30 : period;
        if (!TryDecodeSecret(secret, out var key) || key.Length == 0) return false;
        var counter = unixSeconds / period;
        remaining = (int)(period - unixSeconds % period);
        if (remaining == 0) remaining = period;
        Span<byte> msg = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(msg, (ulong)counter);
        var hash = HMACSHA1.HashData(key, msg);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var mod = digits switch { 7 => 10_000_000, 8 => 100_000_000, _ => 1_000_000 };
        code = (binary % mod).ToString($"D{digits}", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Accepts a Base32 secret or an <c>otpauth://totp/...</c> URI (Google Authenticator export / setup link).</summary>
    public static bool TryApplyInput(string? raw, TotpAccount dest)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            return TryParseUri(s, dest);
        dest.Secret = NormalizeSecret(s);
        return dest.Secret.Length > 0;
    }

    internal static bool TryParseUri(string uri, TotpAccount dest)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !u.Scheme.Equals("otpauth", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!u.Host.Equals("totp", StringComparison.OrdinalIgnoreCase)) return false;
        var qs = ParseQuery(u.Query);
        if (!qs.TryGetValue("secret", out var secret) || string.IsNullOrWhiteSpace(secret)) return false;
        dest.Secret = NormalizeSecret(secret);
        if (qs.TryGetValue("issuer", out var issuer) && !string.IsNullOrWhiteSpace(issuer)) dest.Issuer = issuer.Trim();
        if (qs.TryGetValue("digits", out var d) && int.TryParse(d, out var digits)) dest.Digits = digits;
        if (qs.TryGetValue("period", out var p) && int.TryParse(p, out var period)) dest.Period = period;
        var label = Uri.UnescapeDataString(u.AbsolutePath.Trim('/'));
        var colon = label.IndexOf(':');
        if (colon > 0)
        {
            dest.Issuer ??= label[..colon].Trim();
            dest.Label = label[(colon + 1)..].Trim();
        }
        else if (!string.IsNullOrWhiteSpace(label) && string.IsNullOrWhiteSpace(dest.Label))
            dest.Label = label.Trim();
        return dest.Secret.Length > 0;
    }

    internal static string NormalizeSecret(string s)
    {
        var chars = s.Where(c => c is not (' ' or '-' or '\t' or '\n' or '\r')).ToArray();
        return new string(chars).ToUpperInvariant();
    }

    internal static bool TryDecodeSecret(string secret, out byte[] key)
    {
        key = [];
        var s = NormalizeSecret(secret).TrimEnd('=');
        if (s.Length == 0) return false;
        var bits = 0;
        var acc = 0;
        var bytes = new List<byte>(s.Length * 5 / 8 + 1);
        foreach (var c in s)
        {
            var v = Value(c);
            if (v < 0) return false;
            acc = (acc << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((acc >> bits) & 0xff));
            }
        }
        key = [.. bytes];
        return key.Length > 0;
    }

    private static int Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= '2' and <= '7' => c - '2' + 26,
        >= 'a' and <= 'z' => c - 'a',
        _ => -1,
    };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var q = query.StartsWith('?') ? query[1..] : query;
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(part[..eq]);
            var v = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            d[k] = v;
        }
        return d;
    }
}
