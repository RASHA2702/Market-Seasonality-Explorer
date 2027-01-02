using System.Globalization;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Signing up for a wallet and signing in to it: the address, the password, the code in the mail, and what a stranger can find out.</summary>
public sealed partial class WalletAccessTests
{
    private const string Maya = "maya@example.com";
    private const string Ravi = "ravi@example.com";
    private const string Password = "monsoon in the western ghats";
    private const string Wrong = "not the password at all";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(Fixtures.Start);
    private readonly WalletService _wallets;
    private readonly WalletPeople _people;
    private readonly WatchedHolders _holders;
    private readonly WatchedCodes _codes = new();
    private readonly InMemoryWalletAccessStore _store = new();
    private readonly WalletAccessOptions _options = new();
    private readonly LogSink _log = new();
    private readonly WalletAccessService _access;

    public WalletAccessTests()
    {
        var wallets = new InMemoryWalletStore(new InMemoryLedgerStore());
        _holders = new WatchedHolders(new InMemoryWalletHolderStore(wallets));
        _wallets = new WalletService(wallets, _holders, Fixtures.Catalog, Options.Create(new WalletOptions()), _time);
        _people = new WalletPeople(_holders, new SandboxPersonVerifier(_time), new InMemoryOrderLocks(), _time, new CapturingLogger<WalletPeople>(_log));
        _access = new WalletAccessService(
            _store,
            _holders,
            _codes,
            new SandboxWalletMailer(),
            _wallets,
            _people,
            new WalletPins(
                _people,
                new SecretProtector(Options.Create(new SecretsOptions()), [new TemporarySecretsKey()]),
                Options.Create(_options),
                new CapturingLogger<WalletPins>(_log)),
            Options.Create(_options),
            _time,
            new CapturingLogger<WalletAccessService>(_log));
    }

    [Fact]
    public async Task WhoeverSignsUp_HasAWallet_OnceTheCodeInTheMailCameBack()
    {
        var sent = await _access.SignUpAsync("  Maya@Example.com ", Password, None);

        Assert.Matches("^wct_[A-Za-z0-9_-]{43}$", sent.Ticket);
        Assert.Equal((Maya, _time.GetUtcNow().AddMinutes(10)), (sent.SentTo, sent.ExpiresAt));
        Assert.Equal((Maya, "Your code to open a wallet"), (sent.TestMail!.To, sent.TestMail.Subject));
        Assert.Matches(@"\AYour code is [0-9]{6}\. It works for 10 minutes\.\n\nSomebody, probably you, is opening a wallet", sent.TestMail.Text);
        Assert.Null(await _holders.FindSignInAsync(Maya, None)); // nobody has a wallet yet
        Assert.Equal(0, _holders.Added);

        _time.Advance(TimeSpan.FromMinutes(2));
        var signIn = await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);

        Assert.Matches("^whs_[A-Za-z0-9_-]{43}$", signIn.Token);
        var walletId = Guid.Parse(signIn.Identity.Account);
        Assert.Equal((Maya, _time.GetUtcNow().AddHours(12)), (signIn.Identity.DisplayName, signIn.Identity.ExpiresAt));
        Assert.Equal(new AccessHistory(null, 0, 0), signIn.History);
        Assert.Equal(new WalletIdentity(walletId, signIn.Identity.SessionId), await _access.FindWalletAsync(signIn.Token, None));

