using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Tests;

/// <summary>People with a wallet and their papers, for tests of the rules and of what is built on them.</summary>
internal static class TestPeople
{
    /// <summary>Noon in India on 1 March 2026.</summary>
    public static readonly DateTimeOffset At = new(2026, 3, 1, 6, 30, 0, TimeSpan.Zero);

    public static readonly DateOnly Today = new(2026, 3, 1);

    public static readonly PapersNumber Passport = PapersNumber.ReadPassport("TEST12341");

    public static readonly PapersNumber Visa = PapersNumber.ReadVisa("VISA00030");

    public static WalletHolder Maya(DateTimeOffset? at = null) =>
        WalletHolder.SignUp(Guid.NewGuid(), "maya@example.com", "maya's password, hashed", at ?? At);

    /// <summary>What the company says: Maya, whose visa ends in 30 days, unless told otherwise.</summary>
    public static PersonReport Report(
        string person = "person-maya", int visaDays = 30, bool isAdult = true, params PersonFinding[] findings) =>
        new("a-company", "check-1", person, "Maya Testperson", "UTO", Today.AddDays(visaDays), isAdult, findings);

    /// <summary>Sends papers and has staff approve them.</summary>
    public static Guid Approve(this WalletHolder holder, DateTimeOffset at, PersonReport? report = null)
    {
        var sent = holder.SendPapers(Guid.NewGuid(), Passport, Visa, report ?? Report(), at);
        holder.ApprovePapers(sent.CheckId, "asha", "Saw both papers", at);
        return sent.CheckId;
    }

    public static void AssertRefused(string code, Action act) => Assert.Equal(code, Assert.Throws<GatewayRuleException>(act).Code);
}
