using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Merchants;

namespace FiatCryptoGateway.Sandbox;

/// <summary>A published test business: the number to send, and what comes of it.</summary>
public sealed record TestBusiness(string Number, string Meaning);

/// <summary>
/// The published test businesses, like the published test cards. Each stands for one outcome of checking a business with the verification
/// company. Any other number, even a real one, is refused before it goes anywhere. Each says that it is a test, so that nobody takes one
/// for a real registration.
/// </summary>
public static class SandboxBusinesses
{
    public const string Provider = "sandbox-verification-company";

    /// <summary>Registered under exactly the merchant's own name, with nothing found.</summary>
    public const string Clean = "TESTBIZ0001";

    /// <summary>Registered under the merchant's name with more words added to it.</summary>
    public const string SimilarName = "TESTBIZ0002";

    /// <summary>Registered under another name.</summary>
    public const string DifferentName = "TESTBIZ0003";

    /// <summary>In the merchant's own name, with an owner who holds a public office.</summary>
    public const string OwnerInPublicOffice = "TESTBIZ0004";

    /// <summary>In the merchant's own name, at an address that could not be confirmed.</summary>
    public const string AddressNotConfirmed = "TESTBIZ0005";

    /// <summary>In the merchant's own name, and on a sanctions list.</summary>
    public const string OnSanctionsList = "TESTBIZ0006";

    /// <summary>The company knows no such business.</summary>
    public const string NotFound = "TESTBIZ0007";

    /// <summary>The company does not answer.</summary>
    public const string NoAnswer = "TESTBIZ0008";

    public static IReadOnlyList<TestBusiness> All { get; } =
    [
        new(Clean, "Registered under your own name: verified at once"),
        new(SimilarName, "Registered under a longer name than yours: a reviewer decides"),
        new(DifferentName, "Registered under another name: a reviewer decides"),
        new(OwnerInPublicOffice, "An owner holds a public office: a reviewer decides"),
        new(AddressNotConfirmed, "Its address could not be confirmed: a reviewer decides"),
        new(OnSanctionsList, "On a sanctions list: a reviewer can only refuse it"),
        new(NotFound, "There is no such business"),
        new(NoAnswer, "The verification company does not answer"),
    ];

    internal const string UnrelatedName = "Unrelated Test Traders";
}

/// <summary>
/// The simulated verification company. It knows only the published test businesses (see <see cref="SandboxBusinesses"/>) and holds no
/// papers. The name a business is registered under is built from the name of the merchant that sends it, so that "the merchant's own
/// business" exists for any merchant.
/// </summary>
public sealed class SandboxBusinessVerifier : IBusinessVerifier
{
    public Task<BusinessReport?> CheckAsync(BusinessNumber number, string merchantName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(number);
        ArgumentException.ThrowIfNullOrWhiteSpace(merchantName);
        return Task.FromResult(number.Value switch
        {
            SandboxBusinesses.Clean => Report(merchantName),
            SandboxBusinesses.SimilarName => Report(merchantName + " Enterprises"),
            SandboxBusinesses.DifferentName => Report(SandboxBusinesses.UnrelatedName),
            SandboxBusinesses.OwnerInPublicOffice => Report(merchantName, BusinessFinding.OwnerInPublicOffice),
            SandboxBusinesses.AddressNotConfirmed => Report(merchantName, BusinessFinding.AddressNotConfirmed),
            SandboxBusinesses.OnSanctionsList => Report(merchantName, BusinessFinding.OnSanctionsList),
            SandboxBusinesses.NotFound => null,
            SandboxBusinesses.NoAnswer => throw new TimeoutException("The sandbox verification company did not respond."),
            _ => throw new GatewayRuleException(
                "TEST_BUSINESSES_ONLY", "This is a sandbox: only the published test businesses can be checked. That number was not kept or sent anywhere."),
        });
    }

    /// <summary>Each check gets a number of its own, as a real company's would.</summary>
    private static BusinessReport Report(string registeredName, params BusinessFinding[] findings) =>
        new(SandboxBusinesses.Provider, $"chk_{Guid.NewGuid():N}", registeredName, findings);
}
