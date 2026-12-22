using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Tests;

/// <summary>The web addresses a merchant may set, and the one form each is kept in.</summary>
public sealed class MerchantUrlsTests
{
    [Theory]
    [InlineData("https://shop.example.com/hooks", "https://shop.example.com/hooks")]
    [InlineData("  https://Shop.Example.com ", "https://shop.example.com/")]
    [InlineData("HTTPS://shop.example.com:443/a", "https://shop.example.com/a")]
    [InlineData("https://shop.example.com:8443/a%20b?x=y&z=1#done", "https://shop.example.com:8443/a%20b?x=y&z=1#done")]
    [InlineData("https://bücher.example/ü", "https://xn--bcher-kva.example/%C3%BC")]
    [InlineData("https://shop。example。com/", "https://shop.example.com/")]
    [InlineData("https://shop.example.com/a\u202Eb", "https://shop.example.com/a%E2%80%AEb")] // which would show what follows backwards
    [InlineData("https://shop.example.com./", "https://shop.example.com./")]
    public void AnHttpsAddressOfASite_IsKeptInPlainAscii(string given, string kept)
    {
        Assert.Equal(kept, MerchantUrls.Check(given, local: false));
        Assert.Equal(kept, MerchantUrls.Check(kept, local: false)); // and stays as it is from then on
        Assert.Equal(kept, MerchantUrls.Check(given, local: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("shop.example.com/hooks")]
    [InlineData("/hooks")]
    [InlineData("//shop.example.com/hooks")]
    [InlineData("ftp://shop.example.com/")]
    [InlineData("javascript:alert(1)//shop.example.com")]
    [InlineData("data:text/html,shop.example.com")]
    [InlineData("mailto:asha@shop.example.com")]
    [InlineData("https://")]
    [InlineData("https:///hooks")]
    [InlineData("https://shop.example.com:99999/")]
    [InlineData("https://shop.example.com/a b")]
    [InlineData("https://shop.example.com/\nhooks")]
    [InlineData("https://shop.example.com/\u0000")]
    [InlineData("https://\u0378.example/")] // a character that no name can have
    [InlineData("https://a\u200Db.example/")]
    [InlineData("https://asha@shop.example.com/")]
    [InlineData("https://asha:password@shop.example.com/")]
    [InlineData("https://shop.example.com%2f@evil.example/")]
    public void AnythingElse_IsRefused_OnOnesOwnMachineToo(string? given)
    {
        Assert.Equal("INVALID_URL", Refusal(given, local: false).Code);
        Assert.Equal("INVALID_URL", Refusal(given, local: true).Code);
    }

    [Theory]
    [InlineData("http://shop.example.com/")]
    [InlineData("https://shop/")]
    [InlineData("https://localhost/")]
    [InlineData("https://localhost./")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://127.1/")]
    [InlineData("https://2130706433/")]
    [InlineData("https://0x7f.1/")]
    [InlineData("https://\uFF11\uFF12\uFF17.\uFF10.\uFF10.\uFF11/")] // 127.0.0.1 in the wide digits of East Asian text
    [InlineData("https://8.8.8.8/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[2606:4700:4700::1111]/")]
    [InlineData("https://-shop-.example.com/")]
    public void AnAddressWithoutTheNameOfASite_OrInTheClear_IsOnlyForOnesOwnMachine(string given)
    {
        Assert.Equal("INVALID_URL", Refusal(given, local: false).Code);
        Assert.NotEmpty(MerchantUrls.Check(given, local: true));
    }

    [Fact]
    public void OnOnesOwnMachine_AnAddressThereWillDo()
    {
        Assert.Equal("http://localhost:9000/hooks", MerchantUrls.Check("http://localhost:9000/hooks", local: true));
        Assert.Equal("http://[::1]:9000/hooks", MerchantUrls.Check("http://[::1]:9000/hooks", local: true));
        Assert.Contains("https:// or http://", Refusal("localhost:9000/hooks", local: true).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", Refusal("localhost:9000/hooks", local: false).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAddress_HasAtMostAThousandCharacters_AsItIsKept()
    {
        const string Site = "https://shop.example.com/";
        var longest = Site + new string('a', MerchantUrls.MaxLength - Site.Length);

        Assert.Equal(longest, MerchantUrls.Check(longest, local: false));
        Assert.Equal("INVALID_URL", Refusal(longest + "a", local: false).Code);
        Assert.Equal("INVALID_URL", Refusal(Site + new string('ü', 200), local: false).Code); // six characters each once in ASCII
    }

    [Theory]
    [InlineData("https://shop.example.com/hooks/a-long-secret?token=x#y", "https://shop.example.com")]
    [InlineData("https://shop.example.com:8443/hooks", "https://shop.example.com:8443")]
    public void TheSiteOfAnAddress_LeavesOutTheRest(string url, string site)
    {
        Assert.Equal(site, MerchantUrls.SiteOf(url));
    }

    private static GatewayRuleException Refusal(string? url, bool local) => Assert.Throws<GatewayRuleException>(() => MerchantUrls.Check(url, local));
}
