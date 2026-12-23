using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>Verifies a merchant's business in tests that are about something else: it can be neither active nor on the higher limits before.</summary>
internal static class TestBusinesses
{
    /// <summary>The merchant sends a business in its own name, with which nothing is wrong.</summary>
    public static Merchant WithVerifiedBusiness(this Merchant merchant, DateTimeOffset now)
    {
        merchant.SendBusiness(
            Guid.NewGuid(), BusinessNumber.Read(SandboxBusinesses.Clean), new BusinessReport("a-company", "chk_1", merchant.Details.Name, []), now);
        return merchant;
    }

    /// <summary>The same for a merchant that is kept in a store.</summary>
    public static async Task VerifyBusinessAsync(this IMerchantStore store, string clientId, DateTimeOffset now)
    {
        var merchant = (await store.FindAsync(clientId, CancellationToken.None))!;
        await store.SaveAsync(merchant.WithVerifiedBusiness(now), CancellationToken.None);
    }
}
