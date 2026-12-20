using System.Globalization;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;

namespace FiatCryptoGateway.Tests;

/// <summary>What a merchant's journal entries mean to the merchant: movements, balances, totals and statements.</summary>
public sealed class MerchantBooksTests
{
    private static readonly Guid OrderA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OrderB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static Money Rupees(decimal amount) => new(amount, Fixtures.Inr);

    private static Money Usdc(decimal amount) => new(amount, Fixtures.Usdc);

    private static Money Ether(decimal amount) => new(amount, Fixtures.Ether);

    private static LedgerAccount Account(string code, Money money) => new(code, money.Asset.Id);

    /// <summary>An entry with the lines given and, for each asset, one line on a counter account that makes it balance.</summary>
    private static JournalEntry Entry(string kind, Guid? order, DateTimeOffset at, params (string Code, EntrySide Side, Money Amount)[] lines)
    {
        var builder = new JournalEntryBuilder();
        foreach (var (code, side, amount) in lines)
        {
            _ = side == EntrySide.Debit ? builder.Debit(Account(code, amount), amount) : builder.Credit(Account(code, amount), amount);
        }

        foreach (var asset in lines.GroupBy(line => line.Amount.Asset.Id))
        {
            var net = asset.Sum(line => line.Side == EntrySide.Debit ? line.Amount.Amount : -line.Amount.Amount);
            var counter = LedgerAccount.PspClearing("test", asset.Key);
            var gap = new Money(Math.Abs(net), asset.First().Amount.Asset);
            _ = net > 0 ? builder.Credit(counter, gap) : builder.Debit(counter, gap);
        }

        return builder.Build(kind, order, at);
    }

    private static List<string> Amounts(IReadOnlyList<Money> amounts) => [.. amounts.Select(amount => amount.ToString())];

    /// <summary>
    /// A merchant's entries over five days. Order A: a payment in rupees settled in USDC (the fee, the GST and the settlement due, then
    /// sent with the network's fee kept), refunded in part, later disputed for the rest, and the dispute won. Order B: a payment in
    /// ether that is still waiting to be sent.
    /// </summary>
    private static List<JournalEntry> Sample() =>
    [
        Entry(
            EntryKinds.CryptoPurchased,
            OrderA,
            Noon,
            (AccountCodes.ServiceFees, EntrySide.Credit, Rupees(150m)),
            (AccountCodes.GstPayable, EntrySide.Credit, Rupees(27m)),
            (AccountCodes.PayableToMerchants, EntrySide.Credit, Usdc(115.331843m)),
            (AccountCodes.Spread, EntrySide.Credit, Usdc(0.57m))),
        Entry(
            EntryKinds.CryptoSent,
            OrderA,
            Noon.AddHours(1),
            (AccountCodes.PayableToMerchants, EntrySide.Debit, Usdc(115.331843m)),
            (AccountCodes.NetworkFeeRecovery, EntrySide.Credit, Usdc(1.5m))),
        Entry(
            EntryKinds.CryptoPurchased,
            OrderB,
            Noon.AddDays(1),
            (AccountCodes.ServiceFees, EntrySide.Credit, Ether(0.01m)),
            (AccountCodes.PayableToMerchants, EntrySide.Credit, Ether(0.5m))),
        Entry(EntryKinds.FiatRefunded, OrderA, Noon.AddDays(2), (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(2_500m))),
        Entry(EntryKinds.Chargeback, OrderA, Noon.AddDays(3), (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(7_500m))),
        Entry(EntryKinds.ChargebackReversed, OrderA, Noon.AddDays(4), (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, Rupees(7_500m))),
    ];

