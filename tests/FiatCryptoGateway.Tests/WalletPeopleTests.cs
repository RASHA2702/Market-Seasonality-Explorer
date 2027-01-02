using FiatCryptoGateway.Application;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Secrets;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Tests;

/// <summary>The people with a wallet: sending papers to the verification company, what staff decide, freezing, and what is saved of it.</summary>
public sealed class WalletPeopleTests
{
    private const string Why = "Saw both papers";
    private const string Passport = "TEST12341";
    private const string Visa = "VISA00030";
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly ManualTimeProvider _time = new(TestPeople.At);
    private readonly LogSink _log = new();
    private readonly CountingHolders _store = new(new InMemoryWalletHolderStore(new InMemoryWalletStore(new InMemoryLedgerStore())));
    private readonly InMemoryOrderLocks _locks = new();
    private readonly WatchedCompany _company;
    private readonly WalletPeople _people;

    public WalletPeopleTests()
    {
        _company = new WatchedCompany(new SandboxPersonVerifier(_time));
        _people = new WalletPeople(_store, _company, _locks, _time, new CapturingLogger<WalletPeople>(_log));
    }

    [Fact]
    public async Task WhatSomebodySends_GoesToTheCompany_AndWaitsForStaff()
    {
        var maya = await SignUpAsync("maya@example.com");

        var sent = await _people.SendPapersAsync(maya, " test 12341", "visa-00030", None);

        Assert.Equal([(Passport, Visa)], _company.Asked);
        var kept = await _people.GetAsync(maya, None);
        foreach (var holder in new[] { sent, kept })
        {
            Assert.Equal(
                (PersonCheckStatus.UnderReview, "XXXX2341", "XXXX0030", "Daniel Testperson", TestPeople.Today.AddDays(30), TestPeople.At),
                (holder.LatestPapers!.Status, holder.LatestPapers.Passport, holder.LatestPapers.Visa, holder.LatestPapers.Name, holder.LatestPapers.VisaUntil, holder.LatestPapers.SentAt));
            Assert.Equal([WalletHolderActionKind.SignedUp, WalletHolderActionKind.PapersSent], holder.History.Select(action => action.Kind));
            Assert.Equal(2, holder.Version);
        }

        Assert.NotEqual(Guid.Empty, kept.LatestPapers!.CheckId);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData("TEST12340", Visa, "PAPERS_NOT_FOUND")]
    [InlineData("TEST12345", Visa, "UNDER_AGE")]
    [InlineData(Passport, "VISA00099", "VISA_OVER")]
    public async Task PapersThatNobodyCanBeApprovedWith_AreRefusedAtOnce_AndNothingAboutThemIsKept(string passport, string visa, string code)
    {
        var maya = await SignUpAsync("maya@example.com");

        await AssertRefusedAsync(code, () => _people.SendPapersAsync(maya, passport, visa, None));

        var kept = await _people.GetAsync(maya, None);
        Assert.Empty(kept.Papers);
        Assert.Equal(new WalletHolderAction(2, WalletHolderActionKind.PapersNotAccepted, null, null, null, TestPeople.At), kept.History[^1]);
        Assert.Single(_company.Asked);
    }

