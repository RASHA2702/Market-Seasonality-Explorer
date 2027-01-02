using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.DependencyInjection;
using static FiatCryptoGateway.Api.Tests.WalletFlows;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A passport and a visa over HTTP: what the person sends and is told, what staff see and decide, and who can freeze a wallet.</summary>
public sealed class WalletPeopleApiTests(GatewayOfWallets gateway) : IClassFixture<GatewayOfWallets>
{
    private const string Freeze = "/v1/wallet/freeze";
    private const string Unfreeze = "/v1/wallet/unfreeze";
    private const string EmergencyFreeze = "/v1/wallet/emergency-freeze";
    private const string People = "/v1/review/wallets/people";

    private DateTimeOffset Now => gateway.Time.GetUtcNow();

    [Fact]
    public async Task MoneyMoves_OnceStaffHaveApprovedThePassportAndTheVisa()
    {
        var email = NewEmail();
        var signedIn = await gateway.Host.SignUpForAWalletAsync(email);
        using var app = gateway.Host.ClientWith(signedIn.Token);
        var nothingSent = new WalletPersonResponse(email, "NoPapers", null, null, null, null, null, null, null, Pin: "NotChosen");
        Assert.Equal(nothingSent, signedIn.Wallet.Person);
        await AssertNoMoneyMovesAsync(app, "PAPERS_NOT_APPROVED");

        using var sending = await app.PostAsJsonAsync(At(Papers), new { passportNumber = "test 90001", visaNumber = "VISA-00030" });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (sending.StatusCode, sending.Headers.CacheControl!.ToString()));
        var waiting = nothingSent with { Status = "UnderReview", Passport = "XXXX0001", Visa = "XXXX0030", PapersSentAt = Now };
        Assert.Equal(waiting, await sending.Content.ReadFromJsonAsync<WalletPersonResponse>());
        Assert.Equal(waiting, (await WalletAsync(app)).Person);
        await AssertNoMoneyMovesAsync(app, "PAPERS_NOT_APPROVED");

