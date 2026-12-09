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
    public void UnavailableStoreRefusesAValueAndAllowsAClear()
    {
        var store = new UnavailableSecretStore("No keyring");
        Assert.False(store.Available);
        Assert.Equal("No keyring", store.Set(SecretNames.SlackToken, "xoxp-nope"));
        Assert.Null(store.Set(SecretNames.SlackToken, null));
        Assert.Null(store.Get(SecretNames.SlackToken));
    }
}
