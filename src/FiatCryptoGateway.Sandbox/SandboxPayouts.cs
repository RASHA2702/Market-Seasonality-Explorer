using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Payouts;

namespace FiatCryptoGateway.Sandbox;

/// <summary>A published test bank account, the test UPI address that behaves in the same way, and what comes of adding either.</summary>
public sealed record TestBeneficiary(string AccountNumber, string UpiAddress, string Meaning);

/// <summary>
/// The published test bank accounts and UPI addresses, like the published test cards. Each stands for one outcome of checking an
/// account with the payout partner. Anything else, even a real account number, is refused before it goes anywhere.
/// </summary>
public static class SandboxBeneficiaries
{
    public const string Provider = "sandbox-payout-partner";

    /// <summary>The only IFSC code the sandbox accepts: every test account is at this bank.</summary>
    public const string TestIfsc = "TEST0000001";

    /// <summary>An account held in exactly the merchant's own name.</summary>
    public const string BankMatching = "100000000001";

    /// <summary>Another account in the merchant's own name, for replacing the first.</summary>
    public const string BankMatchingOther = "100000000007";

    /// <summary>An account held in the merchant's name with more words added to it.</summary>
    public const string BankSimilar = "100000000002";

    /// <summary>An account held by another business.</summary>
    public const string BankDifferent = "100000000003";

    /// <summary>An account whose holder is on a sanctions list.</summary>
    public const string BankBlocked = "100000000004";

    /// <summary>An account that has been closed.</summary>
    public const string BankClosed = "100000000005";

    /// <summary>The partner does not answer.</summary>
    public const string BankOutage = "100000000006";

    /// <summary>An account in the merchant's own name whose bank returns every payout sent to it.</summary>
    public const string BankPayoutReturned = "100000000008";

    /// <summary>An account in the merchant's own name whose first payout fails (the network times out) and whose retry goes through.</summary>
    public const string BankPayoutFailsOnce = "100000000009";

    public const string UpiMatching = "test.merchant@testbank";
    public const string UpiMatchingOther = "test.merchant2@testbank";
    public const string UpiSimilar = "partial.match@testbank";
    public const string UpiDifferent = "third.party@testbank";
    public const string UpiBlocked = "blocked.holder@testbank";
    public const string UpiClosed = "closed.account@testbank";
    public const string UpiOutage = "outage.partner@testbank";

    /// <summary>An address in the merchant's own name whose bank returns every payout sent to it.</summary>
    public const string UpiPayoutReturned = "returned.payout@testbank";

    /// <summary>An address in the merchant's own name whose first payout fails (the network times out) and whose retry goes through.</summary>
    public const string UpiPayoutFailsOnce = "flaky.payout@testbank";

    public static IReadOnlyList<TestBeneficiary> All { get; } =
    [
        new(BankMatching, UpiMatching, "In your own name: used after the waiting time"),
        new(BankMatchingOther, UpiMatchingOther, "Another one in your own name"),
        new(BankSimilar, UpiSimilar, "In a longer name than yours: a reviewer decides"),
        new(BankDifferent, UpiDifferent, "In the name of another business: a reviewer decides"),
        new(BankBlocked, UpiBlocked, "Its holder is on a sanctions list: a reviewer can only refuse it"),
        new(BankClosed, UpiClosed, "Closed, so it is refused"),
        new(BankOutage, UpiOutage, "The payout partner does not answer"),
        new(BankPayoutReturned, UpiPayoutReturned, "In your own name, but its bank sends every payout back"),
        new(BankPayoutFailsOnce, UpiPayoutFailsOnce, "In your own name: the first payout fails and the second goes through"),
    ];

    internal const string BlockedHolderName = "Sanctioned Test Holder";
    internal const string UnrelatedHolderName = "Unrelated Holder Traders";
}

/// <summary>How a test account behaves when a payout is sent to it.</summary>
public enum PayoutBehavior
{
    /// <summary>The payout goes through.</summary>
    Normal,

    /// <summary>The beneficiary's bank returns the payout.</summary>
    Returned,

    /// <summary>The first attempt fails because the network times out; a later attempt goes through.</summary>
    FailsOnce,
}

/// <summary>What the simulated partner knows about a beneficiary it has checked: its kind, and how payouts to it behave.</summary>
public sealed record KnownBeneficiary(PayoutDestinationKind Kind, PayoutBehavior Behavior);

/// <summary>
/// The simulated payout partner's directory. It accepts only the published test accounts (see
/// <see cref="SandboxBeneficiaries"/>), holds no real details, and answers with the name on the account (built from the name it
/// is asked to match, so that "the merchant's own account" exists for any merchant) and the outcome of its screening.
/// </summary>
public sealed class SandboxBeneficiaryDirectory : IBeneficiaryDirectory
{
    private readonly ConcurrentDictionary<string, KnownBeneficiary> _known = new(StringComparer.Ordinal);

    /// <summary>What the partner knows about a beneficiary it has checked, by its reference; null for one it has never seen.</summary>
    public KnownBeneficiary? Describe(string reference) => _known.TryGetValue(reference, out var known) ? known : null;

