using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// The sandbox sends no mail: it gives each one back, for the app to show. It takes only addresses that belong to nobody, on the domains that
/// are set aside for examples and tests (RFC 2606), so that nobody's real address ends up in a sandbox.
/// </summary>
public sealed class SandboxWalletMailer : IWalletMailer
{
    private static readonly string[] TestDomains = ["example.com", "example.net", "example.org", "example", "test"];

    public void EnsureMayWriteTo(string address)
    {
        var domain = MailAddresses.DomainOf(address);
        if (!TestDomains.Any(test => domain == test || domain.EndsWith("." + test, StringComparison.Ordinal)))
        {
            throw new GatewayRuleException(
                "TEST_EMAILS_ONLY",
                "This is a sandbox, for made-up people only. Use an address at example.com, such as maya@example.com. What you entered was not kept.");
        }
    }

    public Task<WalletMail?> SendAsync(WalletMail mail, CancellationToken cancellationToken) => Task.FromResult<WalletMail?>(mail);
}