        await gateway.Host.DecideAsync(signedIn.Wallet.WalletId, "approve");
        Assert.Equal(
            waiting with { Status = "Approved", Name = "Tomas Testperson", VisaUntil = DaysInIndia.Of(Now).AddDays(30) },
            (await WalletAsync(app)).Person);
        await AssertMoneyMovesAsync(app);
    }

    [Fact]
    public async Task WhatThePersonIsTold_IsNamedAsTheAppExpectsIt()
    {
        var signedIn = await gateway.Host.SignUpAndBeApprovedAsync(NewEmail());
        using var app = gateway.Host.ClientWith(signedIn.Token);

        var person = (await app.GetFromJsonAsync<JsonElement>(At(Wallet))).GetProperty("person");

        Assert.Equal(
            ["email", "status", "passport", "visa", "papersSentAt", "name", "visaUntil", "frozenByYouAt", "frozenByUsAt", "pin"],
            person.EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            (JsonValueKind.String, DaysInIndia.Of(Now).AddDays(30).ToString("yyyy-MM-dd", null)),
            (person.GetProperty("visaUntil").ValueKind, person.GetProperty("visaUntil").GetString()));
    }

    [Fact]
    public async Task WhenTheVisaIsOver_NoMoneyMoves_UntilNewerPapersAreApproved()
    {
        var email = NewEmail();
        var passport = NewPassport();
        var walletId = (await gateway.Host.SignUpAndBeApprovedAsync(email, passport, "VISA00000")).Wallet.WalletId;
        gateway.Time.Advance(TimeSpan.FromDays(1));
        using var app = gateway.Host.ClientWith((await gateway.Host.SignInToTheWalletAsync(email)).Token);
        var person = (await WalletAsync(app)).Person!;
        Assert.Equal(("VisaOver", DaysInIndia.Of(Now).AddDays(-1)), (person.Status, person.VisaUntil));
        await AssertNoMoneyMovesAsync(app, "VISA_OVER");

        Assert.Equal("UnderReview", (await SendPapersAsync(app, passport, "VISA00010")).Status);
        await AssertNoMoneyMovesAsync(app, "PAPERS_NOT_APPROVED");
        var seen = await gateway.Host.DecideAsync(walletId, "approve");

        Assert.Equal(["Replaced", "Approved"], seen.Papers.Select(papers => papers.Status));
        await AssertMoneyMovesAsync(app);
    }

    [Fact]
    public async Task ThePersonIsNeverTold_WhatWasFound_WhoseThePassportIs_OrWhyStaffDecidedAsTheyDid()
    {
        var signedIn = await gateway.Host.SignUpForAWalletAsync(NewEmail());
        using var app = gateway.Host.ClientWith(signedIn.Token);

        await SendPapersAsync(app, NewPassport('6'));
        await AssertToldAsync("UnderReview");
        await gateway.Host.DecideAsync(signedIn.Wallet.WalletId, "reject", "The photo shows somebody else.");
        await AssertToldAsync("NotAccepted");
        await SendPapersAsync(app, NewPassport('6'));
        await gateway.Host.DecideAsync(signedIn.Wallet.WalletId, "approve");
        await gateway.Host.DecideAsync(signedIn.Wallet.WalletId, "revoke", "The photo shows somebody else after all.");
        await AssertToldAsync("NotAccepted");
        await AssertNoMoneyMovesAsync(app, "PAPERS_NOT_APPROVED");

        async Task AssertToldAsync(string status)
        {
            var told = await app.GetStringAsync(At(Wallet));
            Assert.Contains($"\"status\":\"{status}\"", told, StringComparison.Ordinal);
            foreach (var secret in new[] { "Testperson", "PublicOffice", "photo", "reviewer", "sandbox-verification-company" })
            {
                Assert.DoesNotContain(secret, told, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory]
    [InlineData("""{ "passportNumber": "TEST1", "visaNumber": "VISA00030" }""", "INVALID_PASSPORT_NUMBER")]
    [InlineData("""{ "visaNumber": "VISA00030" }""", "INVALID_PASSPORT_NUMBER")]
    [InlineData("""{ "passportNumber": "TEST80001" }""", "INVALID_VISA_NUMBER")]
    [InlineData("""{ "passportNumber": "K8000001", "visaNumber": "VISA00030" }""", "TEST_PEOPLE_ONLY")]
    [InlineData("""{ "passportNumber": "TEST80000", "visaNumber": "VISA00030" }""", "PAPERS_NOT_FOUND")]
    [InlineData("""{ "passportNumber": "TEST80005", "visaNumber": "VISA00030" }""", "UNDER_AGE")]
    [InlineData("""{ "passportNumber": "TEST80001", "visaNumber": "VISA00099" }""", "VISA_OVER")]
    [InlineData("""{ "passportNumber": "TEST80001", "visaNumber": "VISA00030", "name": "Maya" }""", "INVALID_REQUEST")]
    [InlineData("""{ "passportNumber": 80001, "visaNumber": "VISA00030" }""", "INVALID_REQUEST")]
    [InlineData("", "INVALID_REQUEST")]
    public async Task PapersThatCannotBeTaken_AreRefusedWithoutRepeatingTheirNumbers(string body, string code)
    {
        using var app = gateway.Host.ClientWith((await gateway.Host.SignUpForAWalletAsync(NewEmail())).Token);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await app.PostAsync(At(Papers), content);

        Assert.Equal(
            (HttpStatusCode.UnprocessableEntity, "no-store", code),
            (response.StatusCode, response.Headers.CacheControl!.ToString(), await DisputeFlows.CodeAsync(response)));
        Assert.DoesNotContain("8000", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("NoPapers", (await WalletAsync(app)).Person.Status);
    }

    [Fact]
    public async Task WhenTheVerificationCompanyDoesNotAnswer_TheAppMayAskAgainSoon()
    {
        using var app = gateway.Host.ClientWith((await gateway.Host.SignUpForAWalletAsync(NewEmail())).Token);

        using var response = await app.PostAsJsonAsync(At(Papers), new { passportNumber = NewPassport('9'), visaNumber = "VISA00030" });

        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "30", "PAPERS_CHECK_UNAVAILABLE"),
            (response.StatusCode, response.Headers.GetValues("Retry-After").Single(), await DisputeFlows.CodeAsync(response)));
    }

    /// <summary>Or a hundred requests at the same moment would be a hundred questions, whatever the limit for a day.</summary>
    [Fact]
    public async Task WhileTheVerificationCompanyLooks_ItIsNotAskedAgainAboutTheSamePerson()
    {
        var company = new SlowCompany();
        using var host = gateway.With(services: services => services.AddSingleton<IPersonVerifier>(company));
        using var app = host.ClientWith((await host.SignUpForAWalletAsync(NewEmail())).Token);
        var papers = new { passportNumber = NewPassport(), visaNumber = "VISA00030" };
        var first = app.PostAsJsonAsync(At(Papers), papers);
        await company.WasAskedAsync();

        using var second = await app.PostAsJsonAsync(At(Papers), papers);
        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "1", "WALLET_BUSY"),
            (second.StatusCode, second.Headers.GetValues("Retry-After").Single(), await DisputeFlows.CodeAsync(second)));

        company.Answer();
        using var answered = await first;
        Assert.Equal("PAPERS_NOT_FOUND", await DisputeFlows.CodeAsync(answered));
        Assert.Equal(1, company.Asked);
    }

    [Fact]
    public async Task APersonFreezesTheirWallet_WhichSignsEverybodyOut_AndLiftsItAfterSigningInAgain()
    {
        var email = NewEmail();
        using var phone = gateway.Host.ClientWith((await gateway.Host.SignUpAndBeApprovedAsync(email)).Token);
        using var laptop = gateway.Host.ClientWith((await gateway.Host.SignInToTheWalletAsync(email)).Token);
        await AssertMoneyMovesAsync(phone);

        using var freezing = await laptop.PostAsync(At(Freeze), content: null);
        Assert.Equal((HttpStatusCode.NoContent, "no-store"), (freezing.StatusCode, freezing.Headers.CacheControl!.ToString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync(At(Wallet))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await laptop.GetAsync(At(Wallet))).StatusCode);

        var again = await gateway.Host.SignInToTheWalletAsync(email);
        using var app = gateway.Host.ClientWith(again.Token);
        Assert.Equal(("Approved", Now, null), (again.Wallet.Person.Status, again.Wallet.Person.FrozenByYouAt, again.Wallet.Person.FrozenByUsAt));
        Assert.Equal([new AmountResponse("INR", "490.00")], again.Wallet.Balances); // the money stays
        await AssertNoMoneyMovesAsync(app, "WALLET_FROZEN");

        using var lifting = await app.PostAsync(At(Unfreeze), content: null);
        Assert.Equal((HttpStatusCode.OK, "no-store"), (lifting.StatusCode, lifting.Headers.CacheControl!.ToString()));
        Assert.Equal(again.Wallet.Person with { FrozenByYouAt = null }, await lifting.Content.ReadFromJsonAsync<WalletPersonResponse>());
        await AssertMoneyMovesAsync(app);
    }

    [Fact]
    public async Task SomebodyWhosePhoneIsGone_FreezesTheWalletFromAnywhere_WithTheAddressAndThePassword()
    {
        var email = NewEmail();
        using var phone = gateway.Host.ClientWith((await gateway.Host.SignUpAndBeApprovedAsync(email)).Token);
        using var browser = gateway.Host.CreateClient();

        using var signIn = await browser.PostAsJsonAsync(At(SignIn), new { email, password = "not the password at all" });
        using var wrongPassword = await browser.PostAsJsonAsync(At(EmergencyFreeze), new { email, password = "not the password at all" });
        using var unknownAddress = await browser.PostAsJsonAsync(At(EmergencyFreeze), new { email = NewEmail(), password = Password });
        var said = await signIn.Content.ReadAsStringAsync();
        foreach (var refused in new[] { wrongPassword, unknownAddress })
        {
            Assert.Equal((HttpStatusCode.Unauthorized, said), (refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        }

        Assert.Null((await WalletAsync(phone)).Person.FrozenByYouAt);

        using var freezing = await browser.PostAsJsonAsync(At(EmergencyFreeze), new { email, password = Password });
        Assert.Equal((HttpStatusCode.NoContent, "no-store"), (freezing.StatusCode, freezing.Headers.CacheControl!.ToString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync(At(Wallet))).StatusCode);
        Assert.Equal(Now, (await gateway.Host.SignInToTheWalletAsync(email)).Wallet.Person.FrozenByYouAt);
    }

    [Fact]
    public async Task WhatStaffFroze_OnlyStaffRelease_AndWhatThePersonFroze_OnlyThePerson()
    {
        var email = NewEmail();
        var signedIn = await gateway.Host.SignUpAndBeApprovedAsync(email);
        var person = Person(signedIn.Wallet.WalletId);
        using var phone = gateway.Host.ClientWith(signedIn.Token);
        using var staff = await gateway.Host.SignInReviewerAsync();

        var frozen = await DoAsync(staff, $"{person}/freeze", "The hotel says the phone was stolen.");
        Assert.Equal((Now, null), (frozen.FrozenByStaffAt, frozen.FrozenByPersonAt));
        var listed = (await PeopleAsync(staff)).Latest.Single(one => one.WalletId == signedIn.Wallet.WalletId);
        Assert.Equal((Now, null), (listed.FrozenByStaffAt, listed.FrozenByPersonAt));
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync(At(Wallet))).StatusCode);
        var again = await gateway.Host.SignInToTheWalletAsync(email);
        using var app = gateway.Host.ClientWith(again.Token);
        Assert.Equal((Now, null), (again.Wallet.Person.FrozenByUsAt, again.Wallet.Person.FrozenByYouAt));
        using var trying = await app.PostAsync(At(Unfreeze), content: null);
        Assert.Equal(Now, (await trying.Content.ReadFromJsonAsync<WalletPersonResponse>())!.FrozenByUsAt);
        await AssertNoMoneyMovesAsync(app, "WALLET_FROZEN");

        await app.PostAsync(At(Freeze), content: null);
        var released = await DoAsync(staff, $"{person}/unfreeze", "The phone was found.");
        Assert.Equal((null, Now), (released.FrozenByStaffAt, released.FrozenByPersonAt));
        await AssertRefusedAsync(staff, $"{person}/unfreeze", "The phone was found.", "WALLET_NOT_FROZEN");

        using var home = gateway.Host.ClientWith((await gateway.Host.SignInToTheWalletAsync(email)).Token);
        await AssertNoMoneyMovesAsync(home, "WALLET_FROZEN");
        await home.PostAsync(At(Unfreeze), content: null);
        await AssertMoneyMovesAsync(home);
    }

    [Fact]
    public async Task StaffSeeWhoIsWaiting_FindThePersonInFrontOfThem_AndDecide()
    {
        using var host = gateway.With();
        using var staff = await host.SignInReviewerAsync();
        Assert.Equivalent(new WalletPeopleResponse([], []), await PeopleAsync(staff), strict: true);
        var (first, second) = (NewEmail(), NewEmail());
        var signedIn = await host.SignUpForAWalletAsync(first);
        var walletId = signedIn.Wallet.WalletId;
        var signedUpAt = Now;
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        await host.SignUpForAWalletAsync(second);
        using var app = host.ClientWith(signedIn.Token);
        await SendPapersAsync(app, "TEST40006");

        var people = await PeopleAsync(staff);
        var papers = people.Waiting.Single().Papers!;
        Assert.StartsWith("chk_", papers.Reference, StringComparison.Ordinal);
        Assert.Equivalent(
            new ReviewWalletPapersResponse(
                papers.CheckId, "UnderReview", "XXXX0006", "XXXX0030", "Sofia Testperson", "UTO", DaysInIndia.Of(Now).AddDays(30), VisaIsOver: false,
                ["HoldsPublicOffice"], CanBeApproved: true, "sandbox-verification-company", papers.Reference, Now, Now),
            papers,
            strict: true);
        var waiting = new WalletPersonSummaryResponse(walletId, first, signedUpAt, "UnderReview", null, null, papers);
        Assert.Equivalent(waiting, people.Waiting.Single(), strict: true);
        Assert.Equal([(second, "NoPapers", true), (first, "UnderReview", false)], people.Latest.Select(one => (one.Email, one.PersonSees, one.Papers is null)));

        using var finding = await staff.PostAsJsonAsync(At($"{People}/find"), new { email = first.ToUpperInvariant() });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (finding.StatusCode, finding.Headers.CacheControl!.ToString()));
        var found = (await finding.Content.ReadFromJsonAsync<ReviewWalletPersonResponse>())!;
        Assert.Equivalent(
            new ReviewWalletPersonResponse(
                walletId, first, signedUpAt, "UnderReview", null, null, PinChosenAt: null, PinBlockedAt: null, RememberedPhones: 0,
                [new AmountResponse("INR", "0.00")], CardMoney: [], [papers],
                [
                    new WalletPersonActionResponse(1, "SignedUp", null, null, null, signedUpAt),
                    new WalletPersonActionResponse(2, "PapersSent", null, null, papers.CheckId, Now),
                ]),
            found,
            strict: true);
        Assert.Equivalent(found, await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(walletId))), strict: true);

        var decisions = $"{Person(walletId)}/papers/{papers.CheckId}";
        await AssertRefusedAsync(staff, $"{decisions}/approve", " ", "REASON_REQUIRED");
        await AssertRefusedAsync(staff, $"{decisions}/revoke", "Seen.", "PAPERS_NOT_APPROVED");
        await AssertRefusedAsync(staff, $"{Person(walletId)}/papers/{Guid.NewGuid()}/approve", "Seen.", "PAPERS_NOT_UNDER_REVIEW");
        gateway.Time.Advance(TimeSpan.FromMinutes(1));
        var approved = await DoAsync(staff, $"{decisions}/approve", "Seen at the counter.");
        Assert.Equal(("Approved", "Approved", false), (approved.PersonSees, approved.Papers.Single().Status, approved.Papers.Single().CanBeApproved));
        Assert.Equal((papers.SentAt, Now), (approved.Papers.Single().SentAt, approved.Papers.Single().Since));
        Assert.Equal(new WalletPersonActionResponse(3, "PapersApproved", TestReviewer.Username, "Seen at the counter.", papers.CheckId, Now), approved.History[^1]);
        Assert.Empty((await PeopleAsync(staff)).Waiting);

        await AddByCardAsync(app, "750.00");
        var revoked = await DoAsync(staff, $"{decisions}/revoke", "It was reported as copied.");
        Assert.Equal(("NotAccepted", "Revoked", new AmountResponse("INR", "750.00")), (revoked.PersonSees, revoked.Papers.Single().Status, revoked.Balances.Single()));
        Assert.Equal("ApprovalRevoked", revoked.History[^1].Action);
        await AssertRefusedAsync(staff, $"{decisions}/reject", "Seen.", "PAPERS_NOT_UNDER_REVIEW");
        await SendPapersAsync(app, "TEST40006");
        Assert.Equal("Rejected", (await host.DecideAsync(walletId, "reject")).Papers[^1].Status);
    }

    [Fact]
    public async Task NobodyIsApprovedTwice_NorWhenTheyMayNotBeAtAll()
    {
        var passport = NewPassport();
        var first = await gateway.Host.SignUpAndBeApprovedAsync(NewEmail(), passport);
        using var staff = await gateway.Host.SignInReviewerAsync();

        var second = await WaitingAsync(passport);
        using var twice = await staff.PostAsJsonAsync(At($"{Person(second.WalletId)}/papers/{second.CheckId}/approve"), new { reason = "Seen." });
        var error = (await twice.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PERSON_HAS_WALLET"), (twice.StatusCode, error.Code));
        Assert.Contains(first.Wallet.WalletId.ToString(), error.Message, StringComparison.Ordinal);

        var listed = await WaitingAsync(NewPassport('8'));
        await AssertRefusedAsync(staff, $"{Person(listed.WalletId)}/papers/{listed.CheckId}/approve", "Seen.", "PERSON_BLOCKED");
        Assert.False((await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(listed.WalletId))))!.Papers.Single().CanBeApproved);

        async Task<(Guid WalletId, Guid CheckId)> WaitingAsync(string number)
        {
            var signedIn = await gateway.Host.SignUpForAWalletAsync(NewEmail());
            using var app = gateway.Host.ClientWith(signedIn.Token);
            await SendPapersAsync(app, number);
            var seen = (await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(signedIn.Wallet.WalletId))))!;
            return (seen.WalletId, seen.Papers.Single().CheckId);
        }
    }

    [Fact]
    public async Task PapersWhoseVisaEndedWhileTheyWaited_CanOnlyBeRefused()
    {
        var signedIn = await gateway.Host.SignUpForAWalletAsync(NewEmail());
        using (var app = gateway.Host.ClientWith(signedIn.Token))
        {
            await SendPapersAsync(app, NewPassport(), "VISA00000");
        }

        gateway.Time.Advance(TimeSpan.FromDays(1));
        using var staff = await gateway.Host.SignInReviewerAsync();
        var papers = (await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(signedIn.Wallet.WalletId))))!.Papers.Single();

        Assert.Equal(("UnderReview", true, false), (papers.Status, papers.VisaIsOver, papers.CanBeApproved));
        await AssertRefusedAsync(staff, $"{Person(signedIn.Wallet.WalletId)}/papers/{papers.CheckId}/approve", "Seen.", "VISA_OVER");
    }

    [Fact]
    public async Task StaffAreTold_WhenThereIsNoSuchPerson()
    {
        using var staff = await gateway.Host.SignInReviewerAsync();
        using var unknownWallet = await staff.GetAsync(At(Person(Guid.NewGuid())));
        using var unknownAddress = await staff.PostAsJsonAsync(At($"{People}/find"), new { email = NewEmail() });
        using var noAddress = await staff.PostAsJsonAsync(At($"{People}/find"), new { email = "maya" });
        using var more = await staff.PostAsJsonAsync(At($"{People}/find"), new { email = NewEmail(), name = "Maya" });
        using var decision = await staff.PostAsJsonAsync(At($"{Person(Guid.NewGuid())}/freeze"), new { reason = "Seen." });

        Assert.Equal(
            [HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity, HttpStatusCode.NotFound],
            new[] { unknownWallet.StatusCode, unknownAddress.StatusCode, noAddress.StatusCode, more.StatusCode, decision.StatusCode });
        Assert.Equal(("INVALID_EMAIL", "INVALID_REQUEST"), (await DisputeFlows.CodeAsync(noAddress), await DisputeFlows.CodeAsync(more)));
    }

    [Fact]
    public async Task OnlyWhoeverIsSignedInToAWallet_SendsPapersOrFreezesIt()
    {
        using var staff = await gateway.Host.SignInReviewerAsync();
        using var merchant = gateway.Host.ClientWith(GatewayApiFactory.ClientAKey);
        using var nobody = gateway.Host.CreateClient();

        foreach (var path in new[] { Papers, Freeze, Unfreeze })
        {
            foreach (var (who, status) in new[] { (staff, HttpStatusCode.Forbidden), (merchant, HttpStatusCode.Forbidden), (nobody, HttpStatusCode.Unauthorized) })
            {
                using var response = await who.PostAsJsonAsync(At(path), new { passportNumber = NewPassport(), visaNumber = "VISA00030" });
                Assert.True(status == response.StatusCode, $"{path} answers {response.StatusCode} instead of {status}.");
            }
        }
    }

    [Fact]
    public async Task OnlyStaffSeeAndDecideAboutPeople()
    {
        var walletId = (await gateway.Host.SignUpAndBeApprovedAsync(NewEmail())).Wallet.WalletId;
        using var person = gateway.Host.ClientWith((await gateway.Host.SignUpForAWalletAsync(NewEmail())).Token);
        using var merchant = gateway.Host.ClientWith(GatewayApiFactory.ClientAKey);
        using var nobody = gateway.Host.CreateClient();
        var papers = $"{Person(walletId)}/papers/{Guid.NewGuid()}";

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, People), (HttpMethod.Get, Person(walletId)), (HttpMethod.Post, $"{People}/find"),
            (HttpMethod.Post, $"{papers}/approve"), (HttpMethod.Post, $"{papers}/reject"), (HttpMethod.Post, $"{papers}/revoke"),
            (HttpMethod.Post, $"{Person(walletId)}/freeze"), (HttpMethod.Post, $"{Person(walletId)}/unfreeze"),
        })
        {
            foreach (var (who, status) in new[] { (person, HttpStatusCode.Forbidden), (merchant, HttpStatusCode.Forbidden), (nobody, HttpStatusCode.Unauthorized) })
            {
                using var request = new HttpRequestMessage(method, At(path));
                request.Content = method == HttpMethod.Post ? JsonContent.Create(new { reason = "Seen." }) : null;
                using var response = await who.SendAsync(request);
                Assert.True(status == response.StatusCode, $"{method} {path} answers {response.StatusCode} instead of {status}.");
            }
        }
    }

    private static async Task<WalletResponse> WalletAsync(HttpClient app) => (await app.GetFromJsonAsync<WalletResponse>(At(Wallet)))!;

    private static async Task<WalletPeopleResponse> PeopleAsync(HttpClient staff)
    {
        using var response = await staff.GetAsync(At(People));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (response.StatusCode, response.Headers.CacheControl!.ToString()));
        return (await response.Content.ReadFromJsonAsync<WalletPeopleResponse>())!;
    }

    private static async Task<ReviewWalletPersonResponse> DoAsync(HttpClient staff, string path, string reason)
    {
        using var response = await staff.PostAsJsonAsync(At(path), new { reason });
        Assert.Equal((HttpStatusCode.OK, "no-store"), (response.StatusCode, response.Headers.CacheControl!.ToString()));
        return (await response.Content.ReadFromJsonAsync<ReviewWalletPersonResponse>())!;
    }

    private static async Task AssertRefusedAsync(HttpClient staff, string path, string reason, string code)
    {
        using var response = await staff.PostAsJsonAsync(At(path), new { reason });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await DisputeFlows.CodeAsync(response)));
    }

    /// <summary>Adds 500 with a card and pays 10 of it.</summary>
    private static async Task AssertMoneyMovesAsync(HttpClient app)
    {
        await AddByCardAsync(app, "500.00");
        using var paying = await MoveMoneyAsync(app, Pay, new { shop = "Asha's Tea", amount = "10.00" });
        Assert.Equal(HttpStatusCode.Created, paying.StatusCode);
    }

    /// <summary>Nobody is told what adding money costs, which is where that begins, and no shop is paid.</summary>
    private static async Task AssertNoMoneyMovesAsync(HttpClient app, string code)
    {
        using var adding = await app.PostAsJsonAsync(At(TopUps), new { amount = "500.00", currency = "GBP" });
        using var paying = await MoveMoneyAsync(app, Pay, new { shop = "Asha's Tea", amount = "10.00" });
        foreach (var refused in new[] { adding, paying })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
        }
    }
}