        var (wallet, balances, _, holderShown) = await _wallets.GetAsync(walletId, None);
        Assert.Equal(new PersonalWallet(walletId, _time.GetUtcNow()), wallet);
        var balance = Assert.Single(balances);
        Assert.Equal((Money.Zero(Fixtures.Inr), "sandbox-wallet-issuer"), (balance.Amount, balance.Issuer));
        var holder = (await _holders.FindAsync(walletId, None))!;
        Assert.Equal((walletId, Maya, _time.GetUtcNow()), (holder.WalletId, holder.SignIn.Address, holder.SignedUpAt));
        Assert.Equal((holder.SignIn, holder.SignedUpAt), (holderShown.SignIn, holderShown.SignedUpAt));
        Assert.True(PasswordHashing.Verify(Password, holder.SignIn.PasswordHash));
    }

    [Fact]
    public async Task WhoeverSignsIn_GetsTheSameWallet_WithThePasswordAndAnotherCode()
    {
        var first = await SignUpAsync(Maya);
        await SignUpAsync(Ravi);
        _time.Advance(TimeSpan.FromMinutes(5));

        var sent = (await _access.StartSignInAsync(" MAYA@example.com", Password, None))!;
        Assert.Matches("^wct_[A-Za-z0-9_-]{43}$", sent.Ticket);
        Assert.Equal((Maya, _time.GetUtcNow().AddMinutes(10)), (sent.SentTo, sent.ExpiresAt));
        Assert.Equal((Maya, "Your code to sign in to your wallet"), (sent.TestMail!.To, sent.TestMail.Subject));
        Assert.Matches(@"\AYour code is [0-9]{6}\. It works for 10 minutes\.\n\nIf you are not signing in just now, somebody else knows your password\.", sent.TestMail.Text);
        var second = await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);

        Assert.Equal(first.Identity.Account, second.Identity.Account);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(new AccessHistory(Fixtures.Start, 0, 0), second.History);
        Assert.NotNull(await _access.FindWalletAsync(first.Token, None)); // the other device goes on
        Assert.Equal(2, _holders.Added);
    }

    [Fact]
    public async Task ThePasswordOrTheAddressAlone_GetsNobodyIn_AndTheAnswerDoesNotSayWhichIsWrong()
    {
        await SignUpAsync(Maya);

        foreach (var (address, password) in new (string?, string?)[]
        {
            (Maya, Wrong), (Maya, null), (Maya, string.Empty), (Ravi, Password), ("maya", Password), (null, Password), (null, null),
            ("maya@gmail.com", Password), // not even that the sandbox would not write there
        })
        {
            Assert.Null(await _access.StartSignInAsync(address, password, None));
        }

        Assert.Single(_codes.Kept); // that of signing up
    }

    [Fact]
    public async Task WrongPasswords_AreCounted_AndNeverKeepThePersonOut()
    {
        var first = await SignUpAsync(Maya);
        for (var guess = 1; guess <= 7; guess++)
        {
            Assert.Null(await _access.StartSignInAsync(Maya, Wrong, None));
        }

        var next = await SignInAsync(Maya);

        Assert.Equal(new AccessHistory(Fixtures.Start, 0, 7), next.History);
        Assert.Equal(new AccessHistory(Fixtures.Start, 0, 0), (await SignInAsync(Maya)).History); // counted afresh
        Assert.Equal(first.Identity.Account, next.Identity.Account);
        Assert.Equal(7, _log.Lines.Count(line => line == $"Warning: Wallet holder sign-in failed for {next.Identity.Account}. "));
    }

    [Fact]
    public async Task SigningUpWithAnAddressThatHasAWallet_LooksTheSame_AndOnlyTheMailSaysSo()
    {
        await SignUpAsync(Maya);

        var fresh = await _access.SignUpAsync(Ravi, Password, None);
        var taken = await _access.SignUpAsync(Maya, "another password of theirs", None);

        Assert.Matches("^wct_[A-Za-z0-9_-]{43}$", taken.Ticket);
        Assert.Equal((Maya, fresh.ExpiresAt), (taken.SentTo, taken.ExpiresAt));
        Assert.Equal((Maya, "You already have a wallet"), (taken.TestMail!.To, taken.TestMail.Subject));
        Assert.DoesNotMatch("[0-9]", taken.TestMail.Text);

        // None of the million codes there are is the right one, and there is nothing to tell the two tickets apart by.
        Assert.Equal(1, CodesThatWork(fresh.Ticket, _codes.Kept[^2]));
        Assert.Equal(0, CodesThatWork(taken.Ticket, _codes.Kept[^1]));
        var (theirs, others) = (_codes.Kept[^1], _codes.Kept[^2]);
        Assert.Equal((others.Purpose, others.WalletId, others.ExpiresAt), (theirs.Purpose, theirs.WalletId, theirs.ExpiresAt));
        Assert.Equal((64, 64), (theirs.CodeSha256.Length, others.CodeSha256.Length));
        await AssertRefusedAsync("CODE_NOT_VALID", "That is not the code we sent. Look for the latest mail from us, and enter the 6 digits in it.", taken.Ticket, "123456");
        Assert.True(PasswordHashing.Verify(Password, (await _holders.FindSignInAsync(Maya, None))!.PasswordHash)); // nothing was changed

        static int CodesThatWork(string ticket, WalletCode kept) => Enumerable.Range(0, 1_000_000).AsParallel()
            .Count(code => WalletCodes.Hash(ticket, code.ToString("D6", CultureInfo.InvariantCulture)) == kept.CodeSha256);
    }

    [Fact]
    public async Task ACode_WorksOnce()
    {
        var sent = await _access.SignUpAsync(Maya, Password, None);
        await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);

        await AssertNoLongerWorksAsync(sent);
        Assert.Equal(1, _holders.Added);

        var next = (await _access.StartSignInAsync(Maya, Password, None))!;
        await _access.EnterCodeAsync(next.Ticket, CodeIn(next), None);
        await AssertNoLongerWorksAsync(next);
    }

    [Fact]
    public async Task ACode_WorksOnlyWithItsOwnTicket_AndForTenMinutes()
    {
        var first = await _access.SignUpAsync(Maya, Password, None);
        var second = await _access.SignUpAsync(Ravi, Password, None);
        if (CodeIn(first) != CodeIn(second)) // which one time in a million they are
        {
            await AssertRefusedAsync("CODE_NOT_VALID", null, first.Ticket, CodeIn(second));
        }

        _time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        Assert.Equal(Maya, (await _access.EnterCodeAsync(first.Ticket, CodeIn(first), None)).Identity.DisplayName);
        _time.Advance(TimeSpan.FromTicks(1));
        await AssertNoLongerWorksAsync(second);
        Assert.Null(await _holders.FindSignInAsync(Ravi, None));
    }

    [Fact]
    public async Task HowLongACodeWorks_CanBeSet_AndTheMailSaysIt()
    {
        _options.CodeMinutes = 3;
        var sent = await _access.SignUpAsync(Maya, Password, None);

        Assert.Equal(_time.GetUtcNow().AddMinutes(3), sent.ExpiresAt);
        Assert.Contains("It works for 3 minutes.", sent.TestMail!.Text, StringComparison.Ordinal);
        _time.Advance(TimeSpan.FromMinutes(3));
        await AssertNoLongerWorksAsync(sent);
    }

    [Fact]
    public async Task FiveWrongCodes_EndTheTicket_SoThatNobodyTriesThemAll()
    {
        var sent = await _access.SignUpAsync(Maya, Password, None);
        var wrong = NotTheCodeIn(sent);

        for (var guess = 1; guess <= 4; guess++)
        {
            await AssertRefusedAsync("CODE_NOT_VALID", null, sent.Ticket, wrong);
        }

        await AssertRefusedAsync("CODE_NO_LONGER_WORKS", "This code no longer works. Ask for a new one.", sent.Ticket, wrong);
        await AssertNoLongerWorksAsync(sent);
        Assert.Null(await _holders.FindSignInAsync(Maya, None));
    }

    [Fact]
    public async Task WhatCannotBeACode_IsNotATry()
    {
        var sent = await _access.SignUpAsync(Maya, Password, None);
        var code = CodeIn(sent);
        foreach (var typed in new[] { null, string.Empty, code[..5], code + "0", "12345a", "١٢٣٤٥٦", "      " })
        {
            await AssertRefusedAsync("CODE_NOT_VALID", null, sent.Ticket, typed);
        }

        foreach (var ticket in new[] { null, string.Empty, "wct_", sent.Ticket + "A", sent.Ticket[..^1], "whs_" + sent.Ticket[4..], "wct_" + new string('A', 5000) })
        {
            await AssertRefusedAsync("CODE_NO_LONGER_WORKS", null, ticket, code);
        }

        Assert.Equal(0, _codes.Tries);
        await AssertRefusedAsync("CODE_NO_LONGER_WORKS", null, "wct_" + new string('A', 43), code); // which nobody has
        Assert.Equal(1, _codes.Tries);
        Assert.NotNull(await _access.EnterCodeAsync(sent.Ticket, $" {code[..3]} {code[3..]} ", None)); // as people write it down
    }

    [Fact]
    public async Task WrongCodesAfterTheRightPassword_PauseTheSignIn_ForWhoeverHasThePassword()
    {
        var signedUp = await SignUpAsync(Maya);
        var other = (await _access.StartSignInAsync(Maya, Password, None))!;
        await GuessAsync(5);

        var paused = await Assert.ThrowsAsync<GatewayRuleException>(() => _access.StartSignInAsync(Maya, Password, None));
        Assert.Equal(
            ("SIGN_IN_PAUSED", "Too many wrong codes were entered, so signing in is paused for up to 15 minutes. Try again then."), (paused.Code, paused.Message));
        await AssertRefusedAsync("SIGN_IN_PAUSED", null, other.Ticket, CodeIn(other)); // a code that was sent before does not get round it
        Assert.Null(await _access.StartSignInAsync(Maya, Wrong, None)); // and a stranger is told nothing
        Assert.NotNull(await _access.FindWalletAsync(signedUp.Token, None)); // whoever is signed in stays so
        var account = signedUp.Identity.Account;
        Assert.Contains($"Warning: Wallet holder sign-in for {account} paused for 15 minutes after 5 failures in a row. ", _log.Lines);
        Assert.Contains($"Warning: Wallet holder sign-in for {account} refused: sign-in is paused after repeated failures. ", _log.Lines);

        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(new AccessHistory(Fixtures.Start, 6, 1), (await SignInAsync(Maya)).History); // five wrong codes and the try during the pause
        Assert.Equal(
            ["SignedIn", "SignInBlocked", "LockedOut", "SignInFailed", "SignInFailed", "SignInFailed", "SignInFailed", "SignInFailed", "SignedIn"],
            (await _store.ListEventsAsync(account, 20, None)).Select(line => line.Kind.ToString()));
    }

    [Fact]
    public async Task ARightCode_StartsTheCountOfWrongOnesAfresh()
    {
        await SignUpAsync(Maya);
        await GuessAsync(4);
        await SignInAsync(Maya);
        await GuessAsync(4);

        Assert.NotNull(await SignInAsync(Maya));
    }

    [Fact]
    public async Task OneAddress_GetsSixCodesAnHour_ForSigningUpAndForSigningInApart()
    {
        await SignUpAsync(Maya);
        for (var code = 2; code <= 6; code++)
        {
            await _access.SignUpAsync(Maya, Password, None); // a stranger who will not let go
        }

        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => _access.SignUpAsync(Maya, Password, None));
        Assert.Equal(("TOO_MANY_CODES", "Too many codes were sent to this address. Wait an hour, or use the latest one."), (refusal.Code, refusal.Message));
        await _access.SignUpAsync(Ravi, Password, None); // nobody else is held up

        for (var code = 1; code <= 6; code++)
        {
            Assert.NotNull(await _access.StartSignInAsync(Maya, Password, None)); // and nor is the person
        }

        Assert.Equal("TOO_MANY_CODES", (await Assert.ThrowsAsync<GatewayRuleException>(() => _access.StartSignInAsync(Maya, Password, None))).Code);
        _time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
        await Assert.ThrowsAsync<GatewayRuleException>(() => _access.StartSignInAsync(Maya, Password, None));
        _time.Advance(TimeSpan.FromTicks(1));
        Assert.NotNull(await _access.StartSignInAsync(Maya, Password, None));
        Assert.NotNull(await _access.SignUpAsync(Maya, Password, None));
    }

    [Theory]
    [InlineData("maya", Password, "INVALID_EMAIL")]
    [InlineData(null, Password, "INVALID_EMAIL")]
    [InlineData("maya@gmail.com", Password, "TEST_EMAILS_ONLY")]
    [InlineData(Maya, null, "PASSWORD_NOT_ALLOWED")]
    [InlineData(Maya, "eleven char", "PASSWORD_NOT_ALLOWED")]
    [InlineData("maya", "short", "INVALID_EMAIL")] // the first thing wrong is said first
    public async Task WhatCannotBeUsedToSignUp_IsRefused_AndNothingIsKept(string? address, string? password, string code)
    {
        Assert.Equal(code, (await Assert.ThrowsAsync<GatewayRuleException>(() => _access.SignUpAsync(address, password, None))).Code);
        Assert.Empty(_codes.Kept);
    }

    [Fact]
    public async Task APassword_HasTwelveToAHundredAndTwentyEightCharacters()
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => _access.SignUpAsync(Maya, new string('x', 129), None));
        Assert.Equal(("PASSWORD_NOT_ALLOWED", "Choose a password of 12 to 128 characters."), (refusal.Code, refusal.Message));

        Assert.NotNull(await _access.SignUpAsync(Maya, new string('x', 128), None));
        Assert.NotNull(await _access.SignUpAsync(Maya, new string('x', 12), None));
    }

    [Fact]
    public async Task TwoWhoSignUpWithOneAddress_GetOneWallet()
    {
        var first = await _access.SignUpAsync(Maya, Password, None);
        var second = await _access.SignUpAsync(Maya, "another password of theirs", None);
        var signIn = await _access.EnterCodeAsync(first.Ticket, CodeIn(first), None);

        await AssertRefusedAsync("WALLET_EXISTS", "This address has a wallet by now. Sign in to it instead.", second.Ticket, CodeIn(second));

        Assert.Equal(1, _holders.Added);
        var holder = (await _holders.FindSignInAsync(Maya, None))!;
        Assert.Equal(signIn.Identity.Account, holder.WalletId.ToString());
        Assert.True(PasswordHashing.Verify(Password, holder.PasswordHash));
        await AssertNoLongerWorksAsync(second);
    }

    [Fact]
    public async Task ASession_EndsAfterHalfAnHourUnused_OrTwelveHours_OrWhenItsHolderSignsOut()
    {
        var phone = await SignUpAsync(Maya);
        var laptop = await SignInAsync(Maya);

        await _access.SignOutAsync((await _access.FindWalletAsync(phone.Token, None))!, None);
        Assert.Null(await _access.FindWalletAsync(phone.Token, None));
        Assert.NotNull(await _access.FindWalletAsync(laptop.Token, None));
        Assert.Contains($"Information: Wallet holder {phone.Identity.Account} signed out (session {phone.Identity.SessionId}). ", _log.Lines);

        for (var minutes = 30; minutes < 12 * 60; minutes += 30)
        {
            _time.Advance(TimeSpan.FromMinutes(30));
            Assert.NotNull(await _access.FindWalletAsync(laptop.Token, None));
        }

        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await _access.FindWalletAsync(laptop.Token, None)); // twelve hours, however much it was used

        var tablet = await SignInAsync(Maya);
        _time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromTicks(1));
        Assert.Null(await _access.FindWalletAsync(tablet.Token, None));
    }

    [Fact]
    public async Task OnlyATokenOfThisKind_OpensAWallet()
    {
        var signIn = await SignUpAsync(Maya);
        var secret = signIn.Token[4..];
        foreach (var token in new[] { null, string.Empty, "whs_", "wls_" + secret, "mcs_" + secret, "WHS_" + secret, signIn.Token + "A", "whs_" + new string('A', 43) })
        {
            Assert.Null(await _access.FindWalletAsync(token, None));
        }

        Assert.Equal(
            [true, true, false, false, false],
            new[] { signIn.Token, "whs_", "wls_" + secret, "WHS_" + secret, null }.Select(WalletAccessService.IsSessionToken));
    }

    [Fact]
    public async Task WhenAPersonIsForgotten_TheirSessionsAndCodesOpenNothing()
    {
        var signIn = await SignUpAsync(Maya);
        var sent = (await _access.StartSignInAsync(Maya, Password, None))!;

        _holders.Forgotten = true;

        Assert.Null(await _access.FindWalletAsync(signIn.Token, None));
        await AssertRefusedAsync("CODE_NO_LONGER_WORKS", null, sent.Ticket, CodeIn(sent));
        Assert.Null(await _access.StartSignInAsync(Maya, Password, None));
    }

    [Fact]
    public async Task ANewPassword_EndsTheSessionsThatWereOpenedWithTheOldOne()
    {
        var before = await SignUpAsync(Maya);
        _holders.NewPasswordHash = PasswordHashing.Hash(Wrong);

        Assert.Null(await _access.FindWalletAsync(before.Token, None));
        Assert.Null(await _access.StartSignInAsync(Maya, Password, None));
        var sent = (await _access.StartSignInAsync(Maya, Wrong, None))!;
        Assert.NotNull(await _access.FindWalletAsync((await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None)).Token, None));
    }

    [Fact]
    public async Task FreezingTheWallet_SignsEverybodyOut_AndWhoeverSignsInAgainStaysIn()
    {
        var phone = await SignUpAsync(Maya);
        var laptop = await SignInAsync(Maya);
        var ravi = await SignUpAsync(Ravi);
        var waiting = (await _access.StartSignInAsync(Maya, Password, None))!;

        await _people.FreezeAsync(Guid.Parse(phone.Identity.Account), None);

        Assert.Null(await _access.FindWalletAsync(phone.Token, None));
        Assert.Null(await _access.FindWalletAsync(laptop.Token, None));
        Assert.NotNull(await _access.FindWalletAsync(ravi.Token, None));
        var again = await _access.EnterCodeAsync(waiting.Ticket, CodeIn(waiting), None);
        Assert.NotNull(await _access.FindWalletAsync(again.Token, None));

        await _people.LiftFreezeAsync(Guid.Parse(phone.Identity.Account), None);
        Assert.NotNull(await _access.FindWalletAsync(again.Token, None));
        Assert.Null(await _access.FindWalletAsync(phone.Token, None)); // it never comes back
    }

    [Fact]
    public async Task WhoeverHasNoPhone_FreezesWithTheAddressAndThePasswordAlone()
    {
        var phone = await SignUpAsync(Maya);
        var ravi = await SignUpAsync(Ravi);
        var walletId = Guid.Parse(phone.Identity.Account);
        var codes = _codes.Kept.Count;

        Assert.False(await _access.FreezeAsync(Maya, Wrong, None));
        Assert.False(await _access.FreezeAsync(Maya, null, None));
        Assert.False(await _access.FreezeAsync("nobody@example.com", Password, None));
        Assert.False(await _access.FreezeAsync("not an address", Password, None));
        Assert.Null((await _people.GetAsync(walletId, None)).FrozenByHolderAt);
        Assert.NotNull(await _access.FindWalletAsync(phone.Token, None));
        Assert.Equal(2, (await _store.GetGuardAsync(phone.Identity.Account, None)).WrongPasswords);
        Assert.Equal(2, _log.Lines.Count(line => line == $"Warning: Wallet holder sign-in failed for {walletId}. "));
        Assert.Equal(2, _log.Lines.Count(line => line == "Warning: Wallet holder sign-in failed: nobody signs in with that name. "));

        Assert.True(await _access.FreezeAsync(" MAYA@example.com ", Password, None));

        Assert.Equal(_time.GetUtcNow(), (await _people.GetAsync(walletId, None)).FrozenByHolderAt);
        Assert.Null(await _access.FindWalletAsync(phone.Token, None));
        Assert.Null((await _people.GetAsync(Guid.Parse(ravi.Identity.Account), None)).FrozenByHolderAt);
        Assert.Equal(codes, _codes.Kept.Count); // nothing was mailed
    }

    [Fact]
    public async Task SomebodyWhoPausedTheSignIn_CannotKeepItsOwnerFromFreezing()
    {
        var phone = await SignUpAsync(Maya);
        await GuessAsync(5);
        Assert.Equal("SIGN_IN_PAUSED", (await Assert.ThrowsAsync<GatewayRuleException>(() => _access.StartSignInAsync(Maya, Password, None))).Code);

        Assert.True(await _access.FreezeAsync(Maya, Password, None));

        Assert.Null(await _access.FindWalletAsync(phone.Token, None));
    }

    [Fact]
    public async Task HowManyCodesAnAddressGets_IsASetting()
    {
        _options.CodesPerHour = 2;
        await _access.SignUpAsync(Maya, Password, None);
        await _access.SignUpAsync(Maya, Password, None);
        Assert.Equal("TOO_MANY_CODES", (await Assert.ThrowsAsync<GatewayRuleException>(() => _access.SignUpAsync(Maya, Password, None))).Code);
        await _access.SignUpAsync(Ravi, Password, None);
    }

    [Fact]
    public async Task NoPasswordCodeTicketTokenOrAddress_IsKeptInTheOpenOrLogged()
    {
        var sent = await _access.SignUpAsync(Maya, Password, None);
        await AssertRefusedAsync("CODE_NOT_VALID", null, sent.Ticket, NotTheCodeIn(sent));
        var signIn = await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
        await _access.StartSignInAsync(Maya, Wrong, None);
        await _access.StartSignInAsync(Ravi, Wrong, None);

        var kept = Assert.Single(_codes.Kept);
        Assert.Equal((WalletCodes.HashSecret(sent.Ticket), WalletCodes.Hash(sent.Ticket, CodeIn(sent))), (kept.TicketSha256, kept.CodeSha256));
        Assert.True(PasswordHashing.Verify(Password, kept.PasswordHash!));
        var holder = await _holders.FindSignInAsync(Maya, None);
        foreach (var secret in new[] { Password, sent.Ticket, signIn.Token })
        {
            Assert.DoesNotContain(secret, $"{kept} {holder}", StringComparison.Ordinal);
        }

        foreach (var secret in new[] { Password, Wrong, sent.Ticket, CodeIn(sent), signIn.Token, Maya, Ravi })
        {
            Assert.DoesNotContain(_log.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Contains("Warning: Wallet holder sign-in failed: nobody signs in with that name. ", _log.Lines);
        Assert.Contains($"Information: Wallet holder {signIn.Identity.Account} signed in (session {signIn.Identity.SessionId}). ", _log.Lines);
    }

    [Fact]
    public void Codes_HaveSixDigits_AndWhatIsKeptOfThemDependsOnTheTicket()
    {
        var codes = Enumerable.Range(0, 2_000).Select(_ => WalletCodes.NewCode()).ToList();
        Assert.All(codes, code => Assert.Matches("^[0-9]{6}$", code));
        Assert.Contains(codes, code => code[0] == '0');
        Assert.Contains(codes, code => code[0] == '9');
        Assert.True(codes.Distinct().Count() > 1_900);

        Assert.Equal(WalletCodes.Hash("wct_a", "123456"), WalletCodes.Hash("wct_a", "123456"));
        Assert.NotEqual(WalletCodes.Hash("wct_a", "123456"), WalletCodes.Hash("wct_b", "123456"));
        Assert.NotEqual(WalletCodes.Hash("wct_a", "123456"), WalletCodes.Hash("wct_a", "123457"));
        Assert.NotEqual(WalletCodes.Hash("wct_a", "123456"), WalletCodes.Hash("wct_a1", "23456")); // where one ends and the other begins counts
        Assert.Matches("^[0-9a-f]{64}$", WalletCodes.HashSecret("wct_a"));
    }

    [Theory]
    [InlineData("maya@example.com", true)]
    [InlineData("maya@mail.example.net", true)]
    [InlineData("maya@example.org", true)]
    [InlineData("maya@shop.example", true)]
    [InlineData("maya@shop.test", true)]
    [InlineData("maya@gmail.com", false)]
    [InlineData("maya@example.co", false)]
    [InlineData("maya@anexample.com", false)]
    [InlineData("maya@example.com.shop.in", false)]
    [InlineData("example.com@shop.in", false)]
    [InlineData("maya@latest.shop", false)]
    public void TheSandbox_WritesOnlyToAddressesThatNobodyHas(string address, bool allowed)
    {
        var refusal = Record.Exception(() => new SandboxWalletMailer().EnsureMayWriteTo(address)) as GatewayRuleException;
        Assert.Equal(allowed ? null : "TEST_EMAILS_ONLY", refusal?.Code);
        Assert.True(allowed || refusal!.Message.EndsWith("What you entered was not kept.", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSettings_AreWhatTheDocumentsSay_AndHaveLimits()
    {
        var options = new WalletAccessOptions();
        Assert.Equal(
            (30, 12, 5, 15, 20, 10, 6),
            (options.SessionIdleMinutes, options.SessionMaxHours, options.MaxFailedAttempts, options.LockoutMinutes, options.SignInAttemptsPerMinute, options.CodeMinutes, options.CodesPerHour));
        Assert.Empty(ProblemsWith(options));
        Assert.Empty(ProblemsWith(new() { CodeMinutes = 1, CodesPerHour = 1 }));
        Assert.Empty(ProblemsWith(new() { CodeMinutes = 60, CodesPerHour = 100 }));

        foreach (var minutes in new[] { 0, 61 })
        {
            Assert.Equal(["Gateway:Wallet:SignIn CodeMinutes must be between 1 and 60."], ProblemsWith(new() { CodeMinutes = minutes }));
        }

        foreach (var codes in new[] { 0, 101 })
        {
            Assert.Equal(["Gateway:Wallet:SignIn CodesPerHour must be between 1 and 100."], ProblemsWith(new() { CodesPerHour = codes }));
        }

        Assert.Equal(["Gateway:Wallet:SignIn SessionIdleMinutes must be between 1 and 240."], ProblemsWith(new() { SessionIdleMinutes = 0 }));

        static IEnumerable<string> ProblemsWith(WalletAccessOptions options) => new WalletAccessOptionsValidator().Validate(null, options).Failures ?? [];
    }

    private static string CodeIn(WalletCodeSent sent) => SixDigits().Match(sent.TestMail!.Text).Value;

    private static string NotTheCodeIn(WalletCodeSent sent) => CodeIn(sent) == "000000" ? "000001" : "000000";

    private async Task<AccessSignIn> SignUpAsync(string address)
    {
        var sent = await _access.SignUpAsync(address, Password, None);
        return await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
    }

    private async Task<AccessSignIn> SignInAsync(string address)
    {
        var sent = (await _access.StartSignInAsync(address, Password, None))!;
        return await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None);
    }

    /// <summary>Someone who knows Maya's password and not the code.</summary>
    private async Task GuessAsync(int times)
    {
        var sent = (await _access.StartSignInAsync(Maya, Password, None))!;
        for (var guess = 1; guess <= times; guess++)
        {
            await Assert.ThrowsAsync<GatewayRuleException>(() => _access.EnterCodeAsync(sent.Ticket, NotTheCodeIn(sent), None));
        }
    }

    private Task AssertNoLongerWorksAsync(WalletCodeSent sent) =>
        AssertRefusedAsync("CODE_NO_LONGER_WORKS", "This code no longer works. Ask for a new one.", sent.Ticket, CodeIn(sent));

    private async Task AssertRefusedAsync(string code, string? message, string? ticket, string? typed)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(() => _access.EnterCodeAsync(ticket, typed, None));
        Assert.Equal((code, message ?? refusal.Message), (refusal.Code, refusal.Message));
    }

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex SixDigits();

    /// <summary>Remembers which codes were kept, and counts how often one was tried.</summary>
    private sealed class WatchedCodes : IWalletCodeStore
    {
        private readonly InMemoryWalletCodeStore _inner = new();

        public List<WalletCode> Kept { get; } = [];

        public int Tries { get; private set; }

        public async Task<bool> KeepAsync(WalletCode code, int mostInAnHour, CancellationToken cancellationToken)
        {
            var kept = await _inner.KeepAsync(code, mostInAnHour, cancellationToken);
            if (kept)
            {
                Kept.Add(code);
            }

            return kept;
        }

        public Task<WalletCodeTry?> TryAsync(string ticketSha256, string codeSha256, int mostWrong, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Tries++;
            return _inner.TryAsync(ticketSha256, codeSha256, mostWrong, now, cancellationToken);
        }
    }

    /// <summary>Counts who signed up, can forget everybody, and can give everybody another password.</summary>
    private sealed class WatchedHolders(InMemoryWalletHolderStore inner) : IWalletHolderStore
    {
        public int Added { get; private set; }

        public bool Forgotten { get; set; }

        public string? NewPasswordHash { get; set; }

        public async Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken) =>
            Forgotten ? null : await inner.FindAsync(walletId, cancellationToken);

        public async Task<WalletSignIn?> FindSignInAsync(Guid walletId, CancellationToken cancellationToken) =>
            Now(await inner.FindSignInAsync(walletId, cancellationToken));

        public async Task<WalletSignIn?> FindSignInAsync(string address, CancellationToken cancellationToken) =>
            Now(await inner.FindSignInAsync(address, cancellationToken));

        public async Task<WalletSignIn?> FindSignInByPhoneAsync(string secretSha256, CancellationToken cancellationToken) =>
            Now(await inner.FindSignInByPhoneAsync(secretSha256, cancellationToken));

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken) => inner.ListSecretsAsync(cancellationToken);

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken) =>
            inner.ReplaceSecretAsync(secret, text, cancellationToken);

        public Task<WalletStanding?> FindStandingAsync(Guid walletId, CancellationToken cancellationToken) =>
            inner.FindStandingAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<WalletHolderOverview>> ListWaitingAsync(CancellationToken cancellationToken) => inner.ListWaitingAsync(cancellationToken);

        public Task<IReadOnlyList<WalletHolderOverview>> ListLatestAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListLatestAsync(limit, cancellationToken);

        public Task<Guid?> SaveAsync(WalletHolder holder, CancellationToken cancellationToken) => inner.SaveAsync(holder, cancellationToken);

        public async Task<bool> AddAsync(
            WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken)
        {
            var added = await inner.AddAsync(holder, wallet, balances, cancellationToken);
            Added += added ? 1 : 0;
            return added;
        }

        private WalletSignIn? Now(WalletSignIn? kept) =>
            kept is null || Forgotten ? null : kept with { PasswordHash = NewPasswordHash ?? kept.PasswordHash };
    }
}
