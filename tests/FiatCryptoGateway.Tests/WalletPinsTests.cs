using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>Choosing a PIN, checking it, and opening the wallet with it on a phone that is remembered.</summary>
public sealed class WalletPinsTests
{
    private const string Password = "monsoon in the western ghats";
    private const string Pin = "908172";
    private const string WrongPin = "271809";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(TestPeople.At);
    private readonly LogSink _log = new();
    private readonly InMemoryWalletHolderStore _holders;
    private readonly InMemoryWalletAccessStore _sessions = new();
    private readonly WatchedLocks _locks = new();
    private readonly WalletAccessOptions _options = new();
    private readonly WalletPeople _people;
    private readonly WalletPins _pins;
    private readonly WalletAccessService _access;

    public WalletPinsTests()
    {
        var wallets = new InMemoryWalletStore(new InMemoryLedgerStore());
        _holders = new InMemoryWalletHolderStore(wallets);
        _people = new WalletPeople(_holders, new SandboxPersonVerifier(_time), _locks, _time, new CapturingLogger<WalletPeople>(_log));
        _pins = PinsWith(Protector(SomeKey(1)));
        _access = AccessWith(wallets, _pins);
    }

    [Fact]
    public async Task APin_IsKeptEncrypted_AndWithItAHash()
    {
        var (maya, ravi) = (await SignUpAsync("maya@example.com"), await SignUpAsync("ravi@example.com"));

        _time.Advance(TimeSpan.FromHours(1));
        var chosen = await _access.ChoosePinAsync(maya, Password, Pin, None);
        await _access.ChoosePinAsync(ravi, Password, Pin, None);

        var kept = (await _holders.FindAsync(maya, None))!.Pin!;
        Assert.Equal((chosen.Pin, _time.GetUtcNow()), (kept, kept.ChosenAt));
        Assert.Matches(@"^v1\.[0-9a-f]{8}\.[A-Za-z0-9_-]{38,}$", kept.Kept);
        var hash = Protector(SomeKey(1)).Reveal(kept.Kept, $"wallet-pin:{maya}");
        Assert.StartsWith("pbkdf2-sha256:20000:", hash, StringComparison.Ordinal);
        Assert.True(PasswordHashing.Verify(Pin, hash));

        // Somebody else's text, copied into her row, is not her PIN, although they have the same one.
        var his = (await _holders.FindAsync(ravi, None))!.Pin!.Kept;
        Assert.NotEqual(kept.Kept, his);
        Assert.Throws<SecretUnreadableException>(() => Protector(SomeKey(1)).Reveal(his, $"wallet-pin:{maya}"));
        Assert.DoesNotContain(_log.Lines, line => line.Contains(Pin, StringComparison.Ordinal) || line.Contains(hash, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChoosingAPin_TakesThePassword_AlsoTheSecondTime()
    {
        var maya = await SignUpAsync("maya@example.com");

        await AssertRefusedAsync("PIN_TOO_EASY", () => _access.ChoosePinAsync(maya, "not her password", "123456", None)); // not even looked at
        Assert.Equal(0, (await _sessions.GetGuardAsync(maya.ToString(), None)).WrongPasswords);
        foreach (var wrong in new[] { "not her password", null, string.Empty })
        {
            await AssertRefusedAsync("WRONG_PASSWORD", () => _access.ChoosePinAsync(maya, wrong, Pin, None), "That is not your password.");
        }

        Assert.Equal(3, (await _sessions.GetGuardAsync(maya.ToString(), None)).WrongPasswords);
        Assert.Null((await _people.GetAsync(maya, None)).Pin);

        await _access.ChoosePinAsync(maya, Password, Pin, None);
        await AssertRefusedAsync("WRONG_PASSWORD", () => _access.ChoosePinAsync(maya, "not her password", WrongPin, None));
        await _pins.CheckAsync(maya, Pin);
        await _access.ChoosePinAsync(maya, Password, WrongPin, None);
        await _pins.CheckAsync(maya, WrongPin);
        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, Pin));
        await AssertRefusedAsync("WRONG_PASSWORD", () => _access.ChoosePinAsync(Guid.NewGuid(), Password, Pin, None)); // nobody has this wallet
    }

    [Fact]
    public async Task AWrongPin_IsCounted_ARightOneForgivesIt_AndTooManyBlockThePin()
    {
        _options.MaxFailedAttempts = 3;
        var maya = await SignUpAsync("maya@example.com", Pin);
        await _pins.CheckAsync(maya, Pin);
        await AssertRefusedAsync("INVALID_PIN", () => _pins.CheckAsync(maya, "90817")); // no try at all
        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, WrongPin), "That is not your PIN. You can try 2 times more.");
        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, WrongPin), "That is not your PIN. You can try once more.");
        Assert.Equal(2, (await _people.GetAsync(maya, None)).Pin!.WrongTries);

        await _pins.CheckAsync(maya, Pin);
        Assert.Equal(0, (await _people.GetAsync(maya, None)).Pin!.WrongTries);

        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, WrongPin));
        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, WrongPin));
        await AssertRefusedAsync("PIN_BLOCKED", () => _pins.CheckAsync(maya, WrongPin));
        await AssertRefusedAsync("PIN_BLOCKED", () => _pins.CheckAsync(maya, Pin));
        Assert.Equal(_time.GetUtcNow(), (await _people.GetAsync(maya, None)).Pin!.BlockedAt);

        await _access.ChoosePinAsync(maya, Password, Pin, None); // the same one will do
        await _pins.CheckAsync(maya, Pin);
    }

    [Fact]
    public async Task ManyPinsAtTheSameMoment_AreTriedOneAfterTheOther()
    {
        var maya = await SignUpAsync("maya@example.com", Pin);

        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => Task.Run(async () =>
            (await Assert.ThrowsAsync<GatewayRuleException>(() => _pins.CheckAsync(maya, $"{200_000 + n}"))).Code)));

        Assert.Equal((4, 8), (answers.Count(code => code == "WRONG_PIN"), answers.Count(code => code == "PIN_BLOCKED")));
        Assert.Equal(5, (await _people.GetAsync(maya, None)).Pin!.WrongTries);
    }

    [Fact]
    public async Task ATry_CountsAlsoWhenWhoeverMadeItHasGone()
    {
        var maya = await SignUpAsync("maya@example.com", Pin);
        var phone = await _access.RememberPhoneAsync(maya, None);
        using var hangsUp = new CancellationTokenSource();
        _locks.Tokens.Clear();
        _locks.BeforeEach = hangsUp.Cancel;

        await AssertRefusedAsync("WRONG_PIN", () => _access.OpenOnPhoneAsync(phone.Secret, WrongPin, hangsUp.Token));

        Assert.False(Assert.Single(_locks.Tokens).CanBeCanceled);
        Assert.Equal(1, (await _people.GetAsync(maya, None)).Pin!.WrongTries);
    }

    [Fact]
    public async Task WithoutTheKey_NoPinIsChosenOrChecked_AndNobodyIsBlamed()
    {
        var maya = await SignUpAsync("maya@example.com", Pin);
        var before = (await _people.GetAsync(maya, None)).Pin;
        var (none, another) = (PinsWith(Protector(null)), PinsWith(Protector(SomeKey(2))));

        await AssertRefusedAsync("PIN_UNAVAILABLE", () => none.ChooseAsync(maya, WrongPin, None), "No PIN can be chosen just now. Try again later.");
        Assert.StartsWith(
            "Error: Nobody can choose a PIN for their wallet. The gateway has no key to keep secrets with. Set Gateway:Secrets:Key to ", _log.Lines[^1], StringComparison.Ordinal);
        foreach (var pins in new[] { none, another })
        {
            await AssertRefusedAsync(
                "PIN_UNAVAILABLE", () => pins.CheckAsync(maya, WrongPin), "Your PIN cannot be checked just now. Try again later, or choose another one.");
            Assert.StartsWith(
                $"Error: The PIN of wallet {maya} cannot be checked. A kept secret cannot be read: it needs the key ", _log.Lines[^1], StringComparison.Ordinal);
        }

        Assert.Equal(before, (await _people.GetAsync(maya, None)).Pin);
        await _pins.CheckAsync(maya, Pin); // the key is back
        await another.ChooseAsync(maya, WrongPin, None); // or the person chooses another PIN, which the key in use now keeps
        await another.CheckAsync(maya, WrongPin);
    }

    [Fact]
    public async Task WhenTheKeyIsChanged_EveryPinGoesOnWorking()
    {
        var (maya, ravi) = (await SignUpAsync("maya@example.com", Pin), await SignUpAsync("ravi@example.com", WrongPin));
        var nobody = await SignUpAsync("lena@example.com");
        await _access.RememberPhoneAsync(maya, None);
        await AssertRefusedAsync("WRONG_PIN", () => _pins.CheckAsync(maya, WrongPin));
        var before = await _people.GetAsync(maya, None);
        var listed = Assert.Single(await _holders.ListSecretsAsync(None), secret => secret.RecordId == maya);
        Assert.Equal(new KeptSecret($"wallet-pin:{maya}", maya, before.Pin!.Kept), listed);

        var both = Protector(SomeKey(2), SomeKey(1));
        Assert.Equal((2, 0), await new SecretRenewal([_holders], both, new CapturingLogger<SecretRenewal>(_log)).RunAsync(None));

        var after = await _people.GetAsync(maya, None);
        Assert.Equal(before.Pin with { Kept = after.Pin!.Kept }, after.Pin); // the wrong try still counts
        Assert.NotEqual(before.Pin.Kept, after.Pin.Kept);
        Assert.Equal((before.SignIn, before.SignedUpAt, before.Standing, before.Version + 1), (after.SignIn, after.SignedUpAt, after.Standing, after.Version));
        Assert.Equal(before.Phones, after.Phones);
        Assert.Equal(before.History, after.History);
        var onlyTheNewKey = PinsWith(Protector(SomeKey(2)));
        await onlyTheNewKey.CheckAsync(maya, Pin);
        await onlyTheNewKey.CheckAsync(ravi, WrongPin);
        Assert.Null((await _people.GetAsync(nobody, None)).Pin);

        // A PIN that was chosen after the list was made is not written over.
        Assert.False(await _holders.ReplaceSecretAsync(listed, "v1.something.else", None));
        Assert.False(await _holders.ReplaceSecretAsync(listed with { RecordId = nobody }, "v1.something.else", None));
        Assert.False(await _holders.ReplaceSecretAsync(listed with { RecordId = Guid.NewGuid() }, "v1.something.else", None));
        await onlyTheNewKey.CheckAsync(maya, Pin);
    }

    [Fact]
    public async Task APhoneThatIsRemembered_OpensTheWalletWithThePinAlone()
    {
        var maya = await SignUpAsync("maya@example.com", Pin);
        await SignUpAsync("ravi@example.com", Pin);
        _time.Advance(TimeSpan.FromMinutes(1));

        var phone = await _access.RememberPhoneAsync(maya, None);

        Assert.Matches("^whp_[A-Za-z0-9_-]{43}$", phone.Secret);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(phone.Secret)));
        Assert.Equal([new RememberedPhone(phone.PhoneId, sha256, _time.GetUtcNow())], (await _people.GetAsync(maya, None)).Phones);

        _time.Advance(TimeSpan.FromDays(40)); // no session lasts that long
        await AssertRefusedAsync("WRONG_PIN", () => _access.OpenOnPhoneAsync(phone.Secret, WrongPin, None));
        var opened = (await _access.OpenOnPhoneAsync(phone.Secret, Pin, None))!;

        Assert.Matches("^whs_[A-Za-z0-9_-]{43}$", opened.Token);
        Assert.Equal(
            (maya.ToString(), "maya@example.com", _time.GetUtcNow().AddHours(12)),
            (opened.Identity.Account, opened.Identity.DisplayName, opened.Identity.ExpiresAt));
        Assert.Equal(new WalletIdentity(maya, opened.Identity.SessionId), await _access.FindWalletAsync(opened.Token, None));
        Assert.NotNull(await _access.OpenOnPhoneAsync(phone.Secret, Pin, None)); // as often as they like
        Assert.DoesNotContain(_log.Lines, line => line.Contains(phone.Secret, StringComparison.Ordinal) || line.Contains(Pin, StringComparison.Ordinal));
    }

    [Fact]
    public async Task APhoneThatIsNotRemembered_IsToldSo_AndTriesNoPin()
    {
        var (maya, ravi) = (await SignUpAsync("maya@example.com", Pin), await SignUpAsync("ravi@example.com", Pin));
        var (phone, his) = (await _access.RememberPhoneAsync(maya, None), await _access.RememberPhoneAsync(ravi, None));
        foreach (var secret in new[]
                 {
                     null, string.Empty, "whp_", phone.Secret + "A", phone.Secret[..^1], "whs_" + phone.Secret[4..], "whp_" + new string('A', 43),
                 })
        {
            Assert.Null(await _access.OpenOnPhoneAsync(secret, WrongPin, None));
        }

        // Nobody makes somebody else's phone forgotten.
        await _access.ForgetPhoneAsync(ravi, phone.PhoneId, None);
        Assert.NotNull(await _access.OpenOnPhoneAsync(phone.Secret, Pin, None));
        await _access.ForgetPhoneAsync(maya, phone.PhoneId, None);
        Assert.Null(await _access.OpenOnPhoneAsync(phone.Secret, WrongPin, None));

        // A freeze forgets every phone, also for after it is lifted.
        var next = await _access.RememberPhoneAsync(maya, None);
        await _people.FreezeAsync(maya, None);
        await _people.LiftFreezeAsync(maya, None);
        Assert.Null(await _access.OpenOnPhoneAsync(next.Secret, WrongPin, None));

        Assert.Equal(0, (await _people.GetAsync(maya, None)).Pin!.WrongTries);
        Assert.NotNull(await _access.OpenOnPhoneAsync(his.Secret, Pin, None));
    }

    [Fact]
    public async Task OnlyWhoeverHasAPinThatWorks_HasAPhoneRemembered()
    {
        var maya = await SignUpAsync("maya@example.com");
        await AssertRefusedAsync("PIN_NOT_CHOSEN", () => _access.RememberPhoneAsync(maya, None));

        await _access.ChoosePinAsync(maya, Password, Pin, None);
        var phone = await _access.RememberPhoneAsync(maya, None);
        for (var wrong = 1; wrong <= 5; wrong++)
        {
            await Assert.ThrowsAsync<GatewayRuleException>(() => _pins.CheckAsync(maya, WrongPin));
        }

        await AssertRefusedAsync("PIN_BLOCKED", () => _access.RememberPhoneAsync(maya, None));
        await AssertRefusedAsync("PIN_BLOCKED", () => _access.OpenOnPhoneAsync(phone.Secret, Pin, None));
        await _access.ChoosePinAsync(maya, Password, "314628", None);
        Assert.NotNull(await _access.OpenOnPhoneAsync(phone.Secret, "314628", None));
    }

    [Fact]
    public async Task WhileTheSignInIsPaused_NoPhoneOpensTheWalletEither()
    {
        var maya = await SignUpAsync("maya@example.com", Pin);
        var phone = await _access.RememberPhoneAsync(maya, None);
        var sent = (await _access.StartSignInAsync("maya@example.com", Password, None))!;
        var wrongCode = CodeIn(sent) == "000000" ? "000001" : "000000";
        for (var wrong = 1; wrong <= 5; wrong++)
        {
            await Assert.ThrowsAsync<GatewayRuleException>(() => _access.EnterCodeAsync(sent.Ticket, wrongCode, None));
        }

        await AssertRefusedAsync("SIGN_IN_PAUSED", () => _access.OpenOnPhoneAsync(phone.Secret, Pin, None));
        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.NotNull(await _access.OpenOnPhoneAsync(phone.Secret, Pin, None));
    }

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static SecretProtector Protector(string? key, params string[] previousKeys)
    {
        var options = new SecretsOptions { Key = key ?? string.Empty };
        foreach (var previous in previousKeys)
        {
            options.PreviousKeys.Add(previous);
        }

        return new SecretProtector(Options.Create(options), []);
    }

    private static string CodeIn(WalletCodeSent sent) => Regex.Match(sent.TestMail!.Text, "[0-9]{6}").Value;

    private static async Task AssertRefusedAsync(string code, Func<Task> act, string? message = null)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(act);
        Assert.Equal((code, message ?? refusal.Message), (refusal.Code, refusal.Message));
    }

    private WalletPins PinsWith(SecretProtector protector) =>
        new(_people, protector, Options.Create(_options), new CapturingLogger<WalletPins>(_log));

    private WalletAccessService AccessWith(InMemoryWalletStore wallets, WalletPins pins) =>
        new(
            _sessions,
            _holders,
            new InMemoryWalletCodeStore(),
            new SandboxWalletMailer(),
            new WalletService(wallets, _holders, Fixtures.Catalog, Options.Create(new WalletOptions()), _time),
            _people,
            pins,
            Options.Create(_options),
            _time,
            new CapturingLogger<WalletAccessService>(_log));

    /// <summary>Somebody new, signed up, who has chosen this PIN if there is one.</summary>
    private async Task<Guid> SignUpAsync(string address, string? pin = null)
    {
        var sent = await _access.SignUpAsync(address, Password, None);
        var walletId = Guid.Parse((await _access.EnterCodeAsync(sent.Ticket, CodeIn(sent), None)).Identity.Account);
        if (pin is not null)
        {
            await _access.ChoosePinAsync(walletId, Password, pin, None);
        }

        return walletId;
    }

    /// <summary>Notes what could cancel each wait for a lock, and does something before it.</summary>
    private sealed class WatchedLocks : IOrderLocks
    {
        private readonly InMemoryOrderLocks _inner = new();

        public ConcurrentBag<CancellationToken> Tokens { get; } = [];

        public Action BeforeEach { get; set; } = () => { };

        public Task<IAsyncDisposable> AcquireAsync(Guid orderId, CancellationToken cancellationToken)
        {
            BeforeEach();
            Tokens.Add(cancellationToken);
            return _inner.AcquireAsync(orderId, cancellationToken);
        }
    }
}