    [Theory]
    [InlineData(AccountCodes.PayableToMerchants, EntrySide.Credit, EntryKinds.CryptoPurchased, MerchantMovementType.SettlementDue)]
    [InlineData(AccountCodes.PayableToMerchants, EntrySide.Credit, EntryKinds.CryptoSold, MerchantMovementType.SettlementDue)]
    [InlineData(AccountCodes.PayableToMerchants, EntrySide.Debit, EntryKinds.CryptoSent, MerchantMovementType.SettlementSent)]
    [InlineData(AccountCodes.PayableToMerchants, EntrySide.Debit, EntryKinds.RupeePayout, MerchantMovementType.SettlementSent)]
    [InlineData(AccountCodes.ServiceFees, EntrySide.Credit, EntryKinds.CryptoPurchased, MerchantMovementType.ServiceFee)]
    [InlineData(AccountCodes.GstPayable, EntrySide.Credit, EntryKinds.CryptoPurchased, MerchantMovementType.Gst)]
    [InlineData(AccountCodes.NetworkFeeRecovery, EntrySide.Credit, EntryKinds.CryptoSent, MerchantMovementType.NetworkFee)]
    [InlineData(AccountCodes.NetworkFeeRecovery, EntrySide.Credit, EntryKinds.CryptoSold, MerchantMovementType.NetworkFee)]
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Debit, EntryKinds.FiatRefunded, MerchantMovementType.Refund)]
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Debit, EntryKinds.Chargeback, MerchantMovementType.Chargeback)]
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Credit, EntryKinds.ChargebackReversed, MerchantMovementType.ChargebackReversed)]
    public void AMovement_HasTheTypeItsAccountSideAndKindGive(string account, EntrySide side, string kind, MerchantMovementType type)
    {
        var entry = Entry(kind, OrderA, Noon, (account, side, Rupees(10m)));

        var movement = Assert.Single(MerchantBooks.Movements([entry]));

        Assert.Equal((type, account, side), (movement.Type, movement.Account, movement.Side));
    }

    [Theory]
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Debit, EntryKinds.CryptoPurchased)]   // owed, but by no refund or chargeback
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Credit, EntryKinds.FiatRefunded)]     // given back, but by no reversed chargeback
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Credit, EntryKinds.Chargeback)]
    [InlineData(AccountCodes.ReceivableFromMerchants, EntrySide.Debit, EntryKinds.ChargebackReversed)]
    [InlineData(AccountCodes.ServiceFees, EntrySide.Debit, EntryKinds.CryptoPurchased)]               // a fee given back
    [InlineData(AccountCodes.GstPayable, EntrySide.Debit, EntryKinds.CryptoPurchased)]
    [InlineData(AccountCodes.NetworkFeeRecovery, EntrySide.Debit, EntryKinds.CryptoSent)]
    [InlineData(AccountCodes.NetworkFeeRecovery, EntrySide.Credit, EntryKinds.CryptoRefunded)]        // kept from a customer's refund, not charged to the merchant
    public void ALineNothingExplains_IsStillShown_AsOther(string account, EntrySide side, string kind)
    {
        var entry = Entry(kind, OrderA, Noon, (account, side, Rupees(10m)));

        var movement = Assert.Single(MerchantBooks.Movements([entry]));

        Assert.Equal(MerchantMovementType.Other, movement.Type);
    }

    [Fact]
    public void AMovement_CarriesItsEntryItsPaymentItsKindItsTimeAndItsAmount()
    {
        var at = Noon.AddMinutes(7);
        var entry = Entry(EntryKinds.CryptoPurchased, OrderA, at, (AccountCodes.ServiceFees, EntrySide.Credit, Rupees(150m)));

        var movement = Assert.Single(MerchantBooks.Movements([entry]));

        Assert.Equal(
            (entry.EntryId, OrderA, EntryKinds.CryptoPurchased, at, "150.00 INR"),
            (movement.EntryId, movement.OrderId, movement.Kind, movement.At, movement.Amount.ToString()));
    }

    [Fact]
    public void LinesOnTheGatewaysOwnAccounts_AndEntriesOfNoPayment_AreNotTheMerchantsToSee()
    {
        var gateways = Entry(
            EntryKinds.CryptoPurchased,
            OrderA,
            Noon,
            (AccountCodes.Spread, EntrySide.Credit, Usdc(0.5m)),
            (AccountCodes.FxGainLoss, EntrySide.Credit, Rupees(1m)),
            (LedgerAccount.FundsHeldForCustomers(Fixtures.Inr.Id).Code, EntrySide.Debit, Rupees(10m)),
            (LedgerAccount.HotWallet("custodian", Fixtures.Usdc.Id).Code, EntrySide.Debit, Usdc(2m)));
        var ofNoPayment = Entry(EntryKinds.CryptoPurchased, null, Noon, (AccountCodes.PayableToMerchants, EntrySide.Credit, Usdc(5m)));

        Assert.Empty(MerchantBooks.Movements([gateways, ofNoPayment]));
    }

    [Fact]
    public void TheMovementsOfSeveralEntries_KeepTheOrderOfTheEntriesAndTheirLines()
    {
        var first = Entry(
            EntryKinds.CryptoPurchased,
            OrderA,
            Noon,
            (AccountCodes.ServiceFees, EntrySide.Credit, Rupees(150m)),
            (AccountCodes.GstPayable, EntrySide.Credit, Rupees(27m)),
            (AccountCodes.PayableToMerchants, EntrySide.Credit, Usdc(115m)));
        var second = Entry(EntryKinds.CryptoSent, OrderA, Noon.AddMinutes(1), (AccountCodes.PayableToMerchants, EntrySide.Debit, Usdc(115m)));

        var types = MerchantBooks.Movements([first, second]).Select(movement => movement.Type).ToList();

        Assert.Equal(
            [MerchantMovementType.ServiceFee, MerchantMovementType.Gst, MerchantMovementType.SettlementDue, MerchantMovementType.SettlementSent],
            types);
    }

    [Fact]
    public void TheBalance_IsWhatIsDueLessWhatWasSent_AndWhatIsOwedLessWhatWasGivenBack_ForEachAsset()
    {
        var balance = MerchantBooks.Balance(MerchantBooks.Movements(Sample()));

        Assert.Equal([Ether(0.5m).ToString()], Amounts(balance.WaitingToSettle));   // the USDC was sent, the ether is waiting
        Assert.Equal(["2500.00 INR"], Amounts(balance.OwedToGateway));              // 2,500 refunded; 7,500 disputed and won back
    }

    [Fact]
    public void ABalanceThatIsZero_IsLeftOut_AndTheOthersAreOrderedByAsset()
    {
        var movements = MerchantBooks.Movements(
        [
            Entry(
                EntryKinds.CryptoPurchased,
                OrderA,
                Noon,
                (AccountCodes.PayableToMerchants, EntrySide.Credit, Usdc(10m)),
                (AccountCodes.PayableToMerchants, EntrySide.Credit, Rupees(5m)),
                (AccountCodes.PayableToMerchants, EntrySide.Credit, Ether(1m))),
            Entry(EntryKinds.CryptoSent, OrderA, Noon.AddMinutes(1), (AccountCodes.PayableToMerchants, EntrySide.Debit, Usdc(10m))),
        ]);

        var waiting = MerchantBooks.Balance(movements).WaitingToSettle;

        Assert.Equal([Ether(1m).ToString(), "5.00 INR"], Amounts(waiting)); // ETH@ethereum sorts before INR; the USDC came to nothing
    }

    [Fact]
    public void WhatAMerchantOwes_IsTheReceivableBalanceOfOneAsset_AndIsTheFigureTheBalanceShows()
    {
        var entries = Sample();

        Assert.Equal(2_500m, MerchantBooks.Owed(entries, Fixtures.Inr.Id));   // the refund, plus the dispute less the dispute won
        Assert.Equal(0m, MerchantBooks.Owed(entries, Fixtures.Usdc.Id));      // owed in no other asset
        Assert.Equal(0m, MerchantBooks.Owed([], Fixtures.Inr.Id));
        Assert.Equal(
            MerchantBooks.Balance(MerchantBooks.Movements(entries)).OwedToGateway.Single().Amount,
            MerchantBooks.Owed(entries, Fixtures.Inr.Id));
        Assert.Equal(10_000m, MerchantBooks.Owed(entries.Take(entries.Count - 1), Fixtures.Inr.Id)); // before the dispute was won
    }

    private static DateTimeOffset? OwedSince(IEnumerable<JournalEntry> entries, Asset asset) => MerchantBooks.OwedSince(MerchantBooks.Movements(entries), asset.Id);

    [Fact]
    public void ADebtBegins_AtTheMovementThatTookWhatTheMerchantOwesAboveNothing_AndOwingMoreOrLessOnTopDoesNotRestartIt()
    {
        var entries = Sample();

        // The refund on day 2 began it; the dispute on day 3 made it bigger and winning it on day 4 made it smaller, but the merchant
        // never owed nothing in between.
        Assert.Equal(Noon.AddDays(2), OwedSince(entries, Fixtures.Inr));
        Assert.Equal(Noon.AddDays(2), OwedSince(entries.Take(entries.Count - 1), Fixtures.Inr));
        Assert.Equal(Noon.AddDays(2), OwedSince(entries.Take(entries.Count - 2), Fixtures.Inr));
    }

    [Fact]
    public void WhenAMerchantRepaysEverything_ItOwesNothingSince_AndANewDebtBeginsAgain()
    {
        var refunded = Entry(EntryKinds.FiatRefunded, OrderA, Noon, (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(1_000m)));
        var partlyRepaid = Entry(EntryKinds.SettlementSetOff, OrderA, Noon.AddDays(1), (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, Rupees(400m)));
        var repaid = Entry(EntryKinds.SettlementSetOff, OrderB, Noon.AddDays(2), (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, Rupees(600m)));
        var refundedAgain = Entry(EntryKinds.FiatRefunded, OrderB, Noon.AddDays(5), (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(250m)));

        Assert.Equal(Noon, OwedSince([refunded, partlyRepaid], Fixtures.Inr));                 // part repaid: the same debt
        Assert.Null(OwedSince([refunded, partlyRepaid, repaid], Fixtures.Inr));                // all repaid: no debt
        Assert.Equal(Noon.AddDays(5), OwedSince([refunded, partlyRepaid, repaid, refundedAgain], Fixtures.Inr)); // a new one
    }

    [Fact]
    public void ADebtIsOneAssetsOwn_AndAMerchantThatOwesNothingHasNoDebtToDate()
    {
        var entries = Sample();
        var usdcRefund = Entry(EntryKinds.FiatRefunded, OrderB, Noon.AddDays(6), (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Usdc(5m)));

        Assert.Null(OwedSince(entries, Fixtures.Usdc));                                         // nothing owed in USDC
        Assert.Equal(Noon.AddDays(6), OwedSince([.. entries, usdcRefund], Fixtures.Usdc));      // owed in USDC from its own day
        Assert.Equal(Noon.AddDays(2), OwedSince([.. entries, usdcRefund], Fixtures.Inr));       // the rupee debt is untouched
        Assert.Null(OwedSince([], Fixtures.Inr));
        Assert.Null(OwedSince(entries.Where(entry => entry.Kind is EntryKinds.CryptoPurchased or EntryKinds.CryptoSent), Fixtures.Inr)); // what is held for it is not a debt
    }

    [Fact]
    public void AListOfMovementsThatIsMissing_IsRefused_NotTakenForNoMovements()
    {
        var refused = Assert.Throws<ArgumentNullException>(() => MerchantBooks.OwedSince(null!, Fixtures.Inr.Id));

        Assert.Equal("movements", refused.ParamName); // refused at the door, not by whatever reads the list first
    }

    [Fact]
    public void AMerchantThatHasBeenRepaidMoreThanItOwed_IsNotInDebt()
    {
        var refunded = Entry(EntryKinds.FiatRefunded, OrderA, Noon, (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(100m)));
        var repaidTooMuch = Entry(EntryKinds.SettlementSetOff, OrderA, Noon.AddDays(1), (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, Rupees(150m)));

        Assert.Null(OwedSince([refunded, repaidTooMuch], Fixtures.Inr));
    }

    [Fact]
    public void ADebtThatBeginsAfterTheMerchantWasRepaidMoreThanItOwed_BeginsAtItsOwnMovement_NotAtTheOldOne()
    {
        var refunded = Entry(EntryKinds.FiatRefunded, OrderA, Noon, (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(100m)));
        var repaidTooMuch = Entry(EntryKinds.SettlementSetOff, OrderA, Noon.AddDays(1), (AccountCodes.ReceivableFromMerchants, EntrySide.Credit, Rupees(150m)));
        var refundedAgain = Entry(EntryKinds.FiatRefunded, OrderB, Noon.AddDays(2), (AccountCodes.ReceivableFromMerchants, EntrySide.Debit, Rupees(80m))); // from -50 to 30

        Assert.Null(OwedSince([refunded, repaidTooMuch], Fixtures.Inr));
        Assert.Equal(Noon.AddDays(2), OwedSince([refunded, repaidTooMuch, refundedAgain], Fixtures.Inr));
    }

    [Fact]
    public void ABalanceThatIsNegative_IsShown_NotHidden()
    {
        var sentWithoutBeingDue = Entry(EntryKinds.CryptoSent, OrderA, Noon, (AccountCodes.PayableToMerchants, EntrySide.Debit, Usdc(4m)));

        var balance = MerchantBooks.Balance(MerchantBooks.Movements([sentWithoutBeingDue]));

        Assert.Equal(["-4.000000 USDC@ethereum"], Amounts(balance.WaitingToSettle));
    }

    [Fact]
    public void ABalanceBefore_CountsOnlyTheMovementsBeforeThatMoment()
    {
        var movements = MerchantBooks.Movements(Sample());
        var refundedAt = Noon.AddDays(2);

        var justBefore = MerchantBooks.BalanceBefore(movements, refundedAt);
        var atThatMoment = MerchantBooks.BalanceBefore(movements, refundedAt.AddTicks(10)); // the refund is posted at exactly refundedAt

        Assert.Empty(justBefore.OwedToGateway);
        Assert.Equal(["2500.00 INR"], Amounts(atThatMoment.OwedToGateway));
        Assert.Empty(MerchantBooks.BalanceBefore(movements, Noon).WaitingToSettle);
    }

    [Fact]
    public void TheTotals_AddUpTheMovementsOfEachTypeAndAsset_AndCountThem_OrderedByTypeThenAsset()
    {
        var totals = MerchantBooks.Totals(MerchantBooks.Movements(Sample()));

        Assert.Equal(
            [
                $"SettlementDue {Ether(0.5m)} x1",
                "SettlementDue 115.331843 USDC@ethereum x1",
                "SettlementSent 115.331843 USDC@ethereum x1",
                $"ServiceFee {Ether(0.01m)} x1",
                "ServiceFee 150.00 INR x1",
                "Gst 27.00 INR x1",
                "NetworkFee 1.500000 USDC@ethereum x1",
                "Refund 2500.00 INR x1",
                "Chargeback 7500.00 INR x1",
                "ChargebackReversed 7500.00 INR x1",
            ],
            [.. totals.Select(total => $"{total.Type} {total.Amount} x{total.Count}")]);
    }

    [Fact]
    public void MovementsOfOneTypeAndAsset_AreAddedUpInOneTotal()
    {
        var movements = MerchantBooks.Movements(
        [
            Entry(EntryKinds.CryptoPurchased, OrderA, Noon, (AccountCodes.ServiceFees, EntrySide.Credit, Rupees(150m))),
            Entry(EntryKinds.CryptoPurchased, OrderB, Noon.AddMinutes(1), (AccountCodes.ServiceFees, EntrySide.Credit, Rupees(30.50m))),
        ]);

        var total = Assert.Single(MerchantBooks.Totals(movements));

        Assert.Equal((MerchantMovementType.ServiceFee, "180.50 INR", 2), (total.Type, total.Amount.ToString(), total.Count));
    }

    /// <summary>Worked out apart from <see cref="MerchantBooks"/>: what an account's lines add up to, for each asset.</summary>
    private static Dictionary<string, decimal> Net(IEnumerable<MerchantMovement> movements, string account, EntrySide grows) =>
        movements
            .Where(movement => movement.Account == account)
            .GroupBy(movement => movement.Amount.Asset.Id.ToString())
            .ToDictionary(group => group.Key, group => group.Sum(movement => movement.Side == grows ? movement.Amount.Amount : -movement.Amount.Amount));

    private static Dictionary<string, decimal> AsDictionary(IReadOnlyList<Money> amounts) =>
        amounts.ToDictionary(amount => amount.Asset.Id.ToString(), amount => amount.Amount);

    // Totals as plain, ordered text, so that two ways of adding the same movements up can be compared whatever their decimal scale.
    private static List<string> Rendered(IEnumerable<(string Type, string Asset, decimal Amount, int Count)> totals) =>
        [.. totals.Select(total => $"{total.Type} {total.Asset} {total.Amount.ToString("0.##################", CultureInfo.InvariantCulture)} x{total.Count}").Order(StringComparer.Ordinal)];

    private static decimal Of(Dictionary<string, decimal> amounts, string asset) => amounts.TryGetValue(asset, out var amount) ? amount : 0m;

    [Theory]
    [InlineData(-1, 130)]    // the whole of it
    [InlineData(25, 73)]     // the middle days
    [InlineData(-200, -100)] // before anything happened
    [InlineData(500, 600)]   // after everything
    [InlineData(47, 49)]     // around the refund
    [InlineData(0, 1)]       // from the first moment up to, not including, the settlement sent
    public void AStatement_OpeningPlusTheMovements_IsTheClosing_ForEveryAssetAndEveryPeriod(int fromHour, int toHour)
    {
        var movements = MerchantBooks.Movements(Sample());
        var from = Noon.AddHours(fromHour);
        var to = Noon.AddHours(toHour);

        var statement = MerchantBooks.Statement(movements, from, to, skip: 0, limit: 500);

        var inPeriod = movements.Where(movement => movement.At >= from && movement.At < to).ToList();
        var before = movements.Where(movement => movement.At < from).ToList();
        var waiting = Net(inPeriod, AccountCodes.PayableToMerchants, EntrySide.Credit);
        var owed = Net(inPeriod, AccountCodes.ReceivableFromMerchants, EntrySide.Debit);
        var openingWaiting = AsDictionary(statement.Opening.WaitingToSettle);
        var openingOwed = AsDictionary(statement.Opening.OwedToGateway);
        var closingWaiting = AsDictionary(statement.Closing.WaitingToSettle);
        var closingOwed = AsDictionary(statement.Closing.OwedToGateway);

        Assert.Equal(inPeriod.Count, statement.MovementCount);
        Assert.Equal(
            Rendered(inPeriod
                .GroupBy(movement => (Type: movement.Type.ToString(), Asset: movement.Amount.Asset.Id.ToString()))
                .Select(group => (group.Key.Type, group.Key.Asset, group.Sum(movement => movement.Amount.Amount), group.Count()))),
            Rendered(statement.Totals.Select(total => (total.Type.ToString(), total.Amount.Asset.Id.ToString(), total.Amount.Amount, total.Count))));
        foreach (var asset in new[] { "INR", "USDC@ethereum", Ether(1m).Asset.Id.ToString() })
        {
            Assert.Equal(Of(Net(before, AccountCodes.PayableToMerchants, EntrySide.Credit), asset), Of(openingWaiting, asset));
            Assert.Equal(Of(Net(before, AccountCodes.ReceivableFromMerchants, EntrySide.Debit), asset), Of(openingOwed, asset));
            Assert.Equal(Of(openingWaiting, asset) + Of(waiting, asset), Of(closingWaiting, asset));
            Assert.Equal(Of(openingOwed, asset) + Of(owed, asset), Of(closingOwed, asset));
        }
    }

    [Fact]
    public void AStatement_IncludesItsFirstMoment_AndLeavesOutItsLast()
    {
        var movements = MerchantBooks.Movements(Sample());

        var statement = MerchantBooks.Statement(movements, Noon.AddDays(2), Noon.AddDays(3), skip: 0, limit: 10);

        var refund = Assert.Single(statement.Movements); // posted at exactly the first moment; the chargeback at exactly the last is not in it
        Assert.Equal(MerchantMovementType.Refund, refund.Type);
        Assert.Equal(1, statement.MovementCount);
    }

    [Fact]
    public void AStatement_ListsTheMovementsOldestFirst_PagesThem_AndTotalsTheWholePeriodNotThePage()
    {
        var movements = MerchantBooks.Movements(Sample()).Reverse().ToList(); // handed over in the wrong order

        var all = MerchantBooks.Statement(movements, Noon, Noon.AddDays(10), skip: 0, limit: 100);
        var second = MerchantBooks.Statement(movements, Noon, Noon.AddDays(10), skip: 3, limit: 2);

        Assert.Equal(all.Movements.Select(movement => movement.At).Order(), all.Movements.Select(movement => movement.At));
        Assert.Equal(all.Movements.Skip(3).Take(2).Select(movement => movement.EntryId), second.Movements.Select(movement => movement.EntryId));
        Assert.Equal((all.MovementCount, all.MovementCount), (second.MovementCount, all.Movements.Count));
        Assert.Equal(all.Totals.Select(total => total.ToString()), second.Totals.Select(total => total.ToString()));
    }

    [Fact]
    public void MovementsPostedAtTheSameMoment_KeepTheOrderTheyWerePostedIn()
    {
        var entries = Sample().Take(1).ToList(); // the fee, the GST and the settlement due, all at noon
        var movements = MerchantBooks.Movements(entries);

        var statement = MerchantBooks.Statement(movements, Noon, Noon.AddDays(1), skip: 0, limit: 10);

        Assert.Equal(movements.Select(movement => movement.Type), statement.Movements.Select(movement => movement.Type));
    }

    [Fact]
    public void AStatement_NeedsASkipThatIsNotNegativeAndALimitOfAtLeastOne()
    {
        var movements = MerchantBooks.Movements(Sample());

        Assert.Throws<ArgumentOutOfRangeException>(() => MerchantBooks.Statement(movements, Noon, Noon.AddDays(1), skip: -1, limit: 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => MerchantBooks.Statement(movements, Noon, Noon.AddDays(1), skip: 0, limit: 0));
    }

    [Fact]
    public void TheAccountCodes_AreTheTextsTheBooksAlreadyHold_SoRenamingOneWouldSplitAMerchantsHistory()
    {
        Assert.Equal(
            [
                "liabilities:payable_to_merchants",
                "assets:receivable_from_merchants",
                "revenue:service_fees",
                "liabilities:gst_payable",
                "revenue:network_fee_recovery",
                "revenue:spread",
                "revenue:fx_gain_loss",
            ],
            MerchantBooks.MerchantAccountCodes);
    }

    [Fact]
    public void TheAccountCodes_AreTheOnesTheLedgerAccountsHave()
    {
        var inr = Fixtures.Inr.Id;

        Assert.Equal(
            [
                LedgerAccount.PayableToMerchants(inr).Code,
                LedgerAccount.ReceivableFromMerchants(inr).Code,
                LedgerAccount.ServiceFees(inr).Code,
                LedgerAccount.GstPayable(inr).Code,
                LedgerAccount.NetworkFeeRecovery(inr).Code,
                LedgerAccount.Spread(inr).Code,
                LedgerAccount.FxGainLoss(inr).Code,
            ],
            MerchantBooks.MerchantAccountCodes);
    }

    [Fact]
    public void OnlyTheAccountsOfAMerchantsPayments_AreMerchantAccounts()
    {
        var inr = Fixtures.Inr.Id;
        var gateways = new[]
        {
            LedgerAccount.PspClearing("processor", inr).Code,
            LedgerAccount.HotWallet("custodian", inr).Code,
            LedgerAccount.FundsHeldForCustomers(inr).Code,
            LedgerAccount.LiquidityPayable("provider", inr).Code,
            LedgerAccount.NetworkFees(inr).Code,
            LedgerAccount.ExchangeClearing("exchange", inr).Code,
            LedgerAccount.PayoutNetworkFees(inr).Code,
            LedgerAccount.OwnerFunding(inr).Code,
        };

        Assert.All(MerchantBooks.MerchantAccountCodes, code => Assert.True(MerchantBooks.IsMerchantAccount(code)));
        Assert.All(gateways, code => Assert.False(MerchantBooks.IsMerchantAccount(code)));
    }
}
