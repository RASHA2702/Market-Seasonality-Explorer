using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Tests;

/// <summary>How the name on a bank account is compared with the merchant's name, and what a bank account or UPI address looks like.</summary>
public sealed class NameMatcherTests
{
    public static TheoryData<string, string, NameMatch> Pairs => new()
    {
        // the same name, written differently
        { "Acme Foods Private Limited", "ACME FOODS PVT LTD", NameMatch.Matched },
        { "Acme Foods", "Acme Foods Limited", NameMatch.Matched },
        { "Kumar Raj", "Raj Kumar", NameMatch.Matched },
        { "R Kumar", "Raj Kumar", NameMatch.Matched },
        { "A B Traders", "Anil Bose Traders", NameMatch.Matched },
        { "M/S Acme Traders", "Acme Traders", NameMatch.Matched },
        { "Acme & Sons", "Acme and Sons", NameMatch.Matched },
        { "Acme, Sons.", "ACME SONS", NameMatch.Matched },
        { "Café Déjà", "Cafe Deja", NameMatch.Matched },
        { "Shop 24 Seven", "shop 24 seven", NameMatch.Matched },
        // one name has more words than the other, or half of the words are shared
        { "Acme", "Acme Foods", NameMatch.Similar },
        { "Acme Foods Private Limited", "Acme Foods Enterprises", NameMatch.Similar },
        { "Acme Foods India", "Acme Foods Exports", NameMatch.Similar },
        { "Acme Foods", "Acme Steel", NameMatch.Similar },
        { "Acme", "Acme Foods India", NameMatch.Similar },
        { "Acme Acme", "Acme Foods", NameMatch.Similar },
        { "Unit 24 Traders", "Unit 42 Traders", NameMatch.Similar },
        { "R Sharma", "Raj Kumar", NameMatch.Similar },
        // nothing in common
        { "Acme Foods", "Zenith Steel", NameMatch.Different },
        { "Acme", "Zenith", NameMatch.Different },
        { "Acme Foods India", "Zenith Foods Steel", NameMatch.Different },
        { "Acme", "Unrelated Holder Traders", NameMatch.Different },
        // no words that count
        { "", "Acme", NameMatch.Different },
        { "Acme", "   ", NameMatch.Different },
        { "Pvt Ltd", "Acme", NameMatch.Different },
        { "Private Limited", "Limited Company", NameMatch.Different },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Names_AreComparedByTheirWords(string merchant, string holder, NameMatch expected)
    {
        Assert.Equal(expected, NameMatcher.Compare(merchant, holder));
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void TheOrderOfTheTwoNames_DoesNotMatter(string merchant, string holder, NameMatch expected)
    {
        Assert.Equal(expected, NameMatcher.Compare(holder, merchant));
    }

    [Fact]
    public void AWordIsMatchedOnceOnly()
    {
        // "Acme Acme" has two words, the other has one: the single word cannot stand for both.
        Assert.Equal(NameMatch.Similar, NameMatcher.Compare("Acme", "Acme Acme"));
        Assert.Equal(NameMatch.Matched, NameMatcher.Compare("Acme Acme", "ACME Acme"));
    }

    [Fact]
    public void AnInitial_MatchesAWordThatStartsWithIt_ButNotAnyOtherWord()
    {
        Assert.Equal(NameMatch.Matched, NameMatcher.Compare("R K Traders", "Ravi Kumar Traders"));
        Assert.Equal(NameMatch.Similar, NameMatcher.Compare("S K Traders", "Ravi Kumar Traders"));      // only "Traders" matches
    }
}

public sealed class PayoutDestinationFormatTests
{
    [Theory]
    [InlineData("HDFC0001234", "HDFC0001234")]
    [InlineData("  hdfc0001234 ", "HDFC0001234")]
    [InlineData("TEST0000001", "TEST0000001")]
    [InlineData("SBIN0ABC123", "SBIN0ABC123")]
    public void AnIfscCode_IsFourLettersAZeroAndSixMore(string input, string expected)
    {
        Assert.True(PayoutDestinationFormats.TryIfsc(input, out var ifsc));
        Assert.Equal(expected, ifsc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HDFC1001234")]          // the fifth character must be a zero
    [InlineData("HDF00001234")]          // four letters first
    [InlineData("HDFC000123")]           // too short
    [InlineData("HDFC00012345")]         // too long
    [InlineData("HDFC0001-34")]
    [InlineData("1234C0001234")]
    public void AnythingElse_IsNotAnIfscCode(string? input)
    {
        Assert.False(PayoutDestinationFormats.TryIfsc(input, out _));
    }

    [Theory]
    [InlineData("123456789", "123456789")]
    [InlineData("123456789012345678", "123456789012345678")]
    [InlineData("1234 5678 9012", "123456789012")]
    [InlineData("1234-5678-9012", "123456789012")]
    public void AnAccountNumber_IsNineToEighteenDigits_WithSpacesAndHyphensDropped(string input, string expected)
    {
        Assert.True(PayoutDestinationFormats.TryAccountNumber(input, out var number));
        Assert.Equal(expected, number);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345678")]                  // one digit short
    [InlineData("1234567890123456789")]       // one digit over
    [InlineData("12345678a")]
    [InlineData("1234.56789")]
    public void AnythingElse_IsNotAnAccountNumber(string? input)
    {
        Assert.False(PayoutDestinationFormats.TryAccountNumber(input, out _));
    }

    [Theory]
    [InlineData("name@bank", "name@bank")]
    [InlineData(" Test.Merchant@TestBank ", "test.merchant@testbank")]
    [InlineData("a1@upi", "a1@upi")]
    [InlineData("first_last-9@okaxis", "first_last-9@okaxis")]
    public void AUpiAddress_IsANameAnAtSignAndAHandle(string input, string expected)
    {
        Assert.True(PayoutDestinationFormats.TryUpiAddress(input, out var address));
        Assert.Equal(expected, address);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("name")]
    [InlineData("@bank")]
    [InlineData("n@bank")]                     // the name has at least two characters
    [InlineData("name@")]
    [InlineData("name@b")]                     // so does the handle
    [InlineData("name@1bank")]                 // the handle starts with a letter
    [InlineData("na me@bank")]
    [InlineData("name@bank@bank")]
    [InlineData("name@bank.com")]
    public void AnythingElse_IsNotAUpiAddress(string? input)
    {
        Assert.False(PayoutDestinationFormats.TryUpiAddress(input, out _));
    }

    [Fact]
    public void Masking_KeepsOnlyTheLastFourDigitsOrTheFirstCharacterAndTheHandle()
    {
        Assert.Equal("XXXX9012", PayoutDestinationFormats.Mask("123456789012"));
        Assert.Equal("XXXX6789", PayoutDestinationFormats.Mask("123456789"));
        Assert.Equal("XXXX123", PayoutDestinationFormats.Mask("123"));          // never more than there is
        Assert.Equal("t***@testbank", PayoutDestinationFormats.MaskUpi("test.merchant@testbank"));
        Assert.Equal("***", PayoutDestinationFormats.MaskUpi("no-at-sign"));
        Assert.Equal("***", PayoutDestinationFormats.MaskUpi("@bank"));
        Assert.Throws<ArgumentException>(() => PayoutDestinationFormats.Mask(" "));
        Assert.Throws<ArgumentException>(() => PayoutDestinationFormats.MaskUpi(" "));
    }
}