    [Theory]
    [InlineData("Z1234567", Visa, "TEST_PEOPLE_ONLY", 1)]
    [InlineData(Passport, "V1234567", "TEST_PEOPLE_ONLY", 1)]
    [InlineData("TEST", Visa, "INVALID_PASSPORT_NUMBER", 0)]
    [InlineData(Passport, null, "INVALID_VISA_NUMBER", 0)]
    public async Task WhatIsNoTestPaper_LeavesNoTrace(string? passport, string? visa, string code, int asked)
    {
        var maya = await SignUpAsync("maya@example.com");

        await AssertRefusedAsync(code, () => _people.SendPapersAsync(maya, passport, visa, None));

        Assert.Equal(asked, _company.Asked.Count);
        Assert.Single((await _people.GetAsync(maya, None)).History);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task WhenTheCompanyDoesNotAnswer_NothingIsKept_AndItIsNoTry()
    {
        var maya = await SignUpAsync("maya@example.com");

        for (var time = 1; time <= 6; time++)
        {
            await AssertRefusedAsync("PAPERS_CHECK_UNAVAILABLE", () => _people.SendPapersAsync(maya, "TEST12349", Visa, None));
        }

        Assert.Single((await _people.GetAsync(maya, None)).History);
        Assert.Equal(6, _log.Lines.Count(line => line.StartsWith(
            $"Warning: The verification company could not check the papers sent for wallet {maya}; nothing was kept.", StringComparison.Ordinal)));
        Assert.DoesNotContain(_log.Lines, line => line.Contains("12349", StringComparison.Ordinal) || line.Contains("00030", StringComparison.Ordinal));

        _company.Fails = new TaskCanceledException("The company took too long."); // how an HTTP client says so
        await AssertRefusedAsync("PAPERS_CHECK_UNAVAILABLE", () => _people.SendPapersAsync(maya, Passport, Visa, None));

        using var gaveUp = new CancellationTokenSource();
        await gaveUp.CancelAsync();
        _company.Fails = new OperationCanceledException(gaveUp.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _people.SendPapersAsync(maya, Passport, Visa, gaveUp.Token));

        _company.Fails = null;
        Assert.NotNull((await _people.SendPapersAsync(maya, Passport, Visa, None)).LatestPapers);
    }

    [Fact]
    public async Task TheCompanyIsNotAsked_WhenTheAnswerWouldChangeNothing()
    {
        var maya = await SignUpAsync("maya@example.com");
        var sent = await _people.SendPapersAsync(maya, Passport, Visa, None);
        await AssertRefusedAsync("PAPERS_UNDER_REVIEW", () => _people.SendPapersAsync(maya, Passport, Visa, None));
        await _people.ApproveAsync(maya, sent.LatestPapers!.CheckId, "asha", Why, None);
        await AssertRefusedAsync("PAPERS_ALREADY_APPROVED", () => _people.SendPapersAsync(maya, Passport, Visa, None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _people.SendPapersAsync(Guid.NewGuid(), Passport, Visa, None));
        Assert.Single(_company.Asked);

        var ravi = await SignUpAsync("ravi@example.com");
        for (var time = 1; time <= WalletHolder.MaxPapersInADay; time++)
        {
            await AssertRefusedAsync("PAPERS_NOT_FOUND", () => _people.SendPapersAsync(ravi, "TEST12340", Visa, None));
        }

        await AssertRefusedAsync("TOO_MANY_PAPERS", () => _people.SendPapersAsync(ravi, Passport, Visa, None));
        Assert.Equal(1 + WalletHolder.MaxPapersInADay, _company.Asked.Count);
    }

    [Fact]
    public async Task WhileTheCompanyLooks_ItIsAskedNothingElseAboutThisPerson_AndNobodyWaitsForIt()
    {
        var maya = await SignUpAsync("maya@example.com");
        var ravi = await SignUpAsync("ravi@example.com");
        var answer = new TaskCompletionSource();
        _company.WhileAsked = () => answer.Task;
        var first = _people.SendPapersAsync(maya, "TEST12340", Visa, None);

        for (var time = 1; time <= 20; time++)
        {
            await AssertRefusedAsync("WALLET_BUSY", () => _people.SendPapersAsync(maya, Passport, Visa, None).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Single(_company.Asked);
        await _people.FreezeAsync(maya, None).WaitAsync(TimeSpan.FromSeconds(10));
        _company.WhileAsked = null;
        await _people.SendPapersAsync(ravi, "TEST12342", Visa, None);

        answer.SetResult();
        await AssertRefusedAsync("PAPERS_NOT_FOUND", () => first);
        Assert.Equal("XXXX2341", (await _people.SendPapersAsync(maya, Passport, Visa, None)).LatestPapers!.Passport);
        Assert.Equal(3, _company.Asked.Count);
    }

    [Fact]
    public async Task PapersSentTwiceAtOnce_ToTwoCopiesOfTheGateway_AreSentOnce()
    {
        var maya = await SignUpAsync("maya@example.com");
        var elsewhere = new WalletPeople(_store, _company, _locks, _time, new CapturingLogger<WalletPeople>(_log));
        var first = true;
        _company.WhileAsked = async () =>
        {
            if (first)
            {
                first = false;
                await elsewhere.SendPapersAsync(maya, "TEST12342", Visa, None);
            }
        };

        await AssertRefusedAsync("PAPERS_UNDER_REVIEW", () => _people.SendPapersAsync(maya, Passport, Visa, None));
        Assert.Equal("XXXX2342", Assert.Single((await _people.GetAsync(maya, None)).Papers).Passport);
    }

    [Fact]
    public async Task WhatStaffDecide_IsSaved()
    {
        var maya = await SignUpAsync("maya@example.com");
        var first = (await _people.SendPapersAsync(maya, Passport, Visa, None)).LatestPapers!.CheckId;
        await AssertRefusedAsync("REASON_REQUIRED", () => _people.RejectAsync(maya, first, "asha", null, None));
        await _people.RejectAsync(maya, first, "asha", "Not her passport", None);
        var second = (await _people.SendPapersAsync(maya, Passport, Visa, None)).LatestPapers!.CheckId;
        await _people.ApproveAsync(maya, second, "asha", Why, None);
        await _people.FreezeByStaffAsync(maya, "ravi", "Reported stolen", None);
        await _people.LiftFreezeByStaffAsync(maya, "ravi", "Found again", None);
        await _people.RevokeApprovalAsync(maya, second, "asha", "Learned more", None);

        var kept = await _people.GetAsync(maya, None);
        Assert.Equal([PersonCheckStatus.Rejected, PersonCheckStatus.Revoked], kept.Papers.Select(papers => papers.Status));
        Assert.Equal(
            [
                (WalletHolderActionKind.SignedUp, null, null, null),
                (WalletHolderActionKind.PapersSent, null, null, first),
                (WalletHolderActionKind.PapersRejected, "asha", "Not her passport", first),
                (WalletHolderActionKind.PapersSent, null, null, second),
                (WalletHolderActionKind.PapersApproved, "asha", Why, second),
                (WalletHolderActionKind.Frozen, "ravi", "Reported stolen", null),
                (WalletHolderActionKind.FreezeLifted, "ravi", "Found again", null),
                (WalletHolderActionKind.ApprovalRevoked, "asha", "Learned more", (Guid?)second),
            ],
            kept.History.Select(action => (action.Kind, action.Reviewer, action.Reason, action.CheckId)));
        Assert.Equal(1, kept.SignIn.SignOuts);

        var nobody = Guid.NewGuid();
        foreach (var act in new Func<Task>[]
                 {
                     () => _people.GetAsync(nobody, None), () => _people.ApproveAsync(nobody, first, "asha", Why, None), () => _people.RejectAsync(nobody, first, "asha", Why, None),
                     () => _people.RevokeApprovalAsync(nobody, first, "asha", Why, None), () => _people.FreezeAsync(nobody, None), () => _people.LiftFreezeAsync(nobody, None),
                     () => _people.FreezeByStaffAsync(nobody, "asha", Why, None), () => _people.LiftFreezeByStaffAsync(nobody, "asha", Why, None),
                 })
        {
            Assert.Equal("Nobody signed up for this wallet.", (await Assert.ThrowsAsync<ResourceNotFoundException>(act)).Message);
        }
    }

    [Fact]
    public async Task APerson_HasOneApprovedWallet()
    {
        var first = await SignUpAsync("maya@example.com");
        var second = await SignUpAsync("maya.again@example.com");
        var approved = (await _people.SendPapersAsync(first, Passport, Visa, None)).LatestPapers!.CheckId;
        await _people.ApproveAsync(first, approved, "asha", Why, None);
        var waiting = (await _people.SendPapersAsync(second, Passport, "VISA00077", None)).LatestPapers!.CheckId;

        var refusal = await AssertRefusedAsync("PERSON_HAS_WALLET", () => _people.ApproveAsync(second, waiting, "asha", Why, None));
        Assert.Contains(first.ToString(), refusal.Message, StringComparison.Ordinal);
        Assert.Equal((PersonCheckStatus.UnderReview, 2), ((await _people.GetAsync(second, None)).LatestPapers!.Status, (await _people.GetAsync(second, None)).History.Count));
        await _people.FreezeAsync(second, None); // other changes go through

        await _people.RevokeApprovalAsync(first, approved, "asha", "Moves to the other wallet", None);
        Assert.Equal(PersonCheckStatus.Approved, (await _people.ApproveAsync(second, waiting, "asha", Why, None)).LatestPapers!.Status);

        var ravi = await SignUpAsync("ravi@example.com");
        var his = (await _people.SendPapersAsync(ravi, "TEST12342", Visa, None)).LatestPapers!.CheckId;
        await _people.ApproveAsync(ravi, his, "asha", Why, None); // somebody else
    }

    [Fact]
    public async Task FreezingAgain_IsSaved_AndLiftingNothingIsNot()
    {
        var maya = await SignUpAsync("maya@example.com");

        await _people.LiftFreezeAsync(maya, None);
        Assert.Equal((0, 1), (_store.Saves, (await _people.GetAsync(maya, None)).Version));

        await _people.FreezeAsync(maya, None);
        await _people.FreezeAsync(maya, None);
        Assert.Equal((2, 2), (_store.Saves, (await _people.GetAsync(maya, None)).SignIn.SignOuts));

        await _people.LiftFreezeAsync(maya, None);
        await _people.LiftFreezeAsync(maya, None);
        Assert.Equal(3, _store.Saves);
        Assert.Null((await _people.GetAsync(maya, None)).FrozenByHolderAt);
    }

    [Fact]
    public async Task ChangesThatComeTogether_AreMadeOneAfterTheOther()
    {
        var maya = await SignUpAsync("maya@example.com");

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _people.FreezeAsync(maya, None))));

        Assert.Equal((20, 21), ((await _people.GetAsync(maya, None)).SignIn.SignOuts, (await _people.GetAsync(maya, None)).Version));
    }

    [Fact]
    public async Task TwoChangesAtOnce_ComeOneAfterTheOther_AndNeitherIsLost()
    {
        var maya = await SignUpAsync("maya@example.com");
        var letGo = new TaskCompletionSource();
        _store.BeforeSaving = letGo.Task;

        var hers = _people.FreezeAsync(maya, None);
        var theirs = _people.FreezeByStaffAsync(maya, "asha", Why, None);
        Assert.Equal(1, _store.Saves); // the second waits for the first
        letGo.SetResult();
        await Task.WhenAll(hers, theirs);

        var kept = await _people.GetAsync(maya, None);
        Assert.Equal((3, 2), (kept.Version, kept.SignIn.SignOuts));
        Assert.Equal([null, null, "asha"], kept.History.Select(action => action.Reviewer));
    }

    [Fact]
    public async Task Staff_SeeWhoWaitsLongest_AndWhoCameLast_AndFindWhoeverIsInFrontOfThem()
    {
        Assert.Empty((await _people.ListAsync(None)).Waiting);
        var wallets = new List<Guid>();
        for (var person = 1; person <= 52; person++)
        {
            wallets.Add(await SignUpAsync($"person{person}@example.com"));
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        await _people.SendPapersAsync(wallets[7], "TEST12346", Visa, None);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _people.SendPapersAsync(wallets[3], Passport, Visa, None);
        var approved = await _people.SendPapersAsync(wallets[5], "TEST12342", Visa, None);
        await _people.ApproveAsync(wallets[5], approved.LatestPapers!.CheckId, "asha", Why, None);
        await _people.FreezeAsync(wallets[3], None);

        var list = await _people.ListAsync(None);
        Assert.Equal([wallets[7], wallets[3]], list.Waiting.Select(person => person.WalletId));
        Assert.Equal(wallets.AsEnumerable().Reverse().Take(50), list.Latest.Select(person => person.WalletId));
        var fourth = await _people.GetAsync(wallets[3], None);
        Assert.Equal(
            new WalletHolderOverview(wallets[3], "person4@example.com", fourth.SignedUpAt, fourth.Standing, fourth.LatestPapers), list.Waiting[1]);
        Assert.NotNull(list.Waiting[1].Standing.FrozenByHolderAt);

        Assert.Equal(wallets[3], (await _people.GetByAddressAsync(" PERSON4@example.com ", None)).WalletId);
        Assert.Equal(
            "Nobody signs in to a wallet with this address.",
            (await Assert.ThrowsAsync<ResourceNotFoundException>(() => _people.GetByAddressAsync("nobody@example.com", None))).Message);
        await AssertRefusedAsync("INVALID_EMAIL", () => _people.GetByAddressAsync("nobody", None));
    }

    private static async Task<GatewayRuleException> AssertRefusedAsync(string code, Func<Task> attempt)
    {
        var refusal = await Assert.ThrowsAsync<GatewayRuleException>(attempt);
        Assert.Equal(code, refusal.Code);
        return refusal;
    }

    private Task<Guid> SignUpAsync(string address) => _store.SignUpAsync(address, _time.GetUtcNow());

    /// <summary>Remembers what the company was asked, and can make it fail or slow.</summary>
    private sealed class WatchedCompany(IPersonVerifier inner) : IPersonVerifier
    {
        public List<(string Passport, string Visa)> Asked { get; } = [];

        public Exception? Fails { get; set; }

        public Func<Task>? WhileAsked { get; set; }

        public async Task<PersonReport?> CheckAsync(PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken)
        {
            Asked.Add((passport.Value, visa.Value));
            if (WhileAsked is { } meanwhile)
            {
                await meanwhile();
            }

            return Fails is null ? await inner.CheckAsync(passport, visa, cancellationToken) : throw Fails;
        }
    }

    /// <summary>Counts what is saved.</summary>
    private sealed class CountingHolders(IWalletHolderStore inner) : IWalletHolderStore
    {
        public int Saves { get; private set; }

        /// <summary>What a save waits for before it happens.</summary>
        public Task BeforeSaving { get; set; } = Task.CompletedTask;

        public async Task<Guid?> SaveAsync(WalletHolder holder, CancellationToken cancellationToken)
        {
            Saves++;
            await BeforeSaving;
            return await inner.SaveAsync(holder, cancellationToken);
        }

        public Task<WalletHolder?> FindAsync(Guid walletId, CancellationToken cancellationToken) => inner.FindAsync(walletId, cancellationToken);

        public Task<WalletSignIn?> FindSignInAsync(Guid walletId, CancellationToken cancellationToken) => inner.FindSignInAsync(walletId, cancellationToken);

        public Task<WalletSignIn?> FindSignInAsync(string address, CancellationToken cancellationToken) => inner.FindSignInAsync(address, cancellationToken);

        public Task<WalletSignIn?> FindSignInByPhoneAsync(string secretSha256, CancellationToken cancellationToken) =>
            inner.FindSignInByPhoneAsync(secretSha256, cancellationToken);

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken) => inner.ListSecretsAsync(cancellationToken);

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken) =>
            inner.ReplaceSecretAsync(secret, text, cancellationToken);

        public Task<WalletStanding?> FindStandingAsync(Guid walletId, CancellationToken cancellationToken) =>
            inner.FindStandingAsync(walletId, cancellationToken);

        public Task<IReadOnlyList<WalletHolderOverview>> ListWaitingAsync(CancellationToken cancellationToken) => inner.ListWaitingAsync(cancellationToken);

        public Task<IReadOnlyList<WalletHolderOverview>> ListLatestAsync(int limit, CancellationToken cancellationToken) =>
            inner.ListLatestAsync(limit, cancellationToken);

        public Task<bool> AddAsync(
            WalletHolder holder, PersonalWallet wallet, IReadOnlyList<WalletBalance> balances, CancellationToken cancellationToken) =>
            inner.AddAsync(holder, wallet, balances, cancellationToken);
    }
}
