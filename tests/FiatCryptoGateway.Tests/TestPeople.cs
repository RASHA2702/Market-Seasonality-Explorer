using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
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

    /// <summary>Keeps somebody who signs up with this address, and their empty wallet.</summary>
    public static async Task<Guid> SignUpAsync(this IWalletHolderStore store, string address, DateTimeOffset at)
    {
        var holder = WalletHolder.SignUp(Guid.NewGuid(), address, "a password, hashed", at);
        var wallet = new PersonalWallet(holder.WalletId, at);
        Assert.True(await store.AddAsync(holder, wallet, [WalletBalance.Open(holder.WalletId, "test-issuer", Fixtures.Inr)], CancellationToken.None));
        return holder.WalletId;
    }

    /// <summary>
    /// Keeps somebody who signs up now, with a wallet that holds nothing in these currencies, and has staff approve them for 30 days. It is
    /// another person each time.
    /// </summary>
    public static async Task<PersonalWallet> OpenApprovedAsync(this IWalletHolderStore store, DateTimeOffset at, params Asset[] currencies)
    {
        var holder = WalletHolder.SignUp(Guid.NewGuid(), $"visitor-{Guid.NewGuid():N}@example.com", "a password, hashed", at);
        var wallet = new PersonalWallet(holder.WalletId, at);
        Assert.True(await store.AddAsync(
            holder, wallet, [.. currencies.Select(currency => WalletBalance.Open(wallet.WalletId, "test-issuer", currency))], CancellationToken.None));
        holder.Approve(at, Report($"person-{holder.WalletId}") with { VisaUntil = DaysInIndia.Of(at).AddDays(30) });
        Assert.Null(await store.SaveAsync(holder, CancellationToken.None));
        return wallet;
    }

    /// <summary>
    /// Puts money into a wallet that no card paid for, so that a test has some to spend. The gateway never does that, and its database refuses it.
    /// </summary>
    public static async Task<WalletMovement> GiveAsync(this IWalletStore store, Guid walletId, Money amount, DateTimeOffset at)
    {
        var balance = (await store.ListBalancesAsync(walletId, CancellationToken.None)).Single(held => held.Amount.Asset == amount.Asset);
        var given = balance.Add(amount, balance.Amount.Add(amount), "Test money", $"given-{Guid.NewGuid():N}", at);
        await store.SaveMovementAsync(balance, given, WalletPostings.For(balance, given), CancellationToken.None);
        return given;
    }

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
