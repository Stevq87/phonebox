using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>OS keyring for Slack, Cursor and LAN tokens. config.json stores only the marker <c>keyring</c> (or <c>hold</c> for LAN).</summary>
public interface ISecretStore
{
    bool Available { get; }
    string UnavailableMessage { get; }
    string? Get(string name);
    /// <summary>Stores <paramref name="value"/>, or deletes the entry when it is null or empty. Returns an error, or null.</summary>
    string? Set(string name, string? value);
}

public static class SecretNames
{
    public const string CursorApiKey = "cursor.apiKey";
    public const string SlackToken = "slack.token";
    public const string LanToken = "lan.token";
    public const string LanWebhookToken = "lan.webhookToken";
    public const string Marker = "keyring";
    public const string HoldMarker = "hold";
}

public static class SecretVault
{
    /// <summary>Per-config-file store: DPAPI files next to config.json on Windows; Secret Service / Keychain elsewhere.</summary>
    public static ISecretStore ForConfig(string configPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? AppPaths.ConfigDir;
        if (OperatingSystem.IsWindows()) return new DpapiSecretStore(Path.Combine(dir, "secrets"));
        if (OperatingSystem.IsLinux()) return new LinuxSecretStore();
        if (OperatingSystem.IsMacOS()) return new MacKeychainStore();
        return new UnavailableSecretStore("This operating system has no supported secret store. PhoneBox will not write API keys to config.json.");
    }

    public static bool IsMarkerOrMasked(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || value == SecretNames.Marker
        || value == SecretNames.HoldMarker
        || value.StartsWith("****", StringComparison.Ordinal);

    public static bool IsPlainSecret(string? value) => !IsMarkerOrMasked(value);
}

/// <summary>In-memory store for tests. Never used by the running agent.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);
    public bool Available => true;
    public string UnavailableMessage => "";
    public string? Get(string name) => _data.TryGetValue(name, out var v) ? v : null;
    public string? Set(string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) _data.Remove(name);
        else _data[name] = value;
        return null;
    }
}

public sealed class UnavailableSecretStore(string message) : ISecretStore
{
    public bool Available => false;
    public string UnavailableMessage => message;
    public string? Get(string name) => null;
    public string? Set(string name, string? value) =>
        string.IsNullOrEmpty(value) ? null : message;
}

/// <summary>Windows DPAPI (CurrentUser). Ciphertext lives in a sibling <c>secrets/</c> folder, never in config.json.</summary>
internal sealed class DpapiSecretStore(string dir) : ISecretStore
{
    private static readonly byte[] Entropy = "PhoneBox.secrets.v1"u8.ToArray();

    public bool Available => OperatingSystem.IsWindows();
    public string UnavailableMessage => "Windows DPAPI is not available.";

    public string? Get(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var path = FilePath(name);
        if (!File.Exists(path)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException) { return null; }
    }

    public string? Set(string name, string? value)
    {
        if (!OperatingSystem.IsWindows()) return UnavailableMessage;
        var path = FilePath(name);
        try
        {
            if (string.IsNullOrEmpty(value))
            {
                if (File.Exists(path)) File.Delete(path);
                return null;
            }
            Directory.CreateDirectory(dir);
            var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) { return "Could not store the secret with Windows DPAPI: " + ex.Message; }
    }

    private string FilePath(string name)
    {
        foreach (var c in name)
            if (c is not ('.' or '-' or '_') && !char.IsAsciiLetterOrDigit(c))
                throw new ArgumentException("Invalid secret name.", nameof(name));
        return Path.Combine(dir, name);
    }
}

internal interface IReprobeSecretStore
{
    bool ProbeNow();
}

/// <summary>Linux: D-Bus Secret Service first (GNOME Keyring without secret-tool), then the secret-tool CLI.</summary>
internal sealed class LinuxSecretStore : ISecretStore, IReprobeSecretStore
{
    private readonly DbusSecretServiceStore _dbus = new();
    private readonly LibsecretCliStore _cli = new();

    private ISecretStore Inner => _dbus.Available ? _dbus : _cli;

