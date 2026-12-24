using System.Security.Cryptography;
using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

public sealed class SecretProtectorTests
{
    private const string Purpose = "merchant-authenticator:acme-books";

    // Made at run time, so no key-like text sits in the repository.
    private static readonly string First = KeyFrom(1);
    private static readonly string Second = KeyFrom(101);

    [Theory]
    [InlineData("JBSWY3DPEHPK3PXP")]
    [InlineData("")]
    [InlineData("पासवर्ड ✓ ₹")]
    public void ASecret_ComesBackAsItWas_AndIsNotVisibleInTheTextStored(string secret)
    {
        var protector = Protector(First);

        var text = protector.Protect(secret, Purpose);

        Assert.Equal(secret, protector.Reveal(text, Purpose));
        Assert.Matches("^v1\\.[0-9a-f]{8}\\.[A-Za-z0-9_-]{38,}$", text);
        Assert.True(secret.Length == 0 || !text.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public void TheSameSecret_IsStoredDifferentlyEachTime()
    {
        var protector = Protector(First);

        Assert.NotEqual(protector.Protect("the same", Purpose), protector.Protect("the same", Purpose));
    }

    [Theory]
    [InlineData("merchant-authenticator:globex-tea")]
    [InlineData("merchant-webhook:acme-books")]
    [InlineData("")]
    public void ASecret_OpensOnlyForWhatItWasStoredFor(string otherPurpose)
    {
        var protector = Protector(First);
        var text = protector.Protect("a secret", Purpose);

        var refused = Assert.Throws<SecretUnreadableException>(() => protector.Reveal(text, otherPurpose));

        Assert.Equal("A kept secret cannot be read: it was changed, or it belongs to something else.", refused.Message);
    }

    [Fact]
    public void ASecret_DoesNotOpen_WhenAnyPartOfItWasChanged()
    {
        var protector = Protector(First);
        var text = protector.Protect("a secret", Purpose);
        var body = text.LastIndexOf('.') + 1;

        // The last character carries spare bits, which base64 refuses or ignores; every other one is part of the nonce, the tag or the text.
        for (var at = body; at < text.Length - 1; at++)
        {
            var changed = text[..at] + (text[at] == 'A' ? 'B' : 'A') + text[(at + 1)..];
            Assert.Throws<SecretUnreadableException>(() => protector.Reveal(changed, Purpose));
        }

        Assert.Equal("a secret", protector.Reveal(text, Purpose));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a secret kept as it is")]
    [InlineData("v1.0123abcd")]
    [InlineData("v1.0123abcd.")]
    [InlineData("v1.0123abcd.AAAA")]
    [InlineData("v1.0123abcd.not*base64*not*base64*not*base64*not*base64")]
    [InlineData("v1.0123ABCD.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.short.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v2.0123abcd.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.0123abcd.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.more")]
    public void TextTheGatewayDidNotWrite_IsRefused_WithoutRepeatingIt(string text)
    {
        var refused = Assert.Throws<SecretUnreadableException>(() => Protector(First).Reveal(text, Purpose));

        Assert.Equal("A kept secret cannot be read: it is not in the form the gateway writes.", refused.Message);
    }

    [Fact]
    public void ASecretUnderAnotherKey_NamesTheKeyItNeeds_ButNeverAKey()
    {
        var text = Protector(First).Protect("a secret", Purpose);

        var refused = Assert.Throws<SecretUnreadableException>(() => Protector(Second).Reveal(text, Purpose));

        Assert.Equal($"A kept secret cannot be read: it needs the key {IdOf(First)}, which is not in Gateway:Secrets.", refused.Message);
        Assert.Equal(IdOf(First), text.Split('.')[1]);
    }

    [Fact]
    public void AfterTheKeyIsChanged_OldSecretsAreRead_AndNewOnesUseTheNewKey()
    {
        var text = Protector(First).Protect("a secret", Purpose);
        var changed = Protector(Second, First);

        Assert.Equal("a secret", changed.Reveal(text, Purpose));
        Assert.False(changed.IsCurrent(text));

        var renewed = changed.Protect(changed.Reveal(text, Purpose), Purpose);
        Assert.True(changed.IsCurrent(renewed));
        Assert.Equal("a secret", Protector(Second).Reveal(renewed, Purpose));
    }

    [Fact]
    public void WithoutAKey_NothingIsStored_AndTheMessageSaysWhatToSet()
    {
        var protector = Protector(key: "");

        var refused = Assert.Throws<GatewayRuleException>(() => protector.Protect("a secret", Purpose));

        Assert.Equal("SECRETS_KEY_NOT_SET", refused.Code);
        Assert.Contains("Gateway:Secrets:Key", refused.Message, StringComparison.Ordinal);
        Assert.Equal("SECRETS_KEY_NOT_SET", Assert.Throws<GatewayRuleException>(protector.RequireKey).Code);
        Assert.False(protector.IsCurrent(Protector(First).Protect("a secret", Purpose)));
        Protector(First).RequireKey();
    }

    [Fact]
    public void InMemory_TheGatewayMakesAKeyOfItsOwn_UnlessOneIsSet()
    {
        var made = InMemory().GetRequiredService<SecretProtector>();
        var another = InMemory().GetRequiredService<SecretProtector>();
        var set = InMemory(("Gateway:Secrets:Key", First), ("Gateway:Secrets:PreviousKeys:0", Second)).GetRequiredService<SecretProtector>();

        var text = made.Protect("a secret", Purpose);
        Assert.Equal("a secret", made.Reveal(text, Purpose));
        Assert.Throws<SecretUnreadableException>(() => another.Reveal(text, Purpose));
        Assert.Equal(IdOf(First), set.Protect("a secret", Purpose).Split('.')[1]);
        Assert.Equal("another", set.Reveal(Protector(Second).Protect("another", Purpose), Purpose));
    }

    public static TheoryData<string, string[], string?> Settings => new()
    {
        { "", [], null },
        { First, [], null },
        { First, [Second], null },
        { First, ["", " "], null },
        { "", [First], "Gateway:Secrets:PreviousKeys is set but Key is not; set Key to the key that encrypts from now on." },
        { "not base64 at all", [], MadeWith("Key") },
        { Convert.ToBase64String([.. Enumerable.Range(1, 31).Select(value => (byte)value)]), [], MadeWith("Key") },
        { Convert.ToBase64String([.. Enumerable.Range(1, 33).Select(value => (byte)value)]), [], MadeWith("Key") },
        { Convert.ToBase64String(new byte[32]), [], MadeWith("Key") },
        { First, ["abc"], MadeWith("PreviousKeys") },
        { First, [First], "Gateway:Secrets lists the same key twice; PreviousKeys holds only keys other than Key." },
        { First, [Second, Second], "Gateway:Secrets lists the same key twice; PreviousKeys holds only keys other than Key." },
    };

    [Theory]
    [MemberData(nameof(Settings))]
    public void Settings_AreCheckedAtStartUp_WithoutRepeatingAKey(string key, string[] previousKeys, string? problem)
    {
        var options = new SecretsOptions { Key = key };
        foreach (var previous in previousKeys)
        {
            options.PreviousKeys.Add(previous);
        }

        var result = new SecretsOptionsValidator().Validate(null, options);

        Assert.Equal(problem is null ? [] : [problem], result.Failures ?? []);
        Assert.Equal(problem is null, result.Succeeded);
    }

    [Fact]
    public void AWrongKey_KeepsTheGatewayFromStarting()
    {
        using var services = InMemory(("Gateway:Secrets:Key", "short"));

        var refused = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IStartupValidator>().Validate());

        Assert.Equal(MadeWith("Key"), Assert.Single(refused.Failures));
    }

    private static string MadeWith(string setting) =>
        $"Gateway:Secrets:{setting} must hold 32 random bytes in base64, made for example with: openssl rand -base64 32";

    private static string KeyFrom(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static string IdOf(string key) => Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(key)))[..8];

    private static SecretProtector Protector(string key, params string[] previousKeys)
    {
        var options = new SecretsOptions { Key = key };
        foreach (var previous in previousKeys)
        {
            options.PreviousKeys.Add(previous);
        }

        return new SecretProtector(Options.Create(options), []);
    }

    private static ServiceProvider InMemory(params (string Name, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Name, (string?)setting.Value)))
            .Build();
        return new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddGatewayCore(configuration)
            .AddSandboxProviders(configuration)
            .AddInMemoryStores()
            .BuildServiceProvider();
    }
}
