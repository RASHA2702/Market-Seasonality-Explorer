using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiatCryptoGateway.Persistence.Tests;

/// <summary>
/// The people with a wallet and the codes that are mailed to them: what every store of them promises, kept in memory and in a real PostgreSQL
/// alike, and then what only shows when several copies of the gateway are asked at the same moment.
/// </summary>
[Collection(SharedPostgres.Name)]
public sealed partial class WalletHolderStoreTests(PostgresFixture fixture)
{
    private const string Memory = "memory";
    private const string Postgres = "PostgreSQL";
    private const string Password = "monsoon in the western ghats";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Asset Rupee = SandboxAssets.CreateCatalog().Get(AssetId.Fiat("INR"));

    // As fine as the database keeps a time. Another test looks at the wallets that were opened last, which these are not.
    private static readonly DateTimeOffset At = new(2060, 3, 1, 9, 30, 0, 123, 456, TimeSpan.Zero);
    private static readonly string AHash = PasswordHashing.Hash(Password);
    private static readonly JsonSerializerOptions Times = new() { Converters = { new UtcTimes() } };

    /// <summary>The last day of the visa in every report here, unless it is said. It ends 18:30 UTC, when the day does in India.</summary>
    private static readonly DateOnly VisaEnds = new(2060, 3, 31);

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task WhoeverSignedUp_IsKeptWithTheirWallet_AndFoundByEither(string kind)
    {
        await using var stores = Of(kind);
        var (holder, wallet, balances) = NewHolder(at: At.ToOffset(TimeSpan.FromHours(5.5)));
        Assert.Null(await stores.Holders.FindSignInAsync(holder.SignIn.Address, None));

        Assert.True(await stores.Holders.AddAsync(holder, wallet, balances, None));

        Assert.Equal(1, holder.Version);
        await AssertKeptAsync(stores, holder);
        Assert.Equal(holder.SignIn, await stores.Holders.FindSignInAsync(holder.SignIn.Address, None));
        Assert.Equal(wallet, await stores.Wallets.FindAsync(holder.WalletId, None));
        var balance = Assert.Single(await stores.Wallets.ListBalancesAsync(holder.WalletId, None));
        Assert.Equal((Money.Zero(Rupee), "test-issuer", 1), (balance.Amount, balance.Issuer, balance.Version));
        Assert.Equal(1, balances[0].Version); // the store counted the first time it was saved
        Assert.Null(await stores.Holders.FindAsync(Guid.NewGuid(), None));
        Assert.Null(await stores.Holders.FindSignInAsync(Guid.NewGuid(), None));
        Assert.Null(await stores.Holders.FindSignInAsync("nobody@example.com", None));
        Assert.Null(await stores.Holders.FindStandingAsync(Guid.NewGuid(), None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task OneAddress_HasOneWallet_AndNothingIsLeftOfASecond(string kind)
    {
        await using var stores = Of(kind);
        var first = await SignUpAsync(stores);
        var (second, another, its) = NewHolder(first.SignIn.Address);

        Assert.False(await stores.Holders.AddAsync(second, another, its, None));

        Assert.Equal(first.SignIn, await stores.Holders.FindSignInAsync(first.SignIn.Address, None));
        Assert.Null(await stores.Holders.FindAsync(second.WalletId, None));
        Assert.Null(await stores.Wallets.FindAsync(second.WalletId, None));
        Assert.Empty(await stores.Wallets.ListBalancesAsync(second.WalletId, None));
        Assert.Equal((0, 0), (second.Version, its[0].Version));
        await SignUpAsync(stores); // somebody else can
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task Papers_Decisions_AndFreezes_AreKept_WithTheirHistory(string kind)
    {
        await using var stores = Of(kind);
        var maya = await SignUpAsync(stores);
        var person = NewPerson();
        var at = At.ToOffset(TimeSpan.FromHours(5.5));

        // Saves each change, and compares what is read back to the last detail.
        async Task ChangeAsync(Action<WalletHolder> change)
        {
            at += TimeSpan.FromMicroseconds(1_000_001);
            change(maya);
            Assert.Null(await stores.Holders.SaveAsync(maya, None));
            await AssertKeptAsync(stores, maya);
        }

        await ChangeAsync(holder => holder.NotePapersNotAccepted(at));
        await ChangeAsync(holder => Send(holder, person, at, VisaEnds, [.. Enum.GetValues<PersonFinding>()]));
        await ChangeAsync(holder => holder.RejectPapers(holder.LatestPapers!.CheckId, "asha", "Not the same person", at));
        await ChangeAsync(holder => Send(holder, person, at));
        await ChangeAsync(holder => holder.ApprovePapers(holder.LatestPapers!.CheckId, "asha", "Saw both papers", at));
        await ChangeAsync(holder => holder.Freeze(at));
        await ChangeAsync(holder => holder.Freeze(at)); // only signs everybody out
        await ChangeAsync(holder => holder.FreezeByStaff("ravi", "Called us", at));
        await ChangeAsync(holder => holder.LiftFreeze(at));
        await ChangeAsync(holder => holder.LiftFreezeByStaff("ravi", "Called again", at));
        at = at.AddDays(40);
        await ChangeAsync(holder => Send(holder, person, at, VisaEnds.AddYears(1))); // in the place of those whose visa has ended
        await ChangeAsync(holder => holder.ApprovePapers(holder.LatestPapers!.CheckId, "asha", "Saw the new visa", at));
        await ChangeAsync(holder => holder.RevokeApproval(holder.LatestPapers!.CheckId, "ravi", "Learned more", at));

        Assert.Equal([PersonCheckStatus.Rejected, PersonCheckStatus.Replaced, PersonCheckStatus.Revoked], maya.Papers.Select(papers => papers.Status));
        Assert.Equal((13, 14, 3), (maya.History.Count, maya.Version, maya.SignIn.SignOuts));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ThePinAndThePhones_AreKept_WithTheirHistory(string kind)
    {
        await using var stores = Of(kind);
        var (maya, wallet, balances) = NewHolder();
        var at = At.ToOffset(TimeSpan.FromHours(5.5));
        var phones = Enumerable.Range(0, 4).Select(_ => new RememberedPhone(Guid.NewGuid(), NewHash(), at)).ToArray(); // all at the same instant
        maya.ChoosePin(Kept('a'), at);
        maya.RememberPhone(phones[0]);
        Assert.True(await stores.Holders.AddAsync(maya, wallet, balances, None));
        await AssertKeptAsync(stores, maya);

        // Saves each change, and compares what is read back to the last detail.
        async Task ChangeAsync(Action<WalletHolder> change)
        {
            at += TimeSpan.FromMicroseconds(1_000_001);
            change(maya);
            Assert.Null(await stores.Holders.SaveAsync(maya, None));
            await AssertKeptAsync(stores, maya);
        }

        await ChangeAsync(holder => holder.TryPin(_ => false, 3, at));
        await ChangeAsync(holder => holder.TryPin(_ => true, 3, at));
        await ChangeAsync(holder =>
        {
            holder.RememberPhone(phones[2]);
            holder.RememberPhone(phones[1]);
        });
        Assert.Equal([phones[0], phones[2], phones[1]], (await stores.Holders.FindAsync(maya.WalletId, None))!.Phones);
        await ChangeAsync(holder => holder.ForgetPhone(phones[2].PhoneId, at));
        for (var wrong = 1; wrong <= 3; wrong++)
        {
            await ChangeAsync(holder => holder.TryPin(_ => false, 3, at));
        }

        Assert.NotNull(maya.Pin!.BlockedAt);
        await ChangeAsync(holder => holder.ChoosePin(Kept('b'), at));
        await ChangeAsync(holder => holder.Freeze(at));
        await ChangeAsync(holder => holder.RememberPhone(phones[3]));
        await ChangeAsync(holder => holder.FreezeByStaff("asha", "Called us", at));
        Assert.Equal((0, Kept('b'), 12), (maya.Phones.Count, maya.Pin.Kept, maya.Version));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task APhone_LeadsToTheWalletItOpens(string kind)
    {
        await using var stores = Of(kind);
        var (maya, ravi) = (await SignUpAsync(stores), await SignUpAsync(stores));
        var (hers, his) = (new RememberedPhone(Guid.NewGuid(), NewHash(), At), new RememberedPhone(Guid.NewGuid(), NewHash(), At));
        foreach (var (holder, phone) in new[] { (maya, hers), (ravi, his) })
        {
            Assert.Null(await stores.Holders.FindSignInByPhoneAsync(phone.SecretSha256, None));
            holder.ChoosePin(Kept('a'), At);
            holder.RememberPhone(phone);
            Assert.Null(await stores.Holders.SaveAsync(holder, None));
        }

        Assert.Equal(maya.SignIn, await stores.Holders.FindSignInByPhoneAsync(hers.SecretSha256, None));
        Assert.Equal(ravi.SignIn, await stores.Holders.FindSignInByPhoneAsync(his.SecretSha256, None));
        maya.ForgetPhone(hers.PhoneId, At);
        Assert.Null(await stores.Holders.SaveAsync(maya, None));
        Assert.Null(await stores.Holders.FindSignInByPhoneAsync(hers.SecretSha256, None));
        Assert.Equal(ravi.SignIn, await stores.Holders.FindSignInByPhoneAsync(his.SecretSha256, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ThePins_AreListed_AndReplacedOnlyWhileNobodyChoseAnother(string kind)
    {
        await using var stores = Of(kind);
        var (maya, ravi) = (await SignUpAsync(stores), await SignUpAsync(stores));
        maya.ChoosePin(Kept('a'), At);
        maya.TryPin(_ => false, 5, At);
        Assert.Null(await stores.Holders.SaveAsync(maya, None));
        var before = (await stores.Holders.FindAsync(maya.WalletId, None))!;

        var listed = await stores.Holders.ListSecretsAsync(None);
        var hers = Assert.Single(listed, secret => secret.RecordId == maya.WalletId);
        Assert.Equal(new KeptSecret($"wallet-pin:{maya.WalletId}", maya.WalletId, Kept('a')), hers);
        Assert.DoesNotContain(listed, secret => secret.RecordId == ravi.WalletId); // who has none

        Assert.True(await stores.Holders.ReplaceSecretAsync(hers, Kept('b'), None));
        var after = (await stores.Holders.FindAsync(maya.WalletId, None))!;
        Assert.Equal((before.Pin! with { Kept = Kept('b') }, before.Version + 1), (after.Pin!, after.Version)); // the wrong try still counts
        Assert.False(await stores.Holders.ReplaceSecretAsync(hers, Kept('c'), None)); // it holds other text now
        Assert.False(await stores.Holders.ReplaceSecretAsync(hers with { RecordId = ravi.WalletId }, Kept('c'), None));
        Assert.Equal(Everything(after), Everything((await stores.Holders.FindAsync(maya.WalletId, None))!));

        // Whoever read the person before that cannot put the old text back.
        before.ForgetPhone(Guid.NewGuid(), At);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.Holders.SaveAsync(before, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task AChange_IsSavedOnlyOverTheLatest_AndUnseenUntilThen(string kind)
    {
        await using var stores = Of(kind);
        var walletId = (await SignUpAsync(stores)).WalletId;
        var (one, other) = ((await stores.Holders.FindAsync(walletId, None))!, (await stores.Holders.FindAsync(walletId, None))!);
        one.Freeze(At);
        other.FreezeByStaff("asha", "Called us", At);
        Assert.False((await stores.Holders.FindStandingAsync(walletId, None))!.IsFrozen);

        Assert.Null(await stores.Holders.SaveAsync(one, None));
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.Holders.SaveAsync(other, None));

        await AssertKeptAsync(stores, one);
        await Assert.ThrowsAsync<WalletConcurrencyException>(() => stores.Holders.SaveAsync(NewHolder().Holder, None)); // who never signed up
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task APerson_HasOneApprovedWallet_AndTheStoreSaysWhich(string kind)
    {
        await using var stores = Of(kind);
        var (first, second) = (await SignUpAsync(stores), await SignUpAsync(stores));
        var person = NewPerson();
        await ApproveAsync(stores, first, person);
        Send(second, person, At);
        await stores.Holders.SaveAsync(second, None);
        var before = Everything(second);
        second.ApprovePapers(second.LatestPapers!.CheckId, "asha", "Saw both papers", At);

        Assert.Equal(first.WalletId, await stores.Holders.SaveAsync(second, None));

        var kept = (await stores.Holders.FindAsync(second.WalletId, None))!;
        Assert.Equal(before, Everything(kept)); // nothing was saved
        Assert.Null((await stores.Holders.FindStandingAsync(second.WalletId, None))!.ApprovedUntil);
        first.RevokeApproval(first.LatestPapers!.CheckId, "asha", "Uses the other one", At);
        await stores.Holders.SaveAsync(first, None);
        kept.ApprovePapers(kept.LatestPapers!.CheckId, "asha", "Saw both papers", At);
        Assert.Null(await stores.Holders.SaveAsync(kept, None));
        await ApproveAsync(stores, await SignUpAsync(stores), person, provider: "another-company"); // which calls somebody else so
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task StaffSeeWhoWaits_LongestFirst_AndWhoSignedUpLast(string kind)
    {
        await using var stores = Of(kind);
        var later = At.AddYears(1); // than anybody else in these tests
        var first = await SignUpAsync(stores, later);
        var second = await SignUpAsync(stores, later.AddMinutes(1));
        var third = await SignUpAsync(stores, later.AddMinutes(2));
        var mine = new[] { first.WalletId, second.WalletId, third.WalletId };
        foreach (var (holder, minute) in new[] { (second, 3), (first, 4) })
        {
            Send(holder, NewPerson(), later.AddMinutes(minute), VisaEnds.AddYears(1));
            await stores.Holders.SaveAsync(holder, None);
        }

        async Task<string[]> WaitingAsync() =>
            [.. (await stores.Holders.ListWaitingAsync(None)).Where(person => mine.Contains(person.WalletId)).Select(Everything)];
        async Task<string[]> LatestAsync(int limit) => [.. (await stores.Holders.ListLatestAsync(limit, None)).Select(Everything)];

        Assert.Equal([Overview(second), Overview(first)], await WaitingAsync());
        Assert.Equal([Overview(third), Overview(second)], await LatestAsync(2));
        Assert.Equal([Overview(third), Overview(second), Overview(first)], await LatestAsync(3));

        second.ApprovePapers(second.LatestPapers!.CheckId, "asha", "Saw both papers", later.AddMinutes(5));
        second.FreezeByStaff("asha", "Called us", later.AddMinutes(6));
        await stores.Holders.SaveAsync(second, None);
        first.RejectPapers(first.LatestPapers!.CheckId, "asha", "Not the same person", later.AddMinutes(6));
        await stores.Holders.SaveAsync(first, None);
        Send(first, NewPerson(), later.AddMinutes(7), VisaEnds.AddYears(1));
        first.Freeze(later.AddMinutes(8));
        await stores.Holders.SaveAsync(first, None);
        Assert.Equal([Overview(first)], await WaitingAsync());
        Assert.Equal([Overview(third), Overview(second), Overview(first)], await LatestAsync(3)); // each with their last papers
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task MoneyMoves_OnlyWhileItMay_WhoeverLookedBefore(string kind)
    {
        await using var stores = Of(kind);
        var maya = await SignUpAsync(stores);
        var paid = 0;
        async Task AssertAsync(bool moves, DateTimeOffset? at = null)
        {
            Assert.Equal(moves, await MoveARupeeAsync(stores, maya.WalletId, at ?? At));
            paid += moves ? 1 : 0;
        }

        async Task SaveAsync() => Assert.Null(await stores.Holders.SaveAsync(maya, None));

        await AssertAsync(moves: false);
        Send(maya, NewPerson(), At);
        await SaveAsync();
        await AssertAsync(moves: false);
        maya.ApprovePapers(maya.LatestPapers!.CheckId, "asha", "Saw both papers", At);
        await SaveAsync();
        await CardMoneyStores.GiveAsync(stores.CardMoney, maya.WalletId, new Money(10, Rupee), At);
        await AssertAsync(moves: true);

        var visaIsOver = new DateTimeOffset(2060, 4, 1, 0, 0, 0, TimeSpan.FromHours(5.5));
        await AssertAsync(moves: true, visaIsOver - TimeSpan.FromMicroseconds(1));
        await AssertAsync(moves: false, visaIsOver);

        maya.Freeze(At);
        await SaveAsync();
        await AssertAsync(moves: false);
        maya.FreezeByStaff("asha", "Called us", At);
        maya.LiftFreeze(At);
        await SaveAsync();
        await AssertAsync(moves: false);
        maya.LiftFreezeByStaff("asha", "Called again", At);
        await SaveAsync();
        await AssertAsync(moves: true);

        maya.RevokeApproval(maya.LatestPapers!.CheckId, "asha", "Learned more", At);
        await SaveAsync();
        await AssertAsync(moves: false);

        Assert.Equal(3, paid);
        var balance = Assert.Single(await stores.Wallets.ListBalancesAsync(maya.WalletId, None));
        Assert.Equal((new Money(10 - paid, Rupee), 1 + paid), (balance.Amount, balance.MovementCount));
        Assert.Equal(1 + paid, (await stores.Wallets.ListMovementsAsync(maya.WalletId, Rupee.Id, before: null, 100, None)).Count);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task TheRightCode_WorksOnce_AndGivesBackWhatWasMailed(string kind)
    {
        await using var stores = Of(kind);
        var holder = await SignUpAsync(stores);
        var signUp = NewCode();
        var signIn = NewCode(holder.SignIn.Address) with { Purpose = WalletCodePurpose.SignIn, WalletId = holder.WalletId, PasswordHash = null };
        foreach (var code in new[] { signUp, signIn })
        {
            Assert.True(await stores.Codes.KeepAsync(code, 6, None));

            Assert.Equal(new WalletCodeTry(code, WasRight: true, TriesLeft: 5), await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, At, None));
            Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, At, None));
        }

        Assert.Null(await stores.Codes.TryAsync(NewHash(), signUp.CodeSha256, 5, At, None)); // a ticket that nobody was given
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task WrongCodes_AreCounted_AndTheLastOneEndsTheTicket(string kind)
    {
        await using var stores = Of(kind);
        var (code, other) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(code, 6, None);
        await stores.Codes.KeepAsync(other, 6, None);

        for (var left = 2; left >= 0; left--)
        {
            Assert.Equal(new WalletCodeTry(code, WasRight: false, left), await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 3, At, None));
        }

        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 3, At, None));
        await stores.Codes.TryAsync(other.TicketSha256, NewHash(), 3, At, None);
        Assert.Equal(new WalletCodeTry(other, WasRight: true, TriesLeft: 2), await stores.Codes.TryAsync(other.TicketSha256, other.CodeSha256, 3, At, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ACode_WorksUntilItExpires(string kind)
    {
        await using var stores = Of(kind);
        var (code, other) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(code, 6, None);
        await stores.Codes.KeepAsync(other, 6, None);

        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, code.CodeSha256, 5, code.ExpiresAt, None));
        Assert.True((await stores.Codes.TryAsync(other.TicketSha256, other.CodeSha256, 5, other.ExpiresAt - TimeSpan.FromMicroseconds(1), None))!.WasRight);
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task OneAddress_GetsOnlySoManyCodesInAnHour_ForEachPurpose(string kind)
    {
        await using var stores = Of(kind);
        var holder = await SignUpAsync(stores);
        var address = holder.SignIn.Address;
        var refused = NewCode(address, At.AddMinutes(59));
        Assert.True(await stores.Codes.KeepAsync(NewCode(address, At), 2, None));
        Assert.True(await stores.Codes.KeepAsync(NewCode(address, At.AddMinutes(30)), 2, None));

        Assert.False(await stores.Codes.KeepAsync(refused, 2, None));

        Assert.Null(await stores.Codes.TryAsync(refused.TicketSha256, refused.CodeSha256, 5, refused.SentAt, None)); // nothing was kept
        Assert.True(await stores.Codes.KeepAsync(NewCode(sentAt: At.AddMinutes(59)), 2, None)); // nobody else is held up
        var signIn = NewCode(address, At.AddMinutes(59)) with { Purpose = WalletCodePurpose.SignIn, WalletId = holder.WalletId, PasswordHash = null };
        Assert.True(await stores.Codes.KeepAsync(signIn, 1, None)); // nor is signing in

        var hour = At.AddHours(1);
        Assert.False(await stores.Codes.KeepAsync(NewCode(address, hour - TimeSpan.FromMicroseconds(1)), 2, None));
        Assert.True(await stores.Codes.KeepAsync(NewCode(address, hour), 2, None));
        Assert.False(await stores.Codes.KeepAsync(NewCode(address, hour), 2, None));
    }

    [Theory]
    [InlineData(Memory)]
    [InlineData(Postgres)]
    public async Task ACode_IsForgottenADayAfterItExpired_AndWithItTheAddress(string kind)
    {
        await using var stores = Of(kind);
        var code = NewCode();
        await stores.Codes.KeepAsync(code, 6, None);
        var aDayLater = code.ExpiresAt.AddDays(1);

        await stores.Codes.KeepAsync(NewCode(sentAt: aDayLater), 6, None);
        Assert.NotNull(await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 5, At, None));

        await stores.Codes.KeepAsync(NewCode(sentAt: aDayLater + TimeSpan.FromMicroseconds(1)), 6, None);
        Assert.Null(await stores.Codes.TryAsync(code.TicketSha256, NewHash(), 5, At, None));
    }

    [Fact]
    public async Task CodesAskedForAtTheSameMoment_AreCountedOneByOne()
    {
        await using var stores = Of(Postgres);
        var address = NewAddress();

        var kept = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.KeepAsync(NewCode(address), 6, None))));

        Assert.Equal(6, kept.Count(yes => yes));
    }

    [Fact]
    public async Task CodesTriedAtTheSameMoment_AreEachATry_AndTheRightOneWorksOnce()
    {
        await using var stores = Of(Postgres);
        var (guessed, known) = (NewCode(), NewCode());
        await stores.Codes.KeepAsync(guessed, 6, None);
        await stores.Codes.KeepAsync(known, 6, None);

        var guesses = await Task.WhenAll(
            Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.TryAsync(guessed.TicketSha256, NewHash(), 5, At, None))));
        var uses = await Task.WhenAll(
            Enumerable.Range(0, 24).Select(_ => Task.Run(() => stores.Codes.TryAsync(known.TicketSha256, known.CodeSha256, 5, At, None))));

        Assert.Equal([0, 1, 2, 3, 4], guesses.OfType<WalletCodeTry>().Select(guess => guess.TriesLeft).Order());
        Assert.True(Assert.Single(uses.OfType<WalletCodeTry>()).WasRight);
    }

    [Fact]
    public async Task TwoWhoFinishSigningUpAtTheSameMoment_GetOneWallet()
    {
        await using var stores = Of(Postgres);
        var address = NewAddress();
        var asking = Enumerable.Range(0, 12).Select(_ => NewHolder(address)).ToList();

        var added = await Task.WhenAll(asking.Select(who => Task.Run(() => stores.Holders.AddAsync(who.Holder, who.Wallet, who.Balances, None))));

        var one = asking[Assert.Single(Enumerable.Range(0, 12), index => added[index])];
        Assert.Equal(one.Holder.SignIn, await stores.Holders.FindSignInAsync(address, None));
        foreach (var other in asking.Where(who => who != one))
        {
            Assert.Null(await stores.Wallets.FindAsync(other.Wallet.WalletId, None));
        }
    }

    [Fact]
    public async Task WhoeverIsApprovedInSeveralWalletsAtTheSameMoment_GetsOne()
    {
        await using var stores = Of(Postgres);
        var person = NewPerson();
        var wallets = new List<WalletHolder>();
        for (var one = 0; one < 12; one++)
        {
            var holder = await SignUpAsync(stores);
            Send(holder, person, At);
            await stores.Holders.SaveAsync(holder, None);
            holder.ApprovePapers(holder.LatestPapers!.CheckId, "asha", "Saw both papers", At);
            wallets.Add(holder);
        }

        var elsewhere = await Task.WhenAll(wallets.Select(holder => Task.Run(() => stores.Holders.SaveAsync(holder, None))));

        var approved = wallets[Assert.Single(Enumerable.Range(0, 12), index => elsewhere[index] is null)].WalletId;
        Assert.All(elsewhere.OfType<Guid>(), wallet => Assert.Equal(approved, wallet));
    }

    [Fact]
    public async Task AFreeze_WaitsForTheMovementThatIsBeingSaved()
    {
        await using var stores = Of(Postgres);
        var maya = await SignUpAsync(stores);
        await ApproveAsync(stores, maya, NewPerson());
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var transaction = await connection.BeginTransactionAsync(None);
        await RunAsync(connection, maya.WalletId, """
            UPDATE wallet.balance SET amount = 1, movement_count = 1, row_version = row_version + 1 WHERE wallet_id = @wallet;
            INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
            VALUES (gen_random_uuid(), @wallet, 'INR', 1, 'MONEY_ADDED', 1, 1, 'Test money', 'one', '2060-03-01T09:30:00Z');
            """);
        maya.Freeze(At);

        var freezing = Task.Run(() => stores.Holders.SaveAsync(maya, None));

        // Whoever froze the wallet and was told so may rely on it: no movement is still under way.
        await Task.WhenAny(freezing, Task.Delay(TimeSpan.FromMilliseconds(500), None));
        Assert.False(freezing.IsCompleted);
        await transaction.RollbackAsync(None);
        Assert.Null(await freezing);
    }

    [Theory]
    [InlineData("UPDATE wallet.holder SET row_version = row_version + 1, sign_outs = sign_outs + 1, frozen_by_staff_at = '2060-03-01T09:30:00Z' WHERE wallet_id = @wallet")]
    [InlineData(
        """
        UPDATE wallet.person_check SET status = 'REVOKED', since = '2060-03-01T09:31:00Z' WHERE wallet_id = @wallet;
        INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
        SELECT wallet_id, 4, 'APPROVAL_REVOKED', 'asha', 'Learned more', check_id, since FROM wallet.person_check WHERE wallet_id = @wallet
        """)]
    public async Task AMovement_WaitsForTheFreezeOrDecisionThatIsBeingSaved_AndIsRefused(string change)
    {
        await using var stores = Of(Postgres);
        var maya = await SignUpAsync(stores);
        await ApproveAsync(stores, maya, NewPerson());
        await CardMoneyStores.GiveAsync(stores.CardMoney, maya.WalletId, new Money(1, Rupee), At);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var transaction = await connection.BeginTransactionAsync(None);
        await RunAsync(connection, maya.WalletId, change);

        var moving = Task.Run(() => MoveARupeeAsync(stores, maya.WalletId, At));

        await Task.WhenAny(moving, Task.Delay(TimeSpan.FromMilliseconds(500), None));
        Assert.False(moving.IsCompleted);
        await transaction.CommitAsync(None);
        Assert.False(await moving);
    }

    [Fact]
    public async Task AFreeze_WaitsForThePhoneThatIsBeingRemembered_AndDoesNotLeaveIt()
    {
        await using var stores = Of(Postgres);
        var maya = await SignUpAsync(stores);
        maya.ChoosePin(Kept('a'), At);
        Assert.Null(await stores.Holders.SaveAsync(maya, None));
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var transaction = await connection.BeginTransactionAsync(None);
        await RunAsync(connection, maya.WalletId, """
            INSERT INTO wallet.phone (phone_id, wallet_id, secret_sha256, remembered_at)
            VALUES (gen_random_uuid(), @wallet, sha256(gen_random_uuid()::TEXT::BYTEA), '2060-03-01T09:30:00Z')
            """);

        // Somebody at the database, who freezes the wallet and does not know of the phone.
        var freezing = Task.Run(async () =>
        {
            await using var other = new NpgsqlConnection(fixture.ConnectionString);
            await other.OpenAsync(None);
            await RunAsync(other, maya.WalletId, "UPDATE wallet.holder SET row_version = row_version + 1, sign_outs = sign_outs + 1 WHERE wallet_id = @wallet");
        });

        await Task.WhenAny(freezing, Task.Delay(TimeSpan.FromMilliseconds(500), None));
        Assert.False(freezing.IsCompleted);
        await transaction.CommitAsync(None);
        Assert.Equal("WA013", (await Assert.ThrowsAsync<PostgresException>(() => freezing)).SqlState);
    }

    [Fact]
    public async Task APersonIsRead_AsTheyWereAtOneMoment_WhateverIsSavedMeanwhile()
    {
        await using var stores = Of(Postgres);
        var maya = await SignUpAsync(stores);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        await using var transaction = await connection.BeginTransactionAsync(None);
        await RunAsync(connection, maya.WalletId, "LOCK TABLE wallet.holder_action IN ACCESS EXCLUSIVE MODE");

        // The person is read, and their history has to wait. In the meantime staff freeze the wallet.
        var reading = Task.Run(() => stores.Holders.FindAsync(maya.WalletId, None));
        await Task.WhenAny(reading, Task.Delay(TimeSpan.FromMilliseconds(500), None));
        Assert.False(reading.IsCompleted);
        await RunAsync(connection, maya.WalletId, """
            UPDATE wallet.holder SET row_version = row_version + 1, sign_outs = sign_outs + 1, frozen_by_staff_at = '2060-03-01T09:30:00Z' WHERE wallet_id = @wallet;
            INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, occurred_at)
            SELECT wallet_id, 2, 'FROZEN', 'asha', 'The phone is gone', frozen_by_staff_at FROM wallet.holder WHERE wallet_id = @wallet;
            """);
        await transaction.CommitAsync(None);

        Assert.Equal(Everything(maya), Everything((await reading)!));
        var frozen = (await stores.Holders.FindAsync(maya.WalletId, None))!;
        Assert.NotNull(frozen.FrozenByStaffAt);
        Assert.Equal(2, frozen.History.Count);
    }

    [Fact]
    public async Task StaffDecideOnOneCopyOfTheGateway_WhatAPersonSentToAnother()
    {
        var time = new ManualTimeProvider(At);
        await using var first = fixture.BuildServices(time);
        await using var second = fixture.BuildServices(time);
        var (here, there) = (first.GetRequiredService<WalletPeople>(), second.GetRequiredService<WalletPeople>());
        var (access, money) = (first.GetRequiredService<WalletAccessService>(), first.GetRequiredService<WalletService>());
        var address = NewAddress();
        var sent = await access.SignUpAsync(address, Password, None);
        var signIn = await access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        var walletId = Guid.Parse(signIn.Identity.Account);

        var papers = (await here.SendPapersAsync(walletId, "TEST47111", "VISA00030", None)).LatestPapers!;
        Assert.Equal(walletId, (await there.GetByAddressAsync(address, None)).WalletId);
        Assert.Contains((await there.ListAsync(None)).Waiting, person => person.WalletId == walletId);

        // Six of the staff press a button at the same moment. The first decides, and the others are told.
        var decisions = await Task.WhenAll(Enumerable.Range(0, 6).Select(one => Task.Run(async () =>
        {
            var staff = one % 2 == 0 ? here : there;
            try
            {
                await staff.ApproveAsync(walletId, papers.CheckId, $"staff-{one}", "Saw both papers", None);
                return "approved";
            }
            catch (GatewayRuleException refusal)
            {
                return refusal.Code;
            }
        })));
        Assert.Single(decisions, "approved");
        Assert.Equal(5, decisions.Count(decision => decision == "PAPERS_NOT_UNDER_REVIEW"));
        await CardMoneyStores.GiveAsync(new CardMoneyStores(first), walletId, new Money(200, Rupee), At);
        await money.PayAsync(walletId, 100, "Asha's Tea", "once", None);

        // Frozen there, it is frozen here, and whoever was signed in is not.
        await there.FreezeAsync(walletId, None);
        Assert.Null(await access.FindWalletAsync(signIn.Token, None));
        Assert.Equal("WALLET_FROZEN", (await Assert.ThrowsAsync<GatewayRuleException>(() => money.PayAsync(walletId, 100, "Asha's Tea", "twice", None))).Code);
        await here.LiftFreezeAsync(walletId, None);
        Assert.Equal(0, (await money.PayAsync(walletId, 100, "Asha's Tea", "twice", None)).Movement.BalanceAfter.Amount);
    }

    [Fact]
    public async Task APersonSignsUpOnOneCopyOfTheGateway_AndUsesTheWalletOnAnother()
    {
        var time = new ManualTimeProvider(At);
        await using var first = fixture.BuildServices(time);
        await using var second = fixture.BuildServices(time);
        var (here, there) = (first.GetRequiredService<WalletAccessService>(), second.GetRequiredService<WalletAccessService>());
        var address = NewAddress();

        var sent = await here.SignUpAsync(address, Password, None);
        var signIn = await there.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        var walletId = Guid.Parse(signIn.Identity.Account);
        var wallet = (await here.FindWalletAsync(signIn.Token, None))!;
        Assert.Equal(new WalletIdentity(walletId, signIn.Identity.SessionId), wallet);
        var view = await first.GetRequiredService<WalletService>().GetAsync(walletId, None);
        Assert.Equal(new PersonalWallet(walletId, At), view.Wallet);

        // Five wrong codes on one pause the sign-in on the other.
        time.Advance(TimeSpan.FromMinutes(1));
        await there.StartSignInAsync(address, "not the password at all", None);
        sent = (await here.StartSignInAsync(address, Password, None))!;
        for (var guess = 1; guess <= 5; guess++)
        {
            var ticket = sent.Ticket;
            await Assert.ThrowsAsync<GatewayRuleException>(() => there.EnterCodeAsync(ticket, "000000" == CodeIn(sent) ? "000001" : "000000", None));
        }

        Assert.Equal("SIGN_IN_PAUSED", (await Assert.ThrowsAsync<GatewayRuleException>(() => here.StartSignInAsync(address, Password, None))).Code);
        time.Advance(TimeSpan.FromMinutes(15));
        sent = (await here.StartSignInAsync(address, Password, None))!;
        var next = await here.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        Assert.Equal((walletId.ToString(), new AccessHistory(At, 6, 1)), (next.Identity.Account, next.History));

        await there.SignOutAsync(wallet, None);
        Assert.Null(await here.FindWalletAsync(signIn.Token, None));
        Assert.NotNull(await there.FindWalletAsync(next.Token, None));
        Assert.Equal(
            [
                AccessEventKind.SignedOut, AccessEventKind.SignedIn, AccessEventKind.SignInBlocked, AccessEventKind.LockedOut, .. Enumerable.Repeat(AccessEventKind.SignInFailed, 5),
                AccessEventKind.SignedIn,
            ],
            (await second.GetRequiredService<IWalletAccessStore>().ListEventsAsync(walletId.ToString(), 20, None)).Select(line => line.Kind));
    }

    [Fact]
    public async Task APinIsTheSameOnEveryCopyOfTheGateway_AndSoAreThePhones()
    {
        var time = new ManualTimeProvider(At);
        await using var first = WithKeys(time, SomeKey(1));
        await using var second = WithKeys(time, SomeKey(1));
        var (here, there) = (first.GetRequiredService<WalletAccessService>(), second.GetRequiredService<WalletAccessService>());
        var address = NewAddress();
        var sent = await here.SignUpAsync(address, Password, None);
        var walletId = Guid.Parse((await here.EnterCodeAsync(sent.Ticket, CodeIn(sent), None)).Identity.Account);

        await here.ChoosePinAsync(walletId, Password, "908172", None);
        var phone = await there.RememberPhoneAsync(walletId, None);
        Assert.Equal(walletId.ToString(), (await here.OpenOnPhoneAsync(phone.Secret, "908172", None))!.Identity.Account);

        // Twelve wrong ones at the same moment, here and there: each is a try, and the fifth is the last.
        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => Task.Run(async () =>
            (await Assert.ThrowsAsync<GatewayRuleException>(() => (n % 2 == 0 ? here : there).OpenOnPhoneAsync(phone.Secret, $"{200_000 + n}", None))).Code)));
        Assert.Equal((4, 8), (answers.Count(code => code == "WRONG_PIN"), answers.Count(code => code == "PIN_BLOCKED")));

        time.Advance(TimeSpan.FromMinutes(1));
        await there.ChoosePinAsync(walletId, Password, "314628", None);
        Assert.NotNull(await here.OpenOnPhoneAsync(phone.Secret, "314628", None));
        Assert.True(await here.FreezeAsync(address, Password, None));
        Assert.Null(await there.OpenOnPhoneAsync(phone.Secret, "314628", None));
    }

    [Fact]
    public async Task WithAnotherKey_APinGoesOnWorking_AndWithoutItsKeyItCannotBeChecked()
    {
        var time = new ManualTimeProvider(At);
        Guid walletId;
        await using (var before = WithKeys(time, SomeKey(1)))
        {
            var access = before.GetRequiredService<WalletAccessService>();
            var sent = await access.SignUpAsync(NewAddress(), Password, None);
            walletId = Guid.Parse((await access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None)).Identity.Account);
            await access.ChoosePinAsync(walletId, Password, "908172", None);
        }

        await using (var changing = WithKeys(time, SomeKey(51), SomeKey(1)))
        {
            Assert.True((await changing.GetRequiredService<SecretRenewal>().RunAsync(None)).Renewed >= 1);
        }

        await using (var after = WithKeys(time, SomeKey(51)))
        {
            await after.GetRequiredService<WalletPins>().CheckAsync(walletId, "908172");
        }

        foreach (var key in new[] { SomeKey(1), null })
        {
            await using var without = WithKeys(time, key);
            var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => without.GetRequiredService<WalletPins>().CheckAsync(walletId, "908172"));
            Assert.Equal("PIN_UNAVAILABLE", refusal.Code);
        }
    }

    [Fact]
    public async Task WhoAPersonIs_StandsOnlyWhereItIsNeeded_AndTheirPapersNowhere()
    {
        await using var services = WithKeys(new ManualTimeProvider(At), SomeKey(1));
        var access = services.GetRequiredService<WalletAccessService>();
        var people = services.GetRequiredService<WalletPeople>();
        var address = NewAddress();
        var sent = await access.SignUpAsync(address, Password, None);
        var walletId = Guid.Parse((await access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None)).Identity.Account);
        var papers = (await people.SendPapersAsync(walletId, "TEST80081", "VISA00077", None)).LatestPapers!;
        await people.ApproveAsync(walletId, papers.CheckId, "asha", "Saw both papers", None);
        await people.FreezeByStaffAsync(walletId, "asha", "Called us", None);
        await access.ChoosePinAsync(walletId, Password, "908172", None);
        var phone = await access.RememberPhoneAsync(walletId, None);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(None);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT format('%I.%I', schemaname, tablename) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1", connection))
        await using (var reader = await list.ExecuteReaderAsync(None))
        {
            while (await reader.ReadAsync(None))
            {
                tables.Add(reader.GetString(0));
            }
        }

        async Task<string[]> WhereIsAsync(string text)
        {
            var found = new List<string>();
            foreach (var table in tables)
            {
                await using var search = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {table} AS line WHERE position(@text IN line::text) > 0)", connection);
                search.Parameters.AddWithValue("text", text);
                if ((bool)(await search.ExecuteScalarAsync(None))!)
                {
                    found.Add(table);
                }
            }

            return [.. found];
        }

