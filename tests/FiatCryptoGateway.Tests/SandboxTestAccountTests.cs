using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// The bank accounts, UPI addresses and wallets that a merchant is told to try in the sandbox: each does what the list says of it, and the
/// list leaves none out.
/// </summary>
public sealed class SandboxTestAccountTests
{
    private const string Merchant = "Acme Books";
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly SandboxBeneficiaryDirectory _directory = new();

    public static TheoryData<string, string, string, NameMatch, DestinationRisk, PayoutBehavior> Checked => new()
    {
        { SandboxBeneficiaries.BankMatching, SandboxBeneficiaries.UpiMatching, "In your own name: used after the waiting time", NameMatch.Matched, DestinationRisk.Low, PayoutBehavior.Normal },
        { SandboxBeneficiaries.BankMatchingOther, SandboxBeneficiaries.UpiMatchingOther, "Another one in your own name", NameMatch.Matched, DestinationRisk.Low, PayoutBehavior.Normal },
        { SandboxBeneficiaries.BankSimilar, SandboxBeneficiaries.UpiSimilar, "In a longer name than yours: a reviewer decides", NameMatch.Similar, DestinationRisk.Low, PayoutBehavior.Normal },
        { SandboxBeneficiaries.BankDifferent, SandboxBeneficiaries.UpiDifferent, "In the name of another business: a reviewer decides", NameMatch.Different, DestinationRisk.Low, PayoutBehavior.Normal },
        { SandboxBeneficiaries.BankBlocked, SandboxBeneficiaries.UpiBlocked, "Its holder is on a sanctions list: a reviewer can only refuse it", NameMatch.Different, DestinationRisk.Blocked, PayoutBehavior.Normal },
        { SandboxBeneficiaries.BankPayoutReturned, SandboxBeneficiaries.UpiPayoutReturned, "In your own name, but its bank sends every payout back", NameMatch.Matched, DestinationRisk.Low, PayoutBehavior.Returned },
        { SandboxBeneficiaries.BankPayoutFailsOnce, SandboxBeneficiaries.UpiPayoutFailsOnce, "In your own name: the first payout fails and the second goes through", NameMatch.Matched, DestinationRisk.Low, PayoutBehavior.FailsOnce },
    };

    [Theory]
    [MemberData(nameof(Checked))]
    public async Task ATestAccount_AndTheUpiAddressBesideIt_DoWhatTheListSays(
        string accountNumber, string upiAddress, string meaning, NameMatch match, DestinationRisk risk, PayoutBehavior behavior)
    {
        Assert.Contains(new TestBeneficiary(accountNumber, upiAddress, meaning), SandboxBeneficiaries.All);

        foreach (var (details, kind) in Both(accountNumber, upiAddress))
        {
            var check = (await _directory.CheckAsync(details, Merchant, None))!;

            Assert.Equal((kind, match, risk), (check.Kind, NameMatcher.Compare(Merchant, check.HolderName), check.Risk));
            Assert.Equal(new KnownBeneficiary(kind, behavior), _directory.Describe(check.Reference));
        }
    }

    [Fact]
    public async Task AClosedAccountIsNotFound_AndForOneThePartnerDoesNotAnswer()
    {
        Assert.Contains(new TestBeneficiary(SandboxBeneficiaries.BankClosed, SandboxBeneficiaries.UpiClosed, "Closed, so it is refused"), SandboxBeneficiaries.All);
        Assert.Contains(new TestBeneficiary(SandboxBeneficiaries.BankOutage, SandboxBeneficiaries.UpiOutage, "The payout partner does not answer"), SandboxBeneficiaries.All);

        foreach (var (details, _) in Both(SandboxBeneficiaries.BankClosed, SandboxBeneficiaries.UpiClosed))
        {
            Assert.Null(await _directory.CheckAsync(details, Merchant, None));
        }

        foreach (var (details, _) in Both(SandboxBeneficiaries.BankOutage, SandboxBeneficiaries.UpiOutage))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => _directory.CheckAsync(details, Merchant, None));
        }
    }

    [Fact]
    public void TheListEverybodyCanSee_HasEveryTestAccount_Once()
    {
        var published = typeof(SandboxBeneficiaries).GetFields()
            .Where(field => field.IsLiteral && (field.Name.StartsWith("Bank", StringComparison.Ordinal) || field.Name.StartsWith("Upi", StringComparison.Ordinal)))
            .Select(field => (string)field.GetRawConstantValue()!);

        Assert.Equal(published.Order(), SandboxBeneficiaries.All.SelectMany(account => new[] { account.AccountNumber, account.UpiAddress }).Order());
        Assert.Equal(9, SandboxBeneficiaries.All.Count);
    }

    [Fact]
    public async Task AnyOtherAccount_EvenARealOne_IsRefused()
    {
        foreach (var details in new[]
        {
            BeneficiaryDetails.Bank("123456789012", SandboxBeneficiaries.TestIfsc),
            BeneficiaryDetails.Bank(SandboxBeneficiaries.BankMatching, "ABCD0123456"),
            BeneficiaryDetails.Upi("someone@realbank"),
        })
        {
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => _directory.CheckAsync(details, Merchant, None));
            Assert.Equal("TEST_ACCOUNTS_ONLY", refusal.Code);
        }
    }

    [Fact]
    public async Task EachTestWallet_IsAnAddressOnItsNetwork_AndIsScreenedAsTheListSays()
    {
        var custody = new SandboxCustodyProvider(Fixtures.Catalog, TimeProvider.System);
        var screening = new SandboxWalletScreening();
        var outcomes = new List<(string Network, string Meaning, string Outcome)>();

        foreach (var (network, address, meaning) in SandboxWalletScreening.TestWallets)
        {
            var native = Fixtures.Catalog.Assets.First(asset => asset.Id.Network == network);
            Assert.True(custody.IsValidAddress(native, address), $"{address} is no address on {network}.");
            string outcome;
            try
            {
                outcome = (await screening.ScreenAsync(native, address, None)).Risk.ToString();
            }
            catch (TimeoutException)
            {
                outcome = "No answer";
            }

            outcomes.Add((network, meaning, outcome));
        }

        const string ordinary = "Used after the waiting time";
        Assert.Equal(
            [
                ("ethereum", ordinary, "Low"), ("polygon", ordinary, "Low"), ("solana", ordinary, "Low"), ("tron", ordinary, "Low"),
                ("ethereum", "A reviewer decides", "High"),
                ("ethereum", "It cannot be checked, so a reviewer decides", "No answer"),
                ("ethereum", "On a sanctions list: a reviewer can only refuse it", "Blocked"),
            ],
            outcomes);
        Assert.Equal(new SettlementOptions().NetworkList.Order(), outcomes.Where(wallet => wallet.Outcome == "Low").Select(wallet => wallet.Network).Order()); // one to use on each
    }

    private static (BeneficiaryDetails Details, PayoutDestinationKind Kind)[] Both(string accountNumber, string upiAddress) =>
    [
        (BeneficiaryDetails.Bank(accountNumber, SandboxBeneficiaries.TestIfsc), PayoutDestinationKind.BankAccount),
        (BeneficiaryDetails.Upi(upiAddress), PayoutDestinationKind.UpiAddress),
    ];
}
