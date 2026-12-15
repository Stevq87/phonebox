using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Last-resort store for the Wi-Fi pairing tokens when no OS keyring is available.
/// AES-256-GCM ciphertext in a 0600 sibling file; the wrapping key is derived from
/// this user + machine so config.json never holds plaintext. The same user can still
/// decrypt it (like an unlocked keyring). LAN is turned off while this file is in use.
/// </summary>
internal sealed class LanHoldStore
{
    public const string Marker = "hold";

    private readonly string _path;
    private HoldFile? _cache;

    public LanHoldStore(string configPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".";
        var file = Path.GetFileName(configPath);
        // Production config.json keeps the short sibling name; test files get a unique suffix so they cannot share /tmp/lan-hold.enc.
        _path = Path.Combine(dir, string.Equals(file, "config.json", StringComparison.OrdinalIgnoreCase)
            ? "lan-hold.enc"
            : file + ".lan-hold.enc");
    }

    internal string FilePath => _path;

    public bool HasValues => Read() is { Token.Length: > 0 } or { WebhookToken.Length: > 0 };

    public string? Token => Read()?.Token;
    public string? WebhookToken => Read()?.WebhookToken;
    public bool WasEnabled => Read()?.WasEnabled ?? false;

    public void Save(string? token, string? webhook, bool wasEnabled)
    {
        Write(new HoldFile { Token = token, WebhookToken = webhook, WasEnabled = wasEnabled });
    }

    public void Clear()
    {
        _cache = new HoldFile();
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    private HoldFile? Read()
    {
        if (_cache != null) return _cache;
        if (!File.Exists(_path)) return _cache = new HoldFile();
        try
        {
            var blob = File.ReadAllBytes(_path);
            if (blob.Length < 13) return _cache = new HoldFile();
            var nonce = blob.AsSpan(0, 12);
            var cipher = blob.AsSpan(12);
            var plain = new byte[cipher.Length - 16];
            using var gcm = new AesGcm(WrappingKey(), 16);
            gcm.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);
            _cache = JsonSerializer.Deserialize<HoldFile>(plain) ?? new HoldFile();
            return _cache;
        }
        catch
        {
            return _cache = new HoldFile();
        }
    }

    private void Write(HoldFile data)
    {
        _cache = data;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.SerializeToUtf8Bytes(data);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[json.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(WrappingKey(), 16);
        gcm.Encrypt(nonce, json, cipher, tag);
        var blob = new byte[12 + cipher.Length + 16];
        nonce.CopyTo(blob, 0);
        cipher.CopyTo(blob, 12);
        tag.CopyTo(blob, 12 + cipher.Length);
        var tmp = _path + ".tmp";
        using (var fs = AppPaths.CreatePrivate(tmp))
            fs.Write(blob);
        File.Move(tmp, _path, overwrite: true);
        AppPaths.RestrictToOwner(_path);
    }

    private static byte[] WrappingKey()
    {
        var machine = File.Exists("/etc/machine-id") ? File.ReadAllText("/etc/machine-id").Trim() : Environment.MachineName;
        var material = Encoding.UTF8.GetBytes("PhoneBox.lan-hold.v1|" + Environment.UserName + "|" + machine);
        return SHA256.HashData(material);
    }

    private sealed class HoldFile
    {
        public string? Token { get; set; }
        public string? WebhookToken { get; set; }
        public bool WasEnabled { get; set; }
    }
}
