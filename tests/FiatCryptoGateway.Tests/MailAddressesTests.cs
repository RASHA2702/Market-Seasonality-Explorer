using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Tests;

/// <summary>What can be an address to sign in with, and the one way it is written.</summary>
public sealed class MailAddressesTests
{
    [Theory]
    [InlineData("maya@example.com", "maya@example.com")]
    [InlineData("  Maya.IYER@Example.COM\n", "maya.iyer@example.com")]
    [InlineData("a@b.co", "a@b.co")]
    [InlineData("o'brien+trip_2026@mail.shop-1.example.org", "o'brien+trip_2026@mail.shop-1.example.org")]
    [InlineData("maya@1a.example", "maya@1a.example")]
    [InlineData("maya@example.xn--p1ai", "maya@example.xn--p1ai")]
    public void AnAddress_IsKeptWithoutSpacesAroundIt_InSmallLetters(string typed, string kept)
    {
        Assert.Equal(kept, MailAddresses.Parse(typed));
        Assert.Equal(kept, MailAddresses.TryParse(typed));
        Assert.Equal(kept, MailAddresses.Parse(kept));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("maya")]
    [InlineData("maya@")]
    [InlineData("@example.com")]
    [InlineData("maya@example")]
    [InlineData("maya@@example.com")]
    [InlineData("maya@iyer@example.com")]
    [InlineData("ma ya@example.com")]
    [InlineData("maya@exam ple.com")]
    [InlineData("maya\n@example.com")]
    [InlineData("maya@example.com\nbcc: ravi@example.com")]
    [InlineData("maya\u0000@example.com")]
    [InlineData("\"maya\"@example.com")]
    [InlineData("<maya@example.com>")]
    [InlineData("maya@-example.com")]
    [InlineData("maya@example-.com")]
    [InlineData("maya@.example.com")]
    [InlineData("maya@example..com")]
    [InlineData("maya@example.com.")]
    [InlineData("maya@example.c")]
    [InlineData("maya@example.1a")]
    [InlineData("maya@example.co-")]
    [InlineData("maya@192.0.2.1")]
    [InlineData("maya@exam_ple.com")]
    [InlineData("mäya@example.com")]
    [InlineData("maya@exämple.com")]
    [InlineData("\u212Aumar@example.com")] // the sign for kelvin, whose small letter is a plain k
    public void WhatCannotBeOne_IsRefused(string? typed)
    {
        Assert.Null(MailAddresses.TryParse(typed));
        var refusal = Assert.Throws<GatewayRuleException>(() => MailAddresses.Parse(typed));
        Assert.Equal(("INVALID_EMAIL", "Enter an email address, for example maya@example.com."), (refusal.Code, refusal.Message));
    }

    [Fact]
    public void AnAddress_IsNoLongerThanTheRulesForMailAllow()
    {
        var part = new string('d', 63);
        var longest = $"{new string('n', 64)}@{part}.{part}.{new string('e', 57)}.com";
        Assert.Equal(254, longest.Length);

        Assert.Equal(longest, MailAddresses.TryParse(longest));
        Assert.Null(MailAddresses.TryParse(longest.Replace(".com", ".come", StringComparison.Ordinal)));
        Assert.Null(MailAddresses.TryParse($"{new string('n', 65)}@example.com"));
        Assert.Null(MailAddresses.TryParse($"maya@{part}d.com"));
        Assert.Equal($"maya@{part}.com", MailAddresses.TryParse($"maya@{part}.com"));
        Assert.Equal($"maya@example.{part}", MailAddresses.TryParse($"maya@example.{part}"));
        Assert.Null(MailAddresses.TryParse($"maya@example.{part}d"));
    }

    [Fact]
    public void ItsDomain_IsWhatComesAfterTheAt() => Assert.Equal("shop.example.com", MailAddresses.DomainOf("maya@shop.example.com"));
}
