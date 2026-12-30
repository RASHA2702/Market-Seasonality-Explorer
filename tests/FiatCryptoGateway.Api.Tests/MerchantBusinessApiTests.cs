using System.Net;
using System.Net.Http.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>A merchant that has signed in sends its business, and a reviewer decides where that is not clear, over HTTP.</summary>
public sealed class MerchantBusinessApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Account = "/v1/account";
    private const string Business = "/v1/account/business";
    private const string Why = "Spoke to the owner.";
    private const string OtherName = "Unrelated Test Traders"; // what the business with a different name is registered under

    [Fact]
    public async Task ACleanBusiness_IsVerifiedAtOnce_AndShownMasked()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        Assert.Null((await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business);
        var now = factory.Time.GetUtcNow();

        using var sending = await SendAsync(merchant, "testbiz-0001");

        Assert.Equal((HttpStatusCode.Created, "no-store"), (sending.StatusCode, sending.Headers.CacheControl!.ToString()));
        var sent = (await sending.Content.ReadFromJsonAsync<MerchantBusinessResponse>())!;
        Assert.Equal(new MerchantBusinessResponse("XXXX0001", "Verified", now, now), sent);
        Assert.Equal(sent, (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business);
        Assert.DoesNotContain("testbiz", await merchant.GetStringAsync(Account), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("BUSINESS_ALREADY_VERIFIED", await RefusalAsync(merchant, SandboxBusinesses.Clean));
    }

    [Fact]
    public async Task ABusinessThatIsNotClear_WaitsForAReviewer_WhoSeesWhatWasFound_AndTheMerchantDoesNot()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var reviewer = await factory.SignInReviewerAsync();
        Assert.Null((await ReviewAsync(reviewer, kept)).Business);
        Assert.Null(await ListedAsync(reviewer, kept));
        var sentAt = factory.Time.GetUtcNow();

        Assert.Equal("UnderReview", await StatusAsync(merchant, SandboxBusinesses.OwnerInPublicOffice));

        var waiting = (await ReviewAsync(reviewer, kept)).Business!;
        Assert.Equal(["OwnerInPublicOffice"], waiting.Findings);
        Assert.Matches("^chk_[0-9a-f]{32}$", waiting.Reference);
        Assert.Equal(
            new ReviewMerchantBusinessResponse(
                waiting.CheckId, "UnderReview", "UnderReview", "XXXX0004", KeptMerchant.Name, "Matched", waiting.Findings, CanBeApproved: true,
                SandboxBusinesses.Provider, waiting.Reference, sentAt, sentAt),
            waiting);
        Assert.Equal("UnderReview", await ListedAsync(reviewer, kept));
        Assert.Equal("BUSINESS_UNDER_REVIEW", await RefusalAsync(merchant, SandboxBusinesses.Clean));

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        var approved = await DecideAsync(reviewer, kept, waiting.CheckId, "approve", Why);

        Assert.Equal((waiting with { Status = "Approved", MerchantSees = "Verified", Since = sentAt.AddMinutes(1), Findings = [] }), approved.Business! with { Findings = [] });
        Assert.Equal("Approved", await ListedAsync(reviewer, kept));
        Assert.Equal(
            ("BusinessApproved", TestReviewer.Username, Why, "XXXX0004, registered as Globex Tea"),
            (approved.History[^1].Action, approved.History[^1].Actor, approved.History[^1].Reason, approved.History[^1].Detail));
        Assert.Equal(
            new MerchantBusinessResponse("XXXX0004", "Verified", sentAt, sentAt.AddMinutes(1)), (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business);
        await AssertTheMerchantIsNotToldAsync(merchant, "PublicOffice", "Matched", waiting.Reference, waiting.CheckId.ToString(), Why, TestReviewer.Username);
    }

    [Fact]
    public async Task ARejectedBusiness_IsNotAccepted_AndTheMerchantSendsAnother_WhoseApprovalCanBeTakenBack()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var reviewer = await factory.SignInReviewerAsync();
        await StatusAsync(merchant, SandboxBusinesses.DifferentName);
        var first = (await ReviewAsync(reviewer, kept)).Business!;
        Assert.Equal((OtherName, "Different"), (first.RegisteredName, first.NameMatch));

        var rejected = await DecideAsync(reviewer, kept, first.CheckId, "reject", "Another company's.");

        Assert.Equal(("Rejected", "NotAccepted"), (rejected.Business!.Status, rejected.Business.MerchantSees));
        Assert.Equal("NotAccepted", (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business!.Status);
        await AssertTheMerchantIsNotToldAsync(merchant, OtherName, "Different", "Another company's.");

        Assert.Equal("Verified", await StatusAsync(merchant, SandboxBusinesses.Clean));
        var second = (await ReviewAsync(reviewer, kept)).Business!;
        Assert.Equal("BUSINESS_NOT_VERIFIED", await RefusedDecisionAsync(reviewer, kept, first.CheckId, "revoke")); // the one it sent before
        var revoked = await DecideAsync(reviewer, kept, second.CheckId, "revoke", "The owner sold it.");

        Assert.Equal(("Revoked", "NotAccepted"), (revoked.Business!.Status, revoked.Business.MerchantSees));
        Assert.Equal("Revoked", await ListedAsync(reviewer, kept));
        Assert.Equal("NotAccepted", (await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business!.Status);
        Assert.Equal(
            [
                ("BusinessSent", kept.Id, null), ("BusinessRejected", TestReviewer.Username, "Another company's."),
                ("BusinessSent", kept.Id, null), ("BusinessApprovalRevoked", TestReviewer.Username, "The owner sold it."),
            ],
            revoked.History.TakeLast(4).Select(action => (action.Action, action.Actor, action.Reason)));
    }

    [Fact]
    public async Task ADecision_NeedsAReason_AndABusinessThatWaits()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var reviewer = await factory.SignInReviewerAsync();
        foreach (var decision in new[] { "approve", "reject" })
        {
            Assert.Equal("BUSINESS_NOT_UNDER_REVIEW", await RefusedDecisionAsync(reviewer, kept, Guid.NewGuid(), decision)); // nothing was sent
        }

        await StatusAsync(merchant, SandboxBusinesses.OnSanctionsList);
        var waiting = (await ReviewAsync(reviewer, kept)).Business!;
        Assert.False(waiting.CanBeApproved);
        Assert.Equal("BUSINESS_BLOCKED", await RefusedDecisionAsync(reviewer, kept, waiting.CheckId, "approve"));
        Assert.Equal("BUSINESS_NOT_VERIFIED", await RefusedDecisionAsync(reviewer, kept, waiting.CheckId, "revoke"));
        await AssertNeedsAReasonAsync(waiting.CheckId, "reject", stays: "UnderReview");

        await DecideAsync(reviewer, kept, waiting.CheckId, "reject", Why);
        await StatusAsync(merchant, SandboxBusinesses.OwnerInPublicOffice);
        var another = (await ReviewAsync(reviewer, kept)).Business!.CheckId;
        await AssertNeedsAReasonAsync(another, "approve", stays: "UnderReview");
        await DecideAsync(reviewer, kept, another, "approve", Why);
        await AssertNeedsAReasonAsync(another, "revoke", stays: "Approved");

        async Task AssertNeedsAReasonAsync(Guid checkId, string decision, string stays)
        {
            foreach (var reason in new[] { null, " " })
            {
                Assert.Equal((decision, "REASON_REQUIRED"), (decision, await RefusedDecisionAsync(reviewer, kept, checkId, decision, reason)));
            }

            Assert.Equal(stays, (await ReviewAsync(reviewer, kept)).Business!.Status);
        }
    }

    [Fact]
    public async Task AMerchantTakesPayments_AndGetsTheHigherLimits_OnlyOnceItsBusinessIsVerified()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        using var reviewer = await factory.SignInReviewerAsync();
        await AssertMustWaitAsync(); // it has sent none
        await StatusAsync(merchant, SandboxBusinesses.SimilarName);
        await AssertMustWaitAsync(); // a reviewer has yet to decide

        await DecideAsync(reviewer, kept, (await ReviewAsync(reviewer, kept)).Business!.CheckId, "approve", Why);
        Assert.Equal("Onboarding", (await ReviewAsync(reviewer, kept)).Status); // staff activate it in a step of its own
        using var raised = await ChangeAsync("tier");
        using var activated = await ChangeAsync("activate");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (raised.StatusCode, activated.StatusCode));
        Assert.Equal(("Active", "Verified"), ((await ReviewAsync(reviewer, kept)).Status, (await ReviewAsync(reviewer, kept)).Tier));
        using var server = kept.Client(factory);
        using var quote = await server.PostAsJsonAsync("/v1/quotes", new { sourceCurrency = "INR", sourceAmount = "5000.00", destinationAsset = "USDC@ethereum" });
        Assert.Equal(HttpStatusCode.Created, quote.StatusCode);

        async Task AssertMustWaitAsync()
        {
            foreach (var step in new[] { "activate", "tier" })
            {
                using var refused = await ChangeAsync(step);
                Assert.Equal(
                    (step, HttpStatusCode.UnprocessableEntity, "BUSINESS_NOT_VERIFIED"), (step, refused.StatusCode, await DisputeFlows.CodeAsync(refused)));
            }
        }

        Task<HttpResponseMessage> ChangeAsync(string step) => reviewer.PostAsJsonAsync(
            $"/v1/review/merchants/{kept.Id}/{step}", step == "tier" ? new { tier = "Verified", reason = Why } : new { reason = Why } as object);
    }

    [Fact]
    public async Task WhatCannotBeChecked_IsRefused_AndLeavesNoBusiness()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);

        foreach (var number in new[] { null, "", "12345", "number_1", new string('1', 22) })
        {
            Assert.Equal((number, "INVALID_BUSINESS_NUMBER"), (number, await RefusalAsync(merchant, number)));
        }

        Assert.Equal("TEST_BUSINESSES_ONLY", await RefusalAsync(merchant, "ABCDE1234F"));
        Assert.Equal("BUSINESS_NOT_FOUND", await RefusalAsync(merchant, SandboxBusinesses.NotFound));
        using var misspelled = await merchant.PostAsJsonAsync(Business, new { number = SandboxBusinesses.Clean });
        Assert.Equal("INVALID_REQUEST", await DisputeFlows.CodeAsync(misspelled));

        // Nothing is wrong with the request then: a client may send it again.
        using var noAnswer = await SendAsync(merchant, SandboxBusinesses.NoAnswer);
        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "BUSINESS_CHECK_UNAVAILABLE", "30"),
            (noAnswer.StatusCode, await DisputeFlows.CodeAsync(noAnswer), noAnswer.Headers.RetryAfter!.ToString()));

        Assert.Null((await merchant.GetFromJsonAsync<OwnMerchantResponse>(Account))!.Business);
        var history = (await KeptMerchants.Registry(factory).GetAsync(kept.Id, CancellationToken.None)).History;
        Assert.Equal(["Opened", "KeyCreated", "Invited", "SignInSet", "BusinessNotFound"], history.Select(action => action.Kind.ToString()));
    }

    /// <summary>Or a hundred requests at the same moment would be a hundred questions, whatever the limit for a day.</summary>
    [Fact]
    public async Task WhileTheVerificationCompanyLooks_ItIsNotAskedAgainAboutTheSameMerchant()
    {
        var company = new SlowCompany();
        using var host = factory.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(services => services.AddSingleton<IBusinessVerifier>(company)));
        using var merchant = await KeptMerchantSignIns.SignedInAsync(host, await KeptMerchants.OpenAsync(host));
        var first = SendAsync(merchant, SandboxBusinesses.Clean);
        await company.WasAskedAsync();

        using var second = await SendAsync(merchant, SandboxBusinesses.Clean);
        Assert.Equal(
            (HttpStatusCode.ServiceUnavailable, "BUSINESS_CHECK_UNAVAILABLE", "30"),
            (second.StatusCode, await DisputeFlows.CodeAsync(second), second.Headers.RetryAfter!.ToString()));

        company.Answer();
        using var answered = await first;
        Assert.Equal("BUSINESS_NOT_FOUND", await DisputeFlows.CodeAsync(answered));
        Assert.Equal(1, company.Asked);
    }

    /// <summary>Nothing the merchant can read has any of this in it.</summary>
    private static async Task AssertTheMerchantIsNotToldAsync(HttpClient merchant, params string[] words)
    {
        var text = await merchant.GetStringAsync(Account);
        Assert.All(words, word => Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient merchant, string? registrationNumber) =>
        merchant.PostAsJsonAsync(Business, new { registrationNumber });

    private static async Task<string> StatusAsync(HttpClient merchant, string number) =>
        (await ApiFlows.PostAsync<MerchantBusinessResponse>(merchant, Business, new { registrationNumber = number })).Status;

    private static async Task<string?> RefusalAsync(HttpClient merchant, string? number)
    {
        using var response = await SendAsync(merchant, number);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        return await DisputeFlows.CodeAsync(response);
    }

    private static async Task<ReviewMerchantResponse> ReviewAsync(HttpClient reviewer, KeptMerchant kept) =>
        (await reviewer.GetFromJsonAsync<ReviewMerchantResponse>($"/v1/review/merchants/{kept.Id}"))!;

    /// <summary>Where the merchant's business stands in the reviewer's list.</summary>
    private static async Task<string?> ListedAsync(HttpClient reviewer, KeptMerchant kept) =>
        Assert.Single((await reviewer.GetFromJsonAsync<List<MerchantSummaryResponse>>("/v1/review/merchants"))!, merchant => merchant.ClientId == kept.Id).Business;

    private static Task<ReviewMerchantResponse> DecideAsync(HttpClient reviewer, KeptMerchant kept, Guid checkId, string decision, string reason) =>
        ApiFlows.PostAsync<ReviewMerchantResponse>(reviewer, $"/v1/review/merchants/{kept.Id}/business/{checkId}/{decision}", new { reason });

    private static async Task<string?> RefusedDecisionAsync(HttpClient reviewer, KeptMerchant kept, Guid checkId, string decision, string? reason = Why)
    {
        using var response = await reviewer.PostAsJsonAsync($"/v1/review/merchants/{kept.Id}/business/{checkId}/{decision}", new { reason });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        return await DisputeFlows.CodeAsync(response);
    }
}
