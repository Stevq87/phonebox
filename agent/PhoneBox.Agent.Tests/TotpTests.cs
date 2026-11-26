using PhoneBox.Agent;
using Xunit;

public class TotpTests
{
    // RFC 6238 Appendix B, HMAC-SHA1, 6 digits. Secret is ASCII "12345678901234567890".
    private const string RfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1111111111, "050471")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Rfc6238Sha1Vectors(long unix, string expected)
    {
        Assert.True(Totp.TryCode(RfcSecret, unix, 6, 30, out var code, out var remaining));
        Assert.Equal(expected, code);
        Assert.InRange(remaining, 1, 30);
    }

    [Fact]
    public void RemainingIsPeriodWhenTheCounterRolls()
    {
        Assert.True(Totp.TryCode(RfcSecret, 0, 6, 30, out _, out var remaining));
        Assert.Equal(30, remaining);
        Assert.True(Totp.TryCode(RfcSecret, 30, 6, 30, out _, out remaining));
        Assert.Equal(30, remaining);
        Assert.True(Totp.TryCode(RfcSecret, 59, 6, 30, out _, out remaining));
        Assert.Equal(1, remaining);
    }

    [Fact]
    public void SnapshotOmitsTheSecret()
    {
        var views = Totp.Snapshot([new TotpAccount { Id = "gh", Label = "GitHub", Issuer = "GitHub", Secret = RfcSecret }],
            DateTimeOffset.FromUnixTimeSeconds(59));
        var one = Assert.Single(views);
        Assert.Equal("gh", one.Id);
        Assert.Equal("GitHub", one.Label);
        Assert.Equal("287082", one.Code);
        Assert.DoesNotContain(RfcSecret, one.Code);
    }

    [Fact]
    public void OtpauthUriFillsLabelIssuerAndSecret()
    {
        var a = new TotpAccount();
        Assert.True(Totp.TryApplyInput("otpauth://totp/GitHub:octocat?secret=JBSWY3DPEHPK3PXP&issuer=GitHub&digits=6&period=30", a));
        Assert.Equal("octocat", a.Label);
        Assert.Equal("GitHub", a.Issuer);
        Assert.Equal("JBSWY3DPEHPK3PXP", a.Secret);
        Assert.Equal(6, a.Digits);
        Assert.Equal(30, a.Period);
    }

    [Fact]
    public void SpacesAndLowercaseSecretsAreNormalized()
    {
        var a = new TotpAccount();
        Assert.True(Totp.TryApplyInput("jbsw y3dp ehpk 3pxp", a));
        Assert.Equal("JBSWY3DPEHPK3PXP", a.Secret);
    }
}
