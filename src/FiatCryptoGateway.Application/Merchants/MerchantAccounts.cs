using FiatCryptoGateway.Application.Reconciliation;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>
/// A merchant's slice of the books, found through the merchant that owns each payment. The ledger itself does not know about
/// merchants: every entry carries the payment it belongs to, and the payment knows its merchant.
/// </summary>
public interface IMerchantLedger
{
    /// <summary>
    /// Every journal entry of every payment the merchant has (an order, or a payment made in crypto), in the order they were posted.
    /// </summary>
    Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(string clientId, CancellationToken cancellationToken);

    /// <summary>
    /// The entries with a line on one of a merchant's accounts (<see cref="MerchantBooks.MerchantAccountCodes"/>) that belong to no
    /// merchant's payment, in the order they were posted. There should be none.
    /// </summary>
    Task<IReadOnlyList<JournalEntry>> ListUnattributedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What the merchant owes the gateway in <paramref name="asset"/> as the books stand (<see cref="MerchantBooks.Owed"/>): the figure
    /// the refund limit and the set-off against a settlement are judged on.
    /// </summary>
    Task<decimal> OwedAsync(string clientId, AssetId asset, CancellationToken cancellationToken);

    /// <summary>
    /// The earliest time at which one of the merchant's payments falls due to be paid, among those still waiting for it: a card or UPI
    /// payment whose crypto is bought and not yet sent, and a payment in a stablecoin that is approved and not yet sent, each with a
    /// time fixed. Null when none waits. A time that has already passed belongs to a payment that is due and about to be sent.
    /// </summary>
    Task<DateTimeOffset?> NextSettlementDueAsync(string clientId, CancellationToken cancellationToken);
}

/// <summary>
/// What the gateway holds for a merchant and what the merchant owes it, as of <paramref name="AsOf"/>, and when the merchant is next
/// due to be paid (<paramref name="NextSettlementAt"/>: null when no payment is waiting for its day).
/// </summary>
public sealed record MerchantBalanceView(DateTimeOffset AsOf, MerchantBalance Balance, DateTimeOffset? NextSettlementAt);

/// <summary>
/// A merchant's statement for the days <paramref name="FirstDay"/> to <paramref name="LastDay"/> (both included) in the
/// reconciliation time zone, with the page of movements that was asked for.
/// </summary>
public sealed record MerchantStatementView(string TimeZone, DateOnly FirstDay, DateOnly LastDay, int Skip, int Limit, MerchantStatement Statement)
{
    /// <summary>Whether movements remain after this page.</summary>
    public bool HasMore => Skip + Statement.Movements.Count < Statement.MovementCount;
}

/// <summary>Whether every line on a merchant's account belongs to some merchant, and the entries that do not.</summary>
public sealed record MerchantBooksCheck(IReadOnlyList<Guid> UnattributedEntries)
{
    public bool AddUp => UnattributedEntries.Count == 0;
}

/// <summary>
/// What a merchant reads about its money: the balance, and a statement over a period. Both are worked out from the ledger, so they
/// can never disagree with it.
/// </summary>
public sealed class MerchantAccountService(IMerchantLedger ledger, IOptions<ReconciliationOptions> reconciliation, TimeProvider time)
{
    /// <summary>A statement with no period asked for covers this many days, ending today.</summary>
    public const int DefaultDays = 30;

    public const int MaxDays = 366;

    public const int DefaultLimit = 100;

    public const int MaxLimit = 500;

    public async Task<MerchantBalanceView> GetBalanceAsync(string clientId, CancellationToken cancellationToken)
    {
        var entries = await ledger.ListEntriesAsync(clientId, cancellationToken);
        var next = await ledger.NextSettlementDueAsync(clientId, cancellationToken);
        return new MerchantBalanceView(time.GetUtcNow(), MerchantBooks.Balance(MerchantBooks.Movements(entries)), next);
    }

    /// <summary>
    /// The statement for the days <paramref name="from"/> to <paramref name="to"/> (both included, calendar days in the
    /// reconciliation time zone, so the days of the processor's daily report): by default the last 30 days. The movements come
    /// oldest first, <paramref name="limit"/> of them (100 unless asked, 1 to 500) after the first <paramref name="skip"/>.
    /// </summary>
    public async Task<MerchantStatementView> GetStatementAsync(
        string clientId,
        DateOnly? from,
        DateOnly? to,
        int? skip,
        int? limit,
        CancellationToken cancellationToken)
    {
        var zone = reconciliation.Value.Zone;
        var last = to ?? BusinessDay.Of(time.GetUtcNow(), zone);
        var first = from ?? last.AddDays(1 - DefaultDays);
        if (first > last)
        {
            throw new GatewayRuleException("INVALID_PERIOD", "from must not be after to.");
        }

        if (last.DayNumber - first.DayNumber >= MaxDays)
        {
            throw new GatewayRuleException("INVALID_PERIOD", $"A statement covers at most {MaxDays} days.");
        }

        var skipped = Math.Max(skip ?? 0, 0);
        var page = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var entries = await ledger.ListEntriesAsync(clientId, cancellationToken);
        var statement = MerchantBooks.Statement(
            MerchantBooks.Movements(entries),
            BusinessDay.Window(first, zone).Start,
            BusinessDay.Window(last, zone).End,
            skipped,
            page);
        return new MerchantStatementView(reconciliation.Value.TimeZone, first, last, skipped, page, statement);
    }

    /// <summary>Checks that every line on a merchant's account in the books belongs to a merchant's payment.</summary>
    public async Task<MerchantBooksCheck> CheckAsync(CancellationToken cancellationToken)
    {
        var entries = await ledger.ListUnattributedAsync(cancellationToken);
        return new MerchantBooksCheck([.. entries.Select(entry => entry.EntryId)]);
    }
}