    public Task<BeneficiaryCheck?> CheckAsync(BeneficiaryDetails details, string expectedName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedName);
        return Task.FromResult(details.Kind == PayoutDestinationKind.BankAccount ? CheckBankAccount(details, expectedName) : CheckUpiAddress(details, expectedName));
    }

    private BeneficiaryCheck? CheckBankAccount(BeneficiaryDetails details, string expectedName)
    {
        var account = details.AccountNumber ?? string.Empty;
        if (!string.Equals(details.Ifsc, SandboxBeneficiaries.TestIfsc, StringComparison.Ordinal) || !IsTestBankAccount(account))
        {
            throw TestAccountsOnly();
        }

        var identity = $"{details.Ifsc}\n{account}";
        var display = $"Test Bank {PayoutDestinationFormats.Mask(account)}";
        return account switch
        {
            SandboxBeneficiaries.BankClosed => null,
            SandboxBeneficiaries.BankOutage => throw new TimeoutException("The sandbox payout partner did not respond."),
            SandboxBeneficiaries.BankSimilar => Check(PayoutDestinationKind.BankAccount, identity, display, expectedName + " Enterprises", DestinationRisk.Low),
            SandboxBeneficiaries.BankDifferent => Check(PayoutDestinationKind.BankAccount, identity, display, SandboxBeneficiaries.UnrelatedHolderName, DestinationRisk.Low),
            SandboxBeneficiaries.BankBlocked => Check(PayoutDestinationKind.BankAccount, identity, display, SandboxBeneficiaries.BlockedHolderName, DestinationRisk.Blocked),
            _ => Check(PayoutDestinationKind.BankAccount, identity, display, expectedName, DestinationRisk.Low, BankBehavior(account)),
        };
    }

    private BeneficiaryCheck? CheckUpiAddress(BeneficiaryDetails details, string expectedName)
    {
        var address = details.UpiAddress ?? string.Empty;
        if (!IsTestUpiAddress(address))
        {
            throw TestAccountsOnly();
        }

        var display = PayoutDestinationFormats.MaskUpi(address);
        return address switch
        {
            SandboxBeneficiaries.UpiClosed => null,
            SandboxBeneficiaries.UpiOutage => throw new TimeoutException("The sandbox payout partner did not respond."),
            SandboxBeneficiaries.UpiSimilar => Check(PayoutDestinationKind.UpiAddress, address, display, expectedName + " Enterprises", DestinationRisk.Low),
            SandboxBeneficiaries.UpiDifferent => Check(PayoutDestinationKind.UpiAddress, address, display, SandboxBeneficiaries.UnrelatedHolderName, DestinationRisk.Low),
            SandboxBeneficiaries.UpiBlocked => Check(PayoutDestinationKind.UpiAddress, address, display, SandboxBeneficiaries.BlockedHolderName, DestinationRisk.Blocked),
            _ => Check(PayoutDestinationKind.UpiAddress, address, display, expectedName, DestinationRisk.Low, UpiBehavior(address)),
        };
    }

    private static bool IsTestBankAccount(string account) =>
        account is SandboxBeneficiaries.BankMatching or SandboxBeneficiaries.BankMatchingOther or SandboxBeneficiaries.BankSimilar
            or SandboxBeneficiaries.BankDifferent or SandboxBeneficiaries.BankBlocked or SandboxBeneficiaries.BankClosed
            or SandboxBeneficiaries.BankOutage or SandboxBeneficiaries.BankPayoutReturned or SandboxBeneficiaries.BankPayoutFailsOnce;

    private static PayoutBehavior BankBehavior(string account) => account switch
    {
        SandboxBeneficiaries.BankPayoutReturned => PayoutBehavior.Returned,
        SandboxBeneficiaries.BankPayoutFailsOnce => PayoutBehavior.FailsOnce,
        _ => PayoutBehavior.Normal,
    };

    private static PayoutBehavior UpiBehavior(string address) => address switch
    {
        SandboxBeneficiaries.UpiPayoutReturned => PayoutBehavior.Returned,
        SandboxBeneficiaries.UpiPayoutFailsOnce => PayoutBehavior.FailsOnce,
        _ => PayoutBehavior.Normal,
    };

    private static bool IsTestUpiAddress(string address) =>
        address is SandboxBeneficiaries.UpiMatching or SandboxBeneficiaries.UpiMatchingOther or SandboxBeneficiaries.UpiSimilar
            or SandboxBeneficiaries.UpiDifferent or SandboxBeneficiaries.UpiBlocked or SandboxBeneficiaries.UpiClosed
            or SandboxBeneficiaries.UpiOutage or SandboxBeneficiaries.UpiPayoutReturned or SandboxBeneficiaries.UpiPayoutFailsOnce;

    /// <summary>The same account always gets the same reference, as a real partner's beneficiary would.</summary>
    private BeneficiaryCheck Check(PayoutDestinationKind kind, string identity, string display, string holderName, DestinationRisk risk, PayoutBehavior behavior = PayoutBehavior.Normal)
    {
        var check = new BeneficiaryCheck(
            SandboxBeneficiaries.Provider,
            "bnf_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{SandboxBeneficiaries.Provider}\n{kind}\n{identity}")))[..16],
            kind,
            display,
            holderName,
            risk);
        _known[check.Reference] = new KnownBeneficiary(kind, behavior);
        return check;
    }

    private static GatewayRuleException TestAccountsOnly() =>
        new("TEST_ACCOUNTS_ONLY", "In the sandbox only the published test bank accounts and UPI addresses are accepted.");
}
