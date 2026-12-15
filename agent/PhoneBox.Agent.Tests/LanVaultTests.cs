using PhoneBox.Agent;
using Xunit;

/// <summary>
/// LAN pairing tokens go to the OS keyring (or the encrypted hold file). config.json never keeps plaintext,
/// and the current pairing value is never deleted just because a keyring is missing.
/// </summary>
public class LanVaultTests
{
    private static (string Path, string Dir) TempConfig(string json)
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-lan-").FullName;
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return (path, dir);
    }

    [Fact]
    public void PlaintextLanTokensMoveToTheKeyringAndStayTheSame()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            var vault = new MemorySecretStore();
            var store = new ConfigStore(path, vault);
            var c = store.Get();
            Assert.Equal("pair-token-keep-me-aaaa", c.Lan.Token);
            Assert.Equal("hook-token-keep-me-bbbb", c.Lan.WebhookToken);
            Assert.True(c.Lan.Enabled);
            Assert.Null(c.Lan.VaultNotice);

            var disk = File.ReadAllText(path);
            Assert.DoesNotContain("pair-token-keep-me-aaaa", disk);
            Assert.DoesNotContain("hook-token-keep-me-bbbb", disk);
            Assert.Contains("\"token\": \"keyring\"", disk);
            Assert.Contains("\"webhookToken\": \"keyring\"", disk);
            Assert.Equal("pair-token-keep-me-aaaa", vault.Get(SecretNames.LanToken));
            Assert.False(File.Exists(Path.Combine(dir, "lan-hold.enc")));
            Assert.Equal("****aaaa", c.ToSettingsView().Lan.Token);
            Assert.Equal("****bbbb", c.ToSettingsView().Lan.WebhookToken);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MissingKeyringDisablesLanButKeepsTheTokenInTheHoldFile()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            var store = new ConfigStore(path, new UnavailableSecretStore("No keyring"));
            var c = store.Get();
            Assert.Equal("pair-token-keep-me-aaaa", c.Lan.Token);
            Assert.Equal("hook-token-keep-me-bbbb", c.Lan.WebhookToken);
            Assert.False(c.Lan.Enabled);
            Assert.Contains("no OS keyring", c.Lan.VaultNotice);

            var disk = File.ReadAllText(path);
            Assert.DoesNotContain("pair-token-keep-me-aaaa", disk);
            Assert.DoesNotContain("hook-token-keep-me-bbbb", disk);
            Assert.Contains("\"token\": \"hold\"", disk);
            Assert.Contains("\"webhookToken\": \"hold\"", disk);
            Assert.Contains("\"enabled\": false", disk);

            var holdPath = Path.Combine(dir, "lan-hold.enc");
            Assert.True(File.Exists(holdPath));
            var holdBytes = File.ReadAllBytes(holdPath);
            Assert.DoesNotContain("pair-token-keep-me-aaaa", System.Text.Encoding.UTF8.GetString(holdBytes));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(holdPath));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void HoldFilePromotesToTheKeyringAndRestoresLanEnabled()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            _ = new ConfigStore(path, new UnavailableSecretStore("No keyring")).Get();
            Assert.True(File.Exists(Path.Combine(dir, "lan-hold.enc")));

            var vault = new MemorySecretStore();
            var store = new ConfigStore(path, vault);
            var c = store.Get();
            Assert.Equal("pair-token-keep-me-aaaa", c.Lan.Token);
            Assert.Equal("hook-token-keep-me-bbbb", c.Lan.WebhookToken);
            Assert.True(c.Lan.Enabled);
            Assert.Null(c.Lan.VaultNotice);
            Assert.False(File.Exists(Path.Combine(dir, "lan-hold.enc")));

            var disk = File.ReadAllText(path);
            Assert.Contains("\"token\": \"keyring\"", disk);
            Assert.DoesNotContain("pair-token-keep-me-aaaa", disk);
            Assert.Equal("pair-token-keep-me-aaaa", vault.Get(SecretNames.LanToken));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void EmptyLanTokenOnSaveRegeneratesAndMaskedValueIsKept()
    {
        var (path, dir) = TempConfig("{}");
        try
        {
            var vault = new MemorySecretStore();
            var store = new ConfigStore(path, vault);
            Assert.Null(store.Save("""{ "lan": { "enabled": true, "token": "first-token-value-1111", "webhookToken": "first-hook-value-2222" } }"""));
            var first = store.Get().Lan.Token;
            var firstHook = store.Get().Lan.WebhookToken;
            Assert.Equal("first-token-value-1111", first);

            var masked = store.Get().ToSettingsView();
            Assert.Null(store.Save($$"""{ "lan": { "enabled": true, "token": "{{masked.Lan.Token}}", "webhookToken": "{{masked.Lan.WebhookToken}}" } }"""));
            Assert.Equal(first, store.Get().Lan.Token);
            Assert.Equal(firstHook, store.Get().Lan.WebhookToken);

            Assert.Null(store.Save("""{ "lan": { "enabled": true, "token": "", "webhookToken": "****2222" } }"""));
            var next = store.Get().Lan.Token;
            Assert.False(string.IsNullOrEmpty(next));
            Assert.NotEqual(first, next);
            Assert.Equal(firstHook, store.Get().Lan.WebhookToken);
            Assert.DoesNotContain(first!, File.ReadAllText(path));
            Assert.DoesNotContain(next, File.ReadAllText(path));
            Assert.Equal(next, vault.Get(SecretNames.LanToken));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WaitForSecretStoreKeepsThePairingTokenAndEnablesLanOnceTheKeyringAnswers()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            var vault = new DelayedSecretStore { FailuresLeft = 3 };
            var store = new ConfigStore(path, vault);
            Assert.True(store.WaitForSecretStore(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), _ => { }));
            var c = store.Get();
            Assert.Equal("pair-token-keep-me-aaaa", c.Lan.Token);
            Assert.True(c.Lan.Enabled);
            Assert.Null(c.Lan.VaultNotice);
            Assert.False(File.Exists(Path.Combine(dir, "lan-hold.enc")));
            Assert.Contains("\"token\": \"keyring\"", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void KeyringAppearingLaterInTheSameProcessPromotesTheHoldFile()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            var vault = new DelayedSecretStore { FailuresLeft = 5 };
            var store = new ConfigStore(path, vault);
            var first = store.Get();
            Assert.False(first.Lan.Enabled);
            Assert.Equal("pair-token-keep-me-aaaa", first.Lan.Token);
            Assert.True(File.Exists(Path.Combine(dir, "lan-hold.enc")));

            vault.FailuresLeft = 0;
            var second = store.Get();
            Assert.True(second.Lan.Enabled);
            Assert.Equal("pair-token-keep-me-aaaa", second.Lan.Token);
            Assert.Equal("hook-token-keep-me-bbbb", second.Lan.WebhookToken);
            Assert.False(File.Exists(Path.Combine(dir, "lan-hold.enc")));
            Assert.Contains("\"token\": \"keyring\"", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void KeyringThatRejectsSetStillKeepsTheTokenInTheHoldFile()
    {
        var (path, dir) = TempConfig("""
        { "lan": { "enabled": true, "port": 8766, "token": "pair-token-keep-me-aaaa", "webhookToken": "hook-token-keep-me-bbbb" } }
        """);
        try
        {
            var store = new ConfigStore(path, new BrokenSetSecretStore("CreateItem invalid args"));
            var c = store.Get();
            Assert.Equal("pair-token-keep-me-aaaa", c.Lan.Token);
            Assert.False(c.Lan.Enabled);
            Assert.DoesNotContain("pair-token-keep-me-aaaa", File.ReadAllText(path));
            Assert.Contains("\"token\": \"hold\"", File.ReadAllText(path));
            Assert.True(File.Exists(Path.Combine(dir, "lan-hold.enc")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void HoldFileRoundTripsTheSameTokens()
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-hold-").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            var hold = new LanHoldStore(path);
            hold.Save("tok-aaaa", "hook-bbbb", wasEnabled: true);
            var again = new LanHoldStore(path);
            Assert.Equal("tok-aaaa", again.Token);
            Assert.Equal("hook-bbbb", again.WebhookToken);
            Assert.True(again.WasEnabled);
            Assert.True(again.HasValues);
            var bytes = File.ReadAllBytes(hold.FilePath);
            Assert.DoesNotContain("tok-aaaa", System.Text.Encoding.UTF8.GetString(bytes));
        }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>Becomes available after <see cref="FailuresLeft"/> probes. Used to model GNOME Keyring starting after the agent.</summary>
internal sealed class DelayedSecretStore : ISecretStore, IReprobeSecretStore
{
    private readonly MemorySecretStore _inner = new();
    public int FailuresLeft;
    public bool ProbeNow()
    {
        if (FailuresLeft > 0) { FailuresLeft--; return false; }
        return true;
    }
    public bool Available => FailuresLeft <= 0;
    public string UnavailableMessage => Available ? "" : "not yet";
    public string? Get(string name) => _inner.Get(name);
    public string? Set(string name, string? value) => _inner.Set(name, value);
}

internal sealed class BrokenSetSecretStore(string error) : ISecretStore
{
    public bool Available => true;
    public string UnavailableMessage => error;
    public string? Get(string name) => null;
    public string? Set(string name, string? value) => string.IsNullOrEmpty(value) ? null : error;
}
