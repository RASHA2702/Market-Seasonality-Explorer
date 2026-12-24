using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Sandbox;

/// <summary>
/// A merchant's slice of the books, kept in process memory: the ledger's entries, each tied to the merchant of the order or payment
/// in crypto it belongs to.
/// </summary>
public sealed class InMemoryMerchantLedger(ILedgerStore ledger, InMemoryOrderStore orders, InMemoryCryptoPaymentStore payments) : IMerchantLedger
{
    public async Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var entries = await ledger.ListAsync(orderId: null, cancellationToken);
        return [.. entries.Where(entry => entry.OrderId is { } id && string.Equals(MerchantOf(id), clientId, StringComparison.Ordinal))];
    }

    public async Task<decimal> OwedAsync(string clientId, AssetId asset, CancellationToken cancellationToken) =>
        MerchantBooks.Owed(await ListEntriesAsync(clientId, cancellationToken), asset);

    public async Task<IReadOnlyList<MerchantOwed>> ListOwingAsync(CancellationToken cancellationToken)
    {
        var entries = await ledger.ListAsync(orderId: null, cancellationToken);
        var owing = new List<MerchantOwed>();
        foreach (var merchant in entries
            .Where(entry => entry.OrderId is not null)
            .Select(entry => (Entry: entry, ClientId: MerchantOf(entry.OrderId!.Value)))
            .Where(pair => pair.ClientId is not null)
            .GroupBy(pair => pair.ClientId!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            owing.AddRange(MerchantBooks.Balance(MerchantBooks.Movements(merchant.Select(pair => pair.Entry))).OwedToGateway
                .Where(money => money.IsPositive)
                .Select(money => new MerchantOwed(merchant.Key, money)));
        }

        return owing;
    }

    public async Task<IReadOnlyList<JournalEntry>> ListUnattributedAsync(CancellationToken cancellationToken)
    {
        var entries = await ledger.ListAsync(orderId: null, cancellationToken);
        return
        [
            .. entries.Where(entry =>
                entry.Lines.Any(line => MerchantBooks.IsMerchantAccount(line.Account.Code)) &&
                (entry.OrderId is not { } id || MerchantOf(id) is null)),
        ];
    }

    public Task<DateTimeOffset?> NextSettlementDueAsync(string clientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        DateTimeOffset?[] due = [orders.NextSettlementDue(clientId), payments.NextSettlementDue(clientId)];
        return Task.FromResult(due.Min());
    }

    private string? MerchantOf(Guid orderId) => orders.ClientOf(orderId) ?? payments.ClientOf(orderId);
}
