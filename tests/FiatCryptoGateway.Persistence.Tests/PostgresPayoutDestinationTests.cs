using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>A merchant's bank accounts and UPI addresses, kept in a real PostgreSQL.</summary>
[Collection(SharedPostgres.Name)]
public sealed class PostgresPayoutDestinationTests(PostgresFixture fixture)
{
    private const string Merchant = "Acme Foods Private Limited";
    private const string Ifsc = SandboxBeneficiaries.TestIfsc;
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PayoutDestinations_AreStoredWithTheirHistory()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var payouts = first.GetRequiredService<PayoutDestinationService>();
        var (bank, _) = await payouts.RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, "Main", None);
        var (upi, _) = await payouts.RegisterUpiAddressAsync(merchant, Merchant, SandboxBeneficiaries.UpiDifferent, null, None);
        await payouts.ApproveAsync(upi.DestinationId, "officer", "The proprietor's own address, confirmed by phone.", None);
        time.Advance(TimeSpan.FromHours(30));
        var (replacement, _) = await payouts.RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankMatchingOther, Ifsc, null, None);

        // Another instance shares nothing with the first except the database.
        await using var second = fixture.BuildServices(time);
        var reloaded = await second.GetRequiredService<IPayoutDestinationStore>().GetAsync(merchant, None);

        Assert.Equal(4, reloaded.Version);                       // two registrations, an approval, a replacement
        Assert.Equal([bank.DestinationId, upi.DestinationId, replacement.DestinationId], reloaded.Destinations.Select(destination => destination.DestinationId));
        var storedBank = reloaded.Find(bank.DestinationId)!;
        Assert.Equal(
            (PayoutDestinationKind.BankAccount, SandboxBeneficiaries.Provider, "Test Bank XXXX0001", "Main", Merchant, NameMatch.Matched, DestinationRisk.Low),
            (storedBank.Kind, storedBank.Provider, storedBank.Display, storedBank.Label, storedBank.HolderName, storedBank.NameMatch, storedBank.Risk));
        Assert.Equal(bank.Reference, storedBank.Reference);
        Assert.Equal((Start, Start.AddHours(24)), (storedBank.RegisteredAt, storedBank.UsableFrom));         // the cooling-off period is kept as it was
        Assert.Equal(replacement.UsableFrom, storedBank.RetiredAt);                                    // scheduled to hand over
        var storedUpi = reloaded.Find(upi.DestinationId)!;
        Assert.Equal((PayoutDestinationKind.UpiAddress, NameMatch.Different, "Unrelated Holder Traders"), (storedUpi.Kind, storedUpi.NameMatch, storedUpi.HolderName));
        Assert.Equal(
            [(PayoutDestinationActionKind.Registered, merchant, (string?)null), (PayoutDestinationActionKind.Approved, "officer", "The proprietor's own address, confirmed by phone.")],
            storedUpi.History.Select(action => (action.Kind, action.Actor, action.Reason)));
        Assert.Equal(upi.DestinationId, (await second.GetRequiredService<PayoutDestinationService>().CurrentAsync(merchant, PayoutDestinationKind.UpiAddress, None))!.DestinationId);
        Assert.Equal(merchant, await second.GetRequiredService<IPayoutDestinationStore>().FindOwnerAsync(upi.DestinationId, None));
        Assert.Null(await second.GetRequiredService<IPayoutDestinationStore>().FindOwnerAsync(Guid.NewGuid(), None));
    }

    [Fact]
    public async Task WhatThePartnerSaidAboutTheHolder_IsKeptAsItWas()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (blocked, _) = await payouts.RegisterUpiAddressAsync(merchant, Merchant, SandboxBeneficiaries.UpiBlocked, null, None);

        var stored = (await services.GetRequiredService<IPayoutDestinationStore>().GetAsync(merchant, None)).Find(blocked.DestinationId)!;

        Assert.Equal((PayoutDestinationStatus.UnderReview, DestinationRisk.Blocked, NameMatch.Different, "Sanctioned Test Holder"), (stored.Status, stored.Risk, stored.NameMatch, stored.HolderName));
    }

    [Fact]
    public async Task AMerchantWithNoDestinations_HasAnEmptyOneAtVersionZero()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);

        var payouts = await services.GetRequiredService<IPayoutDestinationStore>().GetAsync(merchant, None);

        Assert.Equal((0, merchant), (payouts.Version, payouts.ClientId));
        Assert.Empty(payouts.Destinations);
    }

    [Fact]
    public async Task Merchants_SeeOnlyTheirOwnDestinations()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchantA = await PostgresOrders.NewMerchantAsync(services);
        var merchantB = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (forA, _) = await payouts.RegisterBankAccountAsync(merchantA, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        var (forB, _) = await payouts.RegisterUpiAddressAsync(merchantB, Merchant, SandboxBeneficiaries.UpiMatching, null, None);
        var store = services.GetRequiredService<IPayoutDestinationStore>();

        var seenByA = await store.GetAsync(merchantA, None);
        var seenByB = await store.GetAsync(merchantB, None);

        Assert.Equal([forA.DestinationId], seenByA.Destinations.Select(destination => destination.DestinationId));
        Assert.Equal([forB.DestinationId], seenByB.Destinations.Select(destination => destination.DestinationId));
        Assert.Equal([forA.DestinationId], (await payouts.ListAsync(merchantA, None)).Select(destination => destination.DestinationId));
        Assert.Equal(merchantB, await store.FindOwnerAsync(forB.DestinationId, None));
    }

    [Fact]
    public async Task ACopyThatWasSaved_CanBeChangedAndSavedAgain()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostOrders(services);
        var store = services.GetRequiredService<IPayoutDestinationStore>();
        var payouts = await store.GetAsync(merchant, None);
        var destination = payouts.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, merchant, Start, TimeSpan.Zero, out _);
        await store.SaveAsync(payouts, None);
        Assert.Equal(1, payouts.Version);

        payouts.Disable(destination.DestinationId, merchant, "Closed the account.", Start.AddHours(1));
        await store.SaveAsync(payouts, None);

        var reloaded = await store.GetAsync(merchant, None);
        Assert.Equal((2, PayoutDestinationStatus.Disabled), (reloaded.Version, reloaded.Destinations[0].Status));
        Assert.Equal("Closed the account.", reloaded.Destinations[0].History[^1].Reason);
    }

    private static Task<string> PostOrders(ServiceProvider services) => PostgresOrders.NewMerchantAsync(services);

    [Fact]
    public async Task AStaleCopy_CannotOverwriteANewerChange()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var store = services.GetRequiredService<IPayoutDestinationStore>();
        var first = await store.GetAsync(merchant, None);
        var second = await store.GetAsync(merchant, None);
        first.Register(Guid.NewGuid(), Check("bnf_1"), Merchant, null, merchant, Start, TimeSpan.Zero, out _);
        await store.SaveAsync(first, None);

        second.Register(Guid.NewGuid(), Check("bnf_2"), Merchant, null, merchant, Start, TimeSpan.Zero, out _);

        await Assert.ThrowsAsync<PayoutDestinationConcurrencyException>(() => store.SaveAsync(second, None));
        Assert.Single((await store.GetAsync(merchant, None)).Destinations);
    }

    [Fact]
    public async Task Changes_QueueTheMerchantsNotificationsInTheSameTransaction()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var outbox = services.GetRequiredService<IOutbox>();
        var store = services.GetRequiredService<IPayoutDestinationStore>();
        var (destination, _) = await payouts.RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);
        var stale = await store.GetAsync(merchant, None);
        await payouts.ApproveAsync(destination.DestinationId, "officer", "Checked.", None);

        stale.Reject(destination.DestinationId, "officer", "Changed my mind.", Start);
        await Assert.ThrowsAsync<PayoutDestinationConcurrencyException>(() => store.SaveAsync(stale, None));

        // One notification per change that was saved; none for the refused one.
        var queued = await outbox.ListForAggregateAsync(destination.DestinationId, None);
        Assert.Equal([1, 2], queued.Select(message => message.Sequence));
    }

    [Fact]
    public async Task UnderReviewDestinations_AreListedLongestWaitingFirst()
    {
        var time = new ManualTimeProvider(Start);
        await using var services = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (older, _) = await payouts.RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankDifferent, Ifsc, null, None);
        time.Advance(TimeSpan.FromMinutes(5));
        var (newer, _) = await payouts.RegisterUpiAddressAsync(merchant, Merchant, SandboxBeneficiaries.UpiSimilar, null, None);

        var queue = (await payouts.ListForReviewAsync(None)).Where(destination => destination.ClientId == merchant).ToList();

        Assert.Equal([older.DestinationId, newer.DestinationId], queue.Select(destination => destination.DestinationId));
        Assert.Equal(("Unrelated Holder Traders", NameMatch.Different), (queue[0].HolderName, queue[0].NameMatch));
        Assert.Equal((PayoutDestinationKind.UpiAddress, NameMatch.Similar), (queue[1].Kind, queue[1].NameMatch));
    }

    [Fact]
    public async Task TheAccountNumber_IsNowhereInTheDatabase_NorInAWebhook()
    {
        await using var services = fixture.BuildServices(new ManualTimeProvider(Start));
        var merchant = await PostgresOrders.NewMerchantAsync(services);
        var payouts = services.GetRequiredService<PayoutDestinationService>();
        var (bank, _) = await payouts.RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, "Main", None);
        var (upi, _) = await payouts.RegisterUpiAddressAsync(merchant, Merchant, SandboxBeneficiaries.UpiMatching, null, None);
        await payouts.DisableByMerchantAsync(merchant, upi.DestinationId, None);

        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        foreach (var secret in new[] { SandboxBeneficiaries.BankMatching, "test.merchant" })
        {
            Assert.Equal(0L, await Count(connection, "SELECT count(*) FROM gateway.payout_destination d WHERE d.client_id = @client AND d::text LIKE @pattern", merchant, secret));
            Assert.Equal(0L, await Count(connection, "SELECT count(*) FROM gateway.payout_destination_action a JOIN gateway.payout_destination d USING (destination_id) WHERE d.client_id = @client AND a::text LIKE @pattern", merchant, secret));
            Assert.Equal(0L, await Count(connection, "SELECT count(*) FROM ops.outbox_message m WHERE m.client_id = @client AND m.payload::text LIKE @pattern", merchant, secret));
        }

        const string Notifications = "SELECT count(*) FROM ops.outbox_message m WHERE m.client_id = @client AND m.aggregate_type = 'payout_destination' AND m.aggregate_id = @id::uuid";
        Assert.Equal(1L, await Count(connection, Notifications, merchant, bank.DestinationId.ToString()));       // registered
        Assert.Equal(2L, await Count(connection, Notifications, merchant, upi.DestinationId.ToString()));        // registered, then withdrawn
    }

    [Fact]
    public async Task ADestinationReplacedByAnotherInstance_IsSeenAsReplaced()
    {
        var time = new ManualTimeProvider(Start);
        await using var first = fixture.BuildServices(time);
        await using var second = fixture.BuildServices(time);
        var merchant = await PostgresOrders.NewMerchantAsync(first);
        var (old, _) = await first.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankMatching, Ifsc, null, None);
        time.Advance(TimeSpan.FromHours(24));
        var (replacement, _) = await second.GetRequiredService<PayoutDestinationService>().RegisterBankAccountAsync(merchant, Merchant, SandboxBeneficiaries.BankMatchingOther, Ifsc, null, None);

        time.Advance(TimeSpan.FromHours(24));

        var current = await first.GetRequiredService<PayoutDestinationService>().CurrentAsync(merchant, PayoutDestinationKind.BankAccount, None);
        Assert.Equal(replacement.DestinationId, current!.DestinationId);
        var listed = await first.GetRequiredService<PayoutDestinationService>().ListAsync(merchant, None);
        Assert.Equal(("Active", "Replaced"), (PayoutDestinationView.Status(listed[0], time.GetUtcNow()), PayoutDestinationView.Status(listed[1], time.GetUtcNow())));
        Assert.Equal(old.DestinationId, listed[1].DestinationId);
    }

    private static BeneficiaryCheck Check(string reference) =>
        new("test-partner", reference, PayoutDestinationKind.BankAccount, "Test Bank XXXX0001", Merchant, DestinationRisk.Low);

    private static async Task<long> Count(NpgsqlConnection connection, string sql, string client, string value)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("client", client);
        if (sql.Contains("@pattern", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("pattern", $"%{value}%");
        }

        if (sql.Contains("@id", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("id", value);
        }

        return (long)(await command.ExecuteScalarAsync())!;
    }
}