        Assert.Contains("wallet.holder_action", tables);
        Assert.Equal(["wallet.holder", "wallet.mailed_code"], await WhereIsAsync(address)); // the second forgets it
        Assert.Equal(["wallet.person_check"], await WhereIsAsync(papers.Name));
        Assert.Equal(["wallet.person_check"], await WhereIsAsync(papers.PersonReference));
        Assert.Equal(["wallet.person_check"], await WhereIsAsync("XXXX0077"));
        Assert.Empty(await WhereIsAsync("TEST80081"));
        Assert.Empty(await WhereIsAsync("VISA00077"));
        Assert.Equal(["wallet.phone"], await WhereIsAsync(phone.PhoneId.ToString()));
        Assert.Empty(await WhereIsAsync(phone.Secret));
        Assert.Empty(await WhereIsAsync("pbkdf2-sha256:20000")); // the hash of a PIN, which is there only encrypted
    }

    private static string NewAddress() => $"pg-{Guid.NewGuid():N}@example.com";

    private static string NewHash() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    /// <summary>What could be kept of a PIN, as far as the store can tell.</summary>
    private static string Kept(char letter) => "v1.0123abcd." + new string(letter, 38);

    private static WalletCode NewCode(string? address = null, DateTimeOffset? sentAt = null) =>
        new(NewHash(), WalletCodePurpose.SignUp, address ?? NewAddress(), WalletId: null, AHash, NewHash(), sentAt ?? At, (sentAt ?? At).AddMinutes(10));

    private static (WalletHolder Holder, PersonalWallet Wallet, WalletBalance[] Balances) NewHolder(string? address = null, DateTimeOffset? at = null)
    {
        var walletId = Guid.NewGuid();
        return (
            WalletHolder.SignUp(walletId, address ?? NewAddress(), AHash, at ?? At),
            new PersonalWallet(walletId, At),
            [WalletBalance.Open(walletId, "test-issuer", Rupee)]);
    }

    private static async Task<WalletHolder> SignUpAsync(Stores stores, DateTimeOffset? at = null)
    {
        var (holder, wallet, balances) = NewHolder(at: at);
        Assert.True(await stores.Holders.AddAsync(holder, wallet, balances, None));
        return holder;
    }

    /// <summary>Somebody no other test knows: a person has one approved wallet in the whole database.</summary>
    private static string NewPerson() => $"person-{Guid.NewGuid():N}";

    private static void Send(
        WalletHolder holder, string person, DateTimeOffset at, DateOnly? visaUntil = null, PersonFinding[]? findings = null, string provider = "a-company") =>
        holder.SendPapers(
            Guid.NewGuid(),
            PapersNumber.ReadPassport("TEST12341"),
            PapersNumber.ReadVisa("VISA00030"),
            new PersonReport(provider, "check-1", person, "Maya Testperson", "UTO", visaUntil ?? VisaEnds, IsAdult: true, findings ?? []),
            at);

    private static async Task ApproveAsync(Stores stores, WalletHolder holder, string person, string provider = "a-company")
    {
        Send(holder, person, At, provider: provider);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
        holder.ApprovePapers(holder.LatestPapers!.CheckId, "asha", "Saw both papers", At);
        Assert.Null(await stores.Holders.SaveAsync(holder, None));
    }

    /// <summary>
    /// Whether a movement that somebody made from what they read can still be saved: a payment, or money coming in while there is none to pay with.
    /// </summary>
    private static async Task<bool> MoveARupeeAsync(Stores stores, Guid walletId, DateTimeOffset at)
    {
        var balance = Assert.Single(await stores.Wallets.ListBalancesAsync(walletId, None));
        var (rupee, request) = (new Money(1, Rupee), Guid.NewGuid().ToString());
        var movement = balance.Amount.IsPositive ? balance.Pay(rupee, "Asha's Tea", request, at) : balance.Add(rupee, rupee, "Visa ····0000", request, at);
        try
        {
            await stores.Wallets.SaveMovementAsync(balance, movement, WalletPostings.For(balance, movement), None);
            return true;
        }
        catch (WalletConcurrencyException)
        {
            return false;
        }
    }

    private static async Task RunAsync(NpgsqlConnection connection, Guid walletId, string statements)
    {
        await using var command = new NpgsqlCommand(statements, connection);
        command.Parameters.AddWithValue("wallet", walletId);
        await command.ExecuteNonQueryAsync(None);
    }

    /// <summary>Everything there is to know, with every time in UTC.</summary>
    private static string Everything<T>(T value) => JsonSerializer.Serialize(value, Times);

    private static string Overview(WalletHolder holder) =>
        Everything(new WalletHolderOverview(holder.WalletId, holder.SignIn.Address, holder.SignedUpAt, holder.Standing, holder.LatestPapers));

    private static async Task AssertKeptAsync(Stores stores, WalletHolder holder)
    {
        Assert.Equal(Everything(holder), Everything((await stores.Holders.FindAsync(holder.WalletId, None))!));
        Assert.Equal(holder.SignIn, await stores.Holders.FindSignInAsync(holder.WalletId, None));
        Assert.Equal(holder.Standing, await stores.Holders.FindStandingAsync(holder.WalletId, None));
    }

    private static string CodeIn(WalletCodeSent sent) => SixDigits().Match(sent.TestMail!.Text).Value;

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex SixDigits();

    /// <summary>A copy of the gateway with this key for secrets, if any, and perhaps one from before.</summary>
    private ServiceProvider WithKeys(TimeProvider time, string? key, string? previousKey = null) =>
        fixture.BuildServices(time, settings: new Dictionary<string, string?>
        {
            ["Gateway:Secrets:Key"] = key,
            ["Gateway:Secrets:PreviousKeys:0"] = previousKey,
        });

    private Stores Of(string kind)
    {
        if (kind == Memory)
        {
            return new Stores(CardMoneyStores.Of(CardMoneyStores.InMemory, fixture), new InMemoryWalletCodeStore());
        }

        var services = fixture.BuildServices(TimeProvider.System);
        return new Stores(new CardMoneyStores(services), services.GetRequiredService<IWalletCodeStore>());
    }

    private sealed class UtcTimes : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value.UtcDateTime);
    }

    private sealed class Stores(CardMoneyStores cardMoney, IWalletCodeStore codes) : IAsyncDisposable
    {
        /// <summary>What a card needs to put money into a wallet, which are the same people and wallets.</summary>
        public CardMoneyStores CardMoney { get; } = cardMoney;

        public IWalletHolderStore Holders => CardMoney.Holders;

        public IWalletStore Wallets => CardMoney.Wallets;

        public IWalletCodeStore Codes { get; } = codes;

        public ValueTask DisposeAsync() => CardMoney.DisposeAsync();
    }
}
