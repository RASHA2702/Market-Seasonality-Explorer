using System.Globalization;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// A payment made in a stablecoin on a payout schedule waits, through the real services and the simulated chain: it is approved as
/// soon as the crypto is received and screened, what is held for the merchant is booked then, and the merchant is sent it when its
/// day comes.
/// </summary>
public sealed class CryptoPaymentSettlementScheduleTests : IAsyncDisposable
{
    private const string Client = RupeeWorld.Client;
    private const string OtherClient = "client-b";
    private const string Wallet = "0x3333333333333333333333333333333333333333";
    private const string OtherWallet = "0x4444444444444444444444444444444444444444";
    private const string UsdcOnEthereum = "USDC@ethereum";
    private static readonly CancellationToken None = CancellationToken.None;

    // Approved at 12:00 on 24 November, before the 18:00 cut-off, so the merchant falls due at the 24th's cut-off plus a day.
    private static readonly DateTimeOffset Due = new(2026, 11, 25, 18, 0, 0, TimeSpan.Zero);

    private readonly RupeeWorld _world = new(
        Daily("18:00", 1),
        services => services.AddSingleton<ICryptoPaymentStore>(provider => new SaveCounter(provider.GetRequiredService<InMemoryCryptoPaymentStore>())));

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task APaymentOnADailySchedule_IsApproved_ThenWaitsForTheDayTheMerchantFallsDue_WithNothingSent()
    {
        var payment = await ApprovedAsync();

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, Due), (payment.Status, payment.SettlementDueAt));
        Assert.Null(payment.SettlementTransfer);
        Assert.Empty(_world.Chain.TransfersTo(Wallet, Fixtures.Usdc));
        var entries = await _world.EntriesAsync(payment);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE"], entries.Select(entry => entry.Kind));
        Assert.Equal(Fixtures.Start, entries[1].PostedAt);                                  // booked when it became payable, not when it is sent
        var terms = (StablecoinTerms)payment.Quote.Settlement;
        var balances = UsdcBalances(entries);
        Assert.Equal(-terms.Amount.Add(terms.NetworkFee).Amount, balances["liabilities:payable_to_merchants"]);
        Assert.Equal(0m, balances["liabilities:funds_held_for_customers"]);                 // the customer has paid and is owed nothing
        Assert.Equal(payment.Deposit!.Amount.Amount, balances["assets:hot_wallet:" + payment.DepositProvider]);   // all of it is still in custody
    }

    [Fact]
    public async Task TheSweepFindsItEveryTime_AndLeavesItAloneUntilItFallsDue()
    {
        var payment = await ApprovedAsync();
        var (updatedAt, events, saves) = (payment.UpdatedAt, payment.Events.Count, Saves);

        await _world.Payments.ProcessPendingAsync(None);
        await _world.ProcessAsync(payment);
        _world.Time.Advance(Due - _world.Time.GetUtcNow() - TimeSpan.FromTicks(1));         // the last moment before the day
        await _world.Payments.ProcessPendingAsync(None);
        await _world.ProcessAsync(payment);

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, Due, updatedAt, events), (payment.Status, payment.SettlementDueAt, payment.UpdatedAt, payment.Events.Count));
        Assert.Equal(saves, Saves);                                                         // a payment that has to wait is not written again, however often it is looked at
        Assert.Equal(2, (await _world.EntriesAsync(payment)).Count);
        Assert.Empty(_world.Chain.TransfersTo(Wallet, Fixtures.Usdc));
    }

    [Fact]
    public async Task TheMerchantIsSent_TheMomentItFallsDue_AndTheDueTimeDoesNotChange()
    {
        var payment = await ApprovedAsync();

        _world.Time.Advance(Due - _world.Time.GetUtcNow());
        await _world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.SettlementSent, Due), (payment.Status, payment.SettlementDueAt));
        Assert.Equal(Due, payment.Events[^1].OccurredAt);
        var terms = (StablecoinTerms)payment.Quote.Settlement;
        var toMerchant = Assert.Single(_world.Chain.TransfersTo(Wallet, Fixtures.Usdc));
        Assert.Equal(terms.Amount, toMerchant.Amount);
        var entries = await _world.EntriesAsync(payment);
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"], entries.Select(entry => entry.Kind));
        Assert.Equal((Fixtures.Start, Due), (entries[1].PostedAt, entries[2].PostedAt));
        Assert.Equal(payment.SettlementTransfer!.TransactionHash, entries[2].External!.Id);

        _world.Chain.Mine(RupeeWorld.Required);
        await _world.ProcessAsync(payment);

        Assert.Equal((CryptoPaymentStatus.Completed, Due), (payment.Status, payment.SettlementDueAt));
        var balances = UsdcBalances(await _world.EntriesAsync(payment));
        Assert.Equal(0m, balances["liabilities:payable_to_merchants"]);                     // paid, and owed nothing
        Assert.Equal(0m, balances["liabilities:funds_held_for_customers"]);
    }

    [Fact]
    public async Task WhileItWaits_TheMerchantsBooksShowTheMoneyAsWaitingToSettle_AndOnceItIsSentTheyShowNone()
    {
        var accounts = _world.Services.GetRequiredService<MerchantAccountService>();
        var payment = await ApprovedAsync();
        var terms = (StablecoinTerms)payment.Quote.Settlement;

        var waiting = await accounts.GetBalanceAsync(Client, None);
        var statement = await accounts.GetStatementAsync(Client, null, null, null, null, None);

        var held = Assert.Single(waiting.Balance.WaitingToSettle);
        Assert.Equal(terms.Amount.Add(terms.NetworkFee), held);
        Assert.Empty(waiting.Balance.OwedToGateway);
        Assert.Equal(Due, waiting.NextSettlementAt);                                        // and the balance says when the merchant is next paid
        Assert.Equal(
            [MerchantMovementType.ServiceFee, MerchantMovementType.Gst, MerchantMovementType.SettlementDue],
            statement.Statement.Movements.Select(movement => movement.Type));

        _world.Time.Advance(Due - _world.Time.GetUtcNow());
        await _world.Payments.ProcessPendingAsync(None);

        var settled = await accounts.GetBalanceAsync(Client, None);
        Assert.Empty(settled.Balance.WaitingToSettle);
        Assert.Null(settled.NextSettlementAt);
        var sent = await accounts.GetStatementAsync(Client, null, null, null, null, None);
        Assert.Equal(
            [MerchantMovementType.ServiceFee, MerchantMovementType.Gst, MerchantMovementType.SettlementDue, MerchantMovementType.SettlementSent, MerchantMovementType.NetworkFee],
            sent.Statement.Movements.Select(movement => movement.Type));
        Assert.True((await accounts.CheckAsync(None)).AddUp);
    }

    [Fact]
    public async Task ADueTimeIsFixedWhenThePaymentIsApproved_AChangeOfTheMerchantsScheduleDoesNotMoveIt()
    {
        var terms = new ScheduleTerms(new Dictionary<string, MerchantScheduleTerms> { [Client] = new(SettlementMode.Daily, new TimeOnly(18, 0), 1) });
        await using var world = new RupeeWorld(Settings(), services => UseTerms(services, terms));
        await world.UseWalletAsync(Wallet);
        var payment = await world.CreateAsync(10_000m, settleIn: null);
        await world.PayAsync(payment);

        terms.Set(Client, new MerchantScheduleTerms(SettlementMode.Immediate));
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, Due), (payment.Status, payment.SettlementDueAt));

        world.Time.Advance(Due - world.Time.GetUtcNow());
        await world.Payments.ProcessPendingAsync(None);

        Assert.Equal(CryptoPaymentStatus.SettlementSent, payment.Status);
    }

    [Fact]
    public async Task TwoMerchantsOnDifferentSchedules_ApprovedAtTheSameMoment_AreEachPaidOnTheirOwn()
    {
        var terms = new ScheduleTerms(new Dictionary<string, MerchantScheduleTerms>
        {
            [Client] = new(SettlementMode.Daily, new TimeOnly(18, 0), 2),
            [OtherClient] = new(SettlementMode.Immediate),
        });
        await using var world = new RupeeWorld(Settings(), services => UseTerms(services, terms));
        var slow = await ApprovedForAsync(world, Client, Wallet);
        var quick = await ApprovedForAsync(world, OtherClient, OtherWallet);

        Assert.Equal((CryptoPaymentStatus.ReadyToSettle, new DateTimeOffset(2026, 11, 26, 18, 0, 0, TimeSpan.Zero)), (slow.Status, slow.SettlementDueAt));
        Assert.Equal(CryptoPaymentStatus.SettlementSent, quick.Status);
        Assert.Equal(Fixtures.Start, quick.SettlementDueAt);                                // on the standard schedule it falls due the moment it is approved
        Assert.Empty(world.Chain.TransfersTo(Wallet, Fixtures.Usdc));
        Assert.Single(world.Chain.TransfersTo(OtherWallet, Fixtures.Usdc));
        var accounts = world.Services.GetRequiredService<MerchantAccountService>();
        Assert.Equal(slow.SettlementDueAt, (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);
        Assert.Null((await accounts.GetBalanceAsync(OtherClient, None)).NextSettlementAt);   // paid at once: nothing of its waits
    }

    [Fact]
    public async Task TheNextSettlement_IsTheEarliestOfTheMerchantsWaitingPayments_AndMovesOnAsEachIsSent()
    {
        var accounts = _world.Services.GetRequiredService<MerchantAccountService>();
        await _world.UseWalletAsync(Wallet);
        Assert.Null((await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);        // nothing is waiting yet
        var first = await _world.CreateAsync(10_000m, settleIn: null);
        await _world.PayAsync(first);                                                        // 12:00 on the 24th: falls due at 18:00 on the 25th
        _world.Time.Advance(TimeSpan.FromHours(7));                                          // 19:00, after the cut-off
        var second = await _world.CreateAsync(10_000m, settleIn: null);
        await _world.PayAsync(second);                                                       // a day later: 18:00 on the 26th

        Assert.Equal((Due, Due.AddDays(1)), (first.SettlementDueAt, second.SettlementDueAt));
        Assert.Equal(Due, (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);

        _world.Time.Advance(Due - _world.Time.GetUtcNow());
        await _world.Payments.ProcessPendingAsync(None);
        Assert.Equal((CryptoPaymentStatus.SettlementSent, CryptoPaymentStatus.ReadyToSettle), (first.Status, second.Status));
        Assert.Equal(Due.AddDays(1), (await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);

        _world.Time.Advance(TimeSpan.FromDays(1));
        await _world.Payments.ProcessPendingAsync(None);
        Assert.Null((await accounts.GetBalanceAsync(Client, None)).NextSettlementAt);
    }

    [Fact]
    public async Task WithNoScheduleSet_TheMerchantIsSentAtOnce_AsItAlwaysWas_ButTheBooksNowShowTheTwoSteps()
    {
        await using var standard = new RupeeWorld(Settings());
        await standard.UseWalletAsync(Wallet);
        var payment = await standard.CreateAsync(10_000m, settleIn: null);

        await standard.PayAsync(payment);

        Assert.Equal((CryptoPaymentStatus.SettlementSent, Fixtures.Start), (payment.Status, payment.SettlementDueAt));
        Assert.Equal(
            ["CRYPTO_RECEIVED", "CRYPTO_SETTLEMENT_DUE", "CRYPTO_SENT"],
            (await standard.EntriesAsync(payment)).Select(entry => entry.Kind));
    }

    [Fact]
    public async Task APaymentPaidOutInRupees_IsNotScheduled_ItIsSoldAndPaidAsBefore()
    {
        await _world.UseUpiAddressAsync();
        var payment = await _world.CreateAsync(10_000m);

        await _world.PayAsync(payment);

        Assert.Equal((CryptoPaymentStatus.Completed, null), (payment.Status, payment.SettlementDueAt));
        Assert.Equal(["CRYPTO_RECEIVED", "CRYPTO_SOLD", "RUPEE_PAYOUT"], (await _world.EntriesAsync(payment)).Select(entry => entry.Kind));
    }

    // ---- helpers ----

    /// <summary>How many times a payment has been saved, since the world began.</summary>
    private int Saves => ((SaveCounter)_world.Services.GetRequiredService<ICryptoPaymentStore>()).Saves;

    /// <summary>A payment of ten thousand rupees in USDC, paid and processed until it is approved, paid to <see cref="Wallet"/>.</summary>
    private async Task<CryptoPaymentOrder> ApprovedAsync()
    {
        await _world.UseWalletAsync(Wallet);
        var payment = await _world.CreateAsync(10_000m, settleIn: null);
        await _world.PayAsync(payment);
        return payment;
    }

    private static async Task<CryptoPaymentOrder> ApprovedForAsync(RupeeWorld world, string client, string wallet)
    {
        var settlement = world.Services.GetRequiredService<SettlementService>();
        var (registered, _) = await settlement.RegisterAsync(client, "ethereum", wallet, null, None);
        if (registered.Status == SettlementWalletStatus.UnderReview)
        {
            await settlement.ApproveAsync(registered.WalletId, "officer", "Test wallet, approved for this scenario.", None);
        }

        var payment = await world.Payments.CreateAsync(client, new CreateCryptoPaymentCommand("INR", 10_000m, UsdcOnEthereum, SandboxCustomerDirectory.Verified, null), None);
        await world.PayAsync(payment);
        return payment;
    }

    private static Dictionary<string, decimal> UsdcBalances(IReadOnlyList<JournalEntry> entries) =>
        LedgerBalances.Compute(entries)
            .Where(balance => balance.Asset.ToString() == UsdcOnEthereum)
            .ToDictionary(balance => balance.Account, balance => balance.DebitMinusCredit);

    private static void UseTerms(IServiceCollection services, ScheduleTerms terms)
    {
        services.RemoveAll<IConfiguredMerchants>();
        services.AddSingleton<IConfiguredMerchants>(terms);
    }

    private static Dictionary<string, string?> Settings() => new() { ["Gateway:Settlement:CoolingOffHours"] = "0" };

    private static Dictionary<string, string?> Daily(string cutOff, int delayDays) => new()
    {
        ["Gateway:Settlement:CoolingOffHours"] = "0",
        ["Gateway:Settlement:Schedule:Mode"] = "Daily",
        ["Gateway:Settlement:Schedule:CutOff"] = cutOff,
        ["Gateway:Settlement:Schedule:DelayDays"] = delayDays.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>A store that counts the times a payment is saved, and otherwise does what the one it wraps does.</summary>
public sealed class SaveCounter(ICryptoPaymentStore inner) : ICryptoPaymentStore
{
    private int _saves;

    public int Saves => Volatile.Read(ref _saves);

    public Task AddAsync(CryptoPaymentOrder payment, CancellationToken cancellationToken) => inner.AddAsync(payment, cancellationToken);

    public Task<CryptoPaymentOrder?> FindAsync(Guid paymentId, CancellationToken cancellationToken) => inner.FindAsync(paymentId, cancellationToken);

    public Task SaveAsync(CryptoPaymentOrder payment, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _saves);
        return inner.SaveAsync(payment, journalEntries, cancellationToken);
    }

    public Task<IReadOnlyList<Guid>> FindByStatusAsync(IReadOnlyCollection<CryptoPaymentStatus> statuses, CancellationToken cancellationToken) =>
        inner.FindByStatusAsync(statuses, cancellationToken);

    public Task<IReadOnlyList<Guid>> ListActionableAsync(DateTimeOffset expiredSince, CancellationToken cancellationToken) =>
        inner.ListActionableAsync(expiredSince, cancellationToken);

    public Task<CustomerVolume> GetCustomerVolumeAsync(
        string clientId,
        string customerId,
        AssetId pivotCurrency,
        DateTimeOffset daySince,
        DateTimeOffset monthSince,
        Guid excludeOrderId,
        CancellationToken cancellationToken) =>
        inner.GetCustomerVolumeAsync(clientId, customerId, pivotCurrency, daySince, monthSince, excludeOrderId, cancellationToken);
}
