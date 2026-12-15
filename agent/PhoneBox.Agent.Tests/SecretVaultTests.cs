using PhoneBox.Agent;
using Xunit;

public class SecretVaultTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("keyring", false)]
    [InlineData("hold", false)]
    [InlineData("****3456", false)]
    [InlineData("cur_realkey123456", true)]
    [InlineData("xoxp-real-token", true)]
    public void PlainSecretsAreTheOnesThatAreNeitherBlankNorMasked(string? value, bool plain)
    {
        Assert.Equal(plain, SecretVault.IsPlainSecret(value));
        Assert.Equal(!plain, SecretVault.IsMarkerOrMasked(value));
    }

    [Fact]
    public void MemoryStoreRoundTripsAndClears()
    {
        var store = new MemorySecretStore();
        Assert.True(store.Available);
        Assert.Null(store.Get(SecretNames.CursorApiKey));
        Assert.Null(store.Set(SecretNames.CursorApiKey, "cur_abc"));
        Assert.Equal("cur_abc", store.Get(SecretNames.CursorApiKey));
        Assert.Null(store.Set(SecretNames.CursorApiKey, ""));
        Assert.Null(store.Get(SecretNames.CursorApiKey));
    }

    [Fact]
    public void SessionBusAddressPrefersTheEnvVarThenTheRuntimeDirSocket()
    {
        Assert.Equal("unix:path=/run/user/1000/bus",
            DbusSecretServiceStore.ResolveSessionBusAddress("unix:path=/run/user/1000/bus", "/run/user/1000", _ => false));
        Assert.Equal("unix:path=/run/user/1000/bus",
            DbusSecretServiceStore.ResolveSessionBusAddress("  unix:path=/run/user/1000/bus  ", "/run/user/1000", _ => true));
        Assert.Equal("unix:path=/run/user/42/bus",
            DbusSecretServiceStore.ResolveSessionBusAddress(null, "/run/user/42", p => p == "/run/user/42/bus"));
    }

    [Fact]
    public void UnavailableStoreRefusesAValueAndAllowsAClear()
    {
        var store = new UnavailableSecretStore("No keyring");
        Assert.False(store.Available);
        Assert.Equal("No keyring", store.Set(SecretNames.SlackToken, "xoxp-nope"));
        Assert.Null(store.Set(SecretNames.SlackToken, null));
        Assert.Null(store.Get(SecretNames.SlackToken));
    }
}