    public bool Available => _dbus.Available || _cli.Available;
    public bool ProbeNow() => _dbus.ProbeNow() || _cli.Available;
    public string UnavailableMessage =>
        Available ? ""
        : !string.IsNullOrEmpty(_dbus.UnavailableMessage) ? _dbus.UnavailableMessage
        : _cli.UnavailableMessage;
    public string? Get(string name) => Inner.Get(name);
    public string? Set(string name, string? value) => Inner.Set(name, value);
}

/// <summary>Linux Secret Service via <c>secret-tool</c>, used only when the D-Bus client cannot open a session.</summary>
internal sealed class LibsecretCliStore : ISecretStore
{
    private readonly string? _tool = ToolProcess.Find("secret-tool");

    public bool Available => _tool != null;
    public string UnavailableMessage =>
        "No Secret Service keyring (GNOME Keyring or KWallet). PhoneBox will not store API keys in config.json.";

    public string? Get(string name)
    {
        if (_tool is null) return null;
        try
        {
            var r = Run(_tool, ["lookup", "application", "phonebox", "name", name], stdin: null);
            return r.ExitCode == 0 && r.Output.Length > 0 ? r.Output.TrimEnd('\n', '\r') : null;
        }
        catch { return null; }
    }

    public string? Set(string name, string? value)
    {
        if (_tool is null) return UnavailableMessage;
        try
        {
            if (string.IsNullOrEmpty(value))
            {
                Run(_tool, ["clear", "application", "phonebox", "name", name], stdin: null);
                return null;
            }
            var r = Run(_tool, ["store", "--label", "PhoneBox " + name, "application", "phonebox", "name", name], value);
            return r.ExitCode == 0 ? null : UnavailableMessage + (r.Error.Length > 0 ? " (" + r.Error.Trim() + ")" : "");
        }
        catch (Exception ex) { return UnavailableMessage + " (" + ex.Message + ")"; }
    }

    private static ToolProcess.Result Run(string tool, IReadOnlyList<string> args, string? stdin)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardInput = stdin != null };
        foreach (var a in args) start.ArgumentList.Add(a);
        if (stdin is null)
            return ToolProcess.RunAsync(start, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        using var p = Process.Start(start) ?? throw new IOException("Could not start secret-tool");
        p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        if (!p.WaitForExit(5000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("secret-tool timed out");
        }
        return new ToolProcess.Result(p.ExitCode, p.StandardOutput.ReadToEnd(), p.StandardError.ReadToEnd());
    }
}

/// <summary>macOS Keychain via the <c>security</c> tool. Fails closed if Keychain is unavailable.</summary>
internal sealed class MacKeychainStore : ISecretStore
{
    private const string Service = "net.oxog.phonebox";
    private readonly string? _tool = OperatingSystem.IsMacOS() ? ToolProcess.Find("security") : null;

    public bool Available => _tool != null;
    public string UnavailableMessage =>
        "macOS Keychain is not available. PhoneBox will not store API keys in config.json.";

    public string? Get(string name)
    {
        if (_tool is null) return null;
        try
        {
            var r = ToolProcess.RunAsync(Info(_tool, ["find-generic-password", "-s", Service, "-a", name, "-w"]),
                TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
            return r.ExitCode == 0 && r.Output.Length > 0 ? r.Output.TrimEnd('\n', '\r') : null;
        }
        catch { return null; }
    }

    public string? Set(string name, string? value)
    {
        if (_tool is null) return UnavailableMessage;
        try
        {
            if (string.IsNullOrEmpty(value))
            {
                ToolProcess.RunAsync(Info(_tool, ["delete-generic-password", "-s", Service, "-a", name]),
                    TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
                return null;
            }
            // -U updates if present. The password is passed as an argument; the Keychain itself holds it afterwards.
            var r = ToolProcess.RunAsync(Info(_tool, ["add-generic-password", "-U", "-s", Service, "-a", name, "-l", "PhoneBox " + name, "-w", value]),
                TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
            return r.ExitCode == 0 ? null : UnavailableMessage + (r.Error.Length > 0 ? " (" + r.Error.Trim() + ")" : "");
        }
        catch (Exception ex) { return UnavailableMessage + " (" + ex.Message + ")"; }
    }

    private static ProcessStartInfo Info(string tool, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(tool);
        foreach (var a in args) start.ArgumentList.Add(a);
        return start;
    }
}
