using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>
/// Card disputes over HTTP: the sandbox card network disputes a payment a customer made on the hosted page, and the merchant
/// sees the dispute, what it took and what it owes.
/// </summary>
public sealed class DisputeApiTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task TheNetworkDisputesACardPayment_AndTheMerchantSeesItListedFetchedAndBooked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        factory.Time.Advance(TimeSpan.FromMinutes(5));
        var now = factory.Time.GetUtcNow();

        using var response = await DisputeAsync(merchant, order.OrderId, """{ "amount": "4000.00", "reason": "notReceived" }""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dispute = (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;
        Assert.Equal(
            (order.OrderId, "Open", "4000.00", "INR", "NotReceived", now, now.AddDays(7), now),
            (dispute.OrderId, dispute.Status, dispute.Amount, dispute.Currency, dispute.Reason, dispute.OpenedAt, dispute.RespondBy, dispute.CreatedAt));
        Assert.StartsWith("sbx_cbk_", dispute.NetworkCaseId, StringComparison.Ordinal);

        var fetched = (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!;
        Assert.Equal(dispute, fetched);
        Assert.Equal([dispute], (await ListForOrderAsync(merchant, order.OrderId))!);
        Assert.Equal([dispute], (await ListAsync(merchant))!);
        var ledger = await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{order.OrderId}/ledger", UriKind.Relative));
        Assert.Single(ledger!, entry => entry.Kind == "CHARGEBACK");

        using var again = await DisputeAsync(merchant, order.OrderId, """{ "amount": "1.00" }"""); // the network tells of the same dispute again
        Assert.Equal((HttpStatusCode.OK, dispute), (again.StatusCode, (await again.Content.ReadFromJsonAsync<DisputeResponse>())!));
        Assert.Single((await ListAsync(merchant))!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ }")]
    public async Task UnlessToldOtherwise_TheNetworkDisputesAllOfThePayment_AsFraud(string? body)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, body);

        var dispute = (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;
        Assert.Equal((HttpStatusCode.OK, "10000.00", "Fraud"), (response.StatusCode, dispute.Amount, dispute.Reason));
    }

    [Theory]
    [InlineData(" notReceived ", "NotReceived")]
    [InlineData("NOTRECEIVED", "NotReceived")]
    [InlineData("\tfraud\n", "Fraud")]
    public async Task AReasonIsReadWhateverItsCase_AndWithoutTheSpacesAroundIt(string reason, string expected)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, JsonSerializer.Serialize(new { reason }));

        Assert.Equal((HttpStatusCode.OK, expected), (response.StatusCode, (await response.Content.ReadFromJsonAsync<DisputeResponse>())!.Reason));
    }

    [Theory]
    [InlineData("""{ "amount": "10000.01" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "amount": "0" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "amount": "-5" }""", "DISPUTE_EXCEEDS_PAYMENT")]
    [InlineData("""{ "reason": "Chargeback" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "1" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "Fraud, Other" }""", "INVALID_REQUEST")]
    [InlineData("""{ "reason": "" }""", "INVALID_REQUEST")]
    public async Task ADisputeOutsideTheRules_IsRefusedWithItsReason_AndNothingIsRecorded(string body, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);

        using var response = await DisputeAsync(merchant, order.OrderId, body);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await CodeAsync(response)));
        Assert.Empty((await ListForOrderAsync(merchant, order.OrderId))!);
    }

    [Fact]
    public async Task OnlyACardPayment_OfAnOrderTheMerchantWasPaidFor_IsDisputed()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var byUpi = await ApiFlows.CreateOrderAsync(merchant);
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{byUpi.OrderId}/pay", new { }); // the test UPI address
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{byUpi.OrderId}/confirm", new { });
        var notConfirmed = await CardPaidOrderAsync(host, merchant, confirm: false);
        var unpaid = await ApiFlows.CreateOrderAsync(merchant);

        foreach (var order in new[] { byUpi, notConfirmed, unpaid })
        {
            using var response = await DisputeAsync(merchant, order.OrderId, null);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_NOT_SUPPORTED"), (response.StatusCode, await CodeAsync(response)));
        }

        Assert.Empty((await ListAsync(merchant))!);
    }

    [Fact]
    public async Task ADisputedPayment_IsNotAlsoRefundedByTheMerchant()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var order = await CardPaidOrderAsync(host, merchant);
        using (var disputed = await DisputeAsync(merchant, order.OrderId, """{ "amount": "4000.00" }"""))
        {
            Assert.Equal(HttpStatusCode.OK, disputed.StatusCode);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/orders/{order.OrderId}/refunds", UriKind.Relative))
        {
            Content = new StringContent("""{ "amount": "100.00", "currency": "INR", "reason": "Item returned." }""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var refund = await merchant.SendAsync(request);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "PAYMENT_DISPUTED"), (refund.StatusCode, await CodeAsync(refund)));
    }

    [Fact]
    public async Task AnotherMerchantsOrderOrDispute_OrNone_IsNotFound()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var otherMerchant = Client(host, GatewayApiFactory.ClientBKey);
        var order = await CardPaidOrderAsync(host, merchant);
        using var opened = await DisputeAsync(merchant, order.OrderId, null);
        var dispute = (await opened.Content.ReadFromJsonAsync<DisputeResponse>())!;

        using var theirOrder = await DisputeAsync(otherMerchant, order.OrderId, null);
        using var theirList = await otherMerchant.GetAsync(new Uri($"/v1/orders/{order.OrderId}/disputes", UriKind.Relative));
        using var theirDispute = await otherMerchant.GetAsync(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative));
        using var noOrder = await DisputeAsync(merchant, Guid.NewGuid(), null);
        using var noDispute = await merchant.GetAsync(new Uri($"/v1/disputes/{Guid.NewGuid()}", UriKind.Relative));

        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (theirOrder.StatusCode, await CodeAsync(theirOrder)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (theirList.StatusCode, await CodeAsync(theirList)));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (theirDispute.StatusCode, await CodeAsync(theirDispute)));
        Assert.Equal((HttpStatusCode.NotFound, "ORDER_NOT_FOUND"), (noOrder.StatusCode, await CodeAsync(noOrder)));
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (noDispute.StatusCode, await CodeAsync(noDispute)));
        Assert.Empty((await ListAsync(otherMerchant))!);
        Assert.Single((await ListAsync(merchant))!);
    }

    [Fact]
    public async Task TheMerchantsDisputes_AreListedNewestFirst_UpToTheLimitAsked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var first = await CardPaidOrderAsync(host, merchant);
        var second = await CardPaidOrderAsync(host, merchant);
        using var older = await DisputeAsync(merchant, first.OrderId, null);
        factory.Time.Advance(TimeSpan.FromSeconds(1)); // the test clock stands still unless moved
        using var newer = await DisputeAsync(merchant, second.OrderId, null);

        Assert.Equal([second.OrderId, first.OrderId], (await ListAsync(merchant))!.Select(dispute => dispute.OrderId));
        Assert.Equal([second.OrderId], (await ListAsync(merchant, "?limit=1"))!.Select(dispute => dispute.OrderId));
        Assert.Equal([second.OrderId], (await ListAsync(merchant, "?limit=0"))!.Select(dispute => dispute.OrderId)); // at least one
        Assert.Equal(2, (await ListAsync(merchant, "?limit=100000"))!.Count);
    }

    [Fact]
    public async Task AListAsksForAtMost200Disputes_50UnlessToldOtherwise_AndAtLeastOne()
    {
        var store = new LimitNotingDisputeStore();
        using var host = Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<ICardDisputeStore>(store)));
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);

        foreach (var query in new[] { "", "?limit=7", "?limit=200", "?limit=201", "?limit=100000", "?limit=0", "?limit=-3" })
        {
            Assert.Empty((await ListAsync(merchant, query))!);
        }

        Assert.Equal([50, 7, 200, 200, 200, 1, 1], store.Limits);
    }

    [Fact]
    public async Task Disputes_NeedTheMerchantsKey()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var anonymous = host.CreateClient();
        var order = await CardPaidOrderAsync(host, merchant);

        using var dispute = await DisputeAsync(anonymous, order.OrderId, null);
        using var list = await anonymous.GetAsync(new Uri("/v1/disputes", UriKind.Relative));
        using var forOrder = await anonymous.GetAsync(new Uri($"/v1/orders/{order.OrderId}/disputes", UriKind.Relative));

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
            (dispute.StatusCode, list.StatusCode, forOrder.StatusCode));
        Assert.Empty((await ListAsync(merchant))!);
    }

    [Fact]
    public async Task TheMerchantAnswersADispute_WithItsEvidence_AndSeesItUnderReview_TheSameAnswerAgainBeingTheSame()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);
        factory.Time.Advance(TimeSpan.FromHours(30));
        var now = factory.Time.GetUtcNow();
        const string Text = "Delivered on 12 Feb \u2014 courier \"Blue Dart\", signed for by A. Verma.\nSecond line.";

        using var response = await AnswerAsync(merchant, dispute.DisputeId, JsonSerializer.Serialize(new { text = $"  {Text}\n" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var answered = JsonSerializer.Deserialize<DisputeResponse>(raw, JsonSerializerOptions.Web)!;
        Assert.Equal(
            (dispute.DisputeId, "UnderReview", "EVIDENCE_SUBMITTED", now, new DisputeEvidenceResponse(Text, now), (DateTimeOffset?)null),
            (answered.DisputeId, answered.Status, answered.Cause, answered.UpdatedAt, answered.Evidence, answered.DecidedAt));
        Assert.Equal(dispute with { Status = "UnderReview", Cause = "EVIDENCE_SUBMITTED", UpdatedAt = now, Evidence = answered.Evidence }, answered);
        using (var json = JsonDocument.Parse(raw)) // the names a merchant's code reads
        {
            Assert.Equal(
                (Text, now, "UnderReview", "EVIDENCE_SUBMITTED"),
                (json.RootElement.GetProperty("evidence").GetProperty("text").GetString(),
                    json.RootElement.GetProperty("evidence").GetProperty("submittedAt").GetDateTimeOffset(),
                    json.RootElement.GetProperty("status").GetString(),
                    json.RootElement.GetProperty("cause").GetString()));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("decidedAt").ValueKind);
        }

        Assert.Equal(answered, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
        Assert.Equal([answered], (await ListAsync(merchant))!);
        Assert.Equal([answered], (await ListForOrderAsync(merchant, dispute.OrderId))!);

        factory.Time.Advance(TimeSpan.FromMinutes(5));
        using var again = await AnswerAsync(merchant, dispute.DisputeId, JsonSerializer.Serialize(new { text = Text })); // the same words, sent again
        Assert.Equal((HttpStatusCode.OK, answered), (again.StatusCode, await ReadAsync(again)));
        using var different = await AnswerAsync(merchant, dispute.DisputeId, JsonSerializer.Serialize(new { text = "Another answer." }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_ALREADY_ANSWERED"), (different.StatusCode, await CodeAsync(different)));
        Assert.Equal(answered, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
    }

    [Theory]
    [InlineData(null, "EVIDENCE_REQUIRED")]
    [InlineData("{ }", "EVIDENCE_REQUIRED")]
    [InlineData("""{ "text": null }""", "EVIDENCE_REQUIRED")]
    [InlineData("""{ "text": "" }""", "EVIDENCE_REQUIRED")]
    [InlineData("""{ "text": " \t\n " }""", "EVIDENCE_REQUIRED")]
    [InlineData("""{ "text": "Card 4111 1111 1111 1111 was used by the customer." }""", "INVALID_EVIDENCE")]
    [InlineData("""{ "text": "Delivered.\u0000" }""", "INVALID_EVIDENCE")]
    public async Task AnAnswerOutsideTheRules_IsRefusedWithItsReason_AndTheDisputeStaysOpen(string? body, string code)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);

        using var response = await AnswerAsync(merchant, dispute.DisputeId, body);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (response.StatusCode, await CodeAsync(response)));
        Assert.Equal(dispute, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
    }

    [Fact]
    public async Task AnAnswerOfExactlyTheLongestLength_IsTaken_AndOneCharacterMore_IsRefused()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var tooLong = await OpenedDisputeAsync(host, merchant);
        var longest = await OpenedDisputeAsync(host, merchant);

        using var refused = await AnswerAsync(merchant, tooLong.DisputeId, JsonSerializer.Serialize(new { text = new string('x', 5001) }));
        using var taken = await AnswerAsync(merchant, longest.DisputeId, JsonSerializer.Serialize(new { text = new string('x', 5000) }));

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "EVIDENCE_REQUIRED"), (refused.StatusCode, await CodeAsync(refused)));
        Assert.Equal((HttpStatusCode.OK, 5000), (taken.StatusCode, (await ReadAsync(taken)).Evidence!.Text.Length));
    }

    [Fact]
    public async Task TheMerchantAcceptsADispute_WhichIsLostAtOnce_AndItKeepsOwingTheAmount()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);
        factory.Time.Advance(TimeSpan.FromHours(2));
        var now = factory.Time.GetUtcNow();

        using var response = await AcceptAsync(merchant, dispute.DisputeId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accepted = await ReadAsync(response);
        Assert.Equal(
            (dispute.DisputeId, "Lost", "DISPUTE_ACCEPTED", now, (DisputeEvidenceResponse?)null, (DateTimeOffset?)null),
            (accepted.DisputeId, accepted.Status, accepted.Cause, accepted.UpdatedAt, accepted.Evidence, accepted.DecidedAt));
        Assert.Equal(accepted, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
        var ledger = await LedgerAsync(merchant, dispute.OrderId);
        Assert.Single(ledger, entry => entry.Kind == "CHARGEBACK"); // what the network took stays owed
        Assert.DoesNotContain(ledger, entry => entry.Kind == "CHARGEBACK_REVERSED");

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        using var again = await AcceptAsync(merchant, dispute.DisputeId); // the same acceptance, sent again
        Assert.Equal((HttpStatusCode.OK, accepted), (again.StatusCode, await ReadAsync(again)));
        using var answerAfter = await AnswerAsync(merchant, dispute.DisputeId, """{ "text": "On second thought." }""");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_NOT_OPEN"), (answerAfter.StatusCode, await CodeAsync(answerAfter)));
    }

    [Fact]
    public async Task ADisputeIsNotAnsweredOrAccepted_FromTheMomentOfTheNetworksDeadline()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var lastMoment = await OpenedDisputeAsync(host, merchant);
        var late = await OpenedDisputeAsync(host, merchant);
        factory.Time.Advance(lastMoment.RespondBy - factory.Time.GetUtcNow() - TimeSpan.FromTicks(10)); // a hair before the deadline

        using var inTime = await AnswerAsync(merchant, lastMoment.DisputeId, """{ "text": "Delivered." }""");
        factory.Time.Advance(TimeSpan.FromTicks(10)); // the deadline itself
        using var answerLate = await AnswerAsync(merchant, late.DisputeId, """{ "text": "Delivered." }""");
        using var acceptLate = await AcceptAsync(merchant, late.DisputeId);

        Assert.Equal(HttpStatusCode.OK, inTime.StatusCode);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_DEADLINE_PASSED"), (answerLate.StatusCode, await CodeAsync(answerLate)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_DEADLINE_PASSED"), (acceptLate.StatusCode, await CodeAsync(acceptLate)));
        Assert.Equal("Open", (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{late.DisputeId}", UriKind.Relative)))!.Status);
    }

    [Fact]
    public async Task TheSandboxNetworkRulesForTheMerchant_OnlyOnceItAnswered_AndTheMoneyComesBackInTheBooks()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);

        using var tooEarly = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }""");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_NOT_ANSWERED"), (tooEarly.StatusCode, await CodeAsync(tooEarly)));
        using (var answered = await AnswerAsync(merchant, dispute.DisputeId, """{ "text": "Delivered." }"""))
        {
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        }

        factory.Time.Advance(TimeSpan.FromDays(2));
        var now = factory.Time.GetUtcNow();
        using var response = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": " won " }""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var won = await ReadAsync(response);
        Assert.Equal(("Won", "NETWORK_RULED_FOR_MERCHANT", now, now, "Delivered."), (won.Status, won.Cause, won.UpdatedAt, won.DecidedAt, won.Evidence!.Text));
        var ledger = await LedgerAsync(merchant, dispute.OrderId);
        Assert.Single(ledger, entry => entry.Kind == "CHARGEBACK_REVERSED");
        Assert.Single(ledger, entry => entry.Kind == "CHARGEBACK"); // the chargeback stays on the books; the reversal undoes it
        Assert.Equal(won, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        using var again = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }"""); // the network says the same again
        Assert.Equal((HttpStatusCode.OK, won), (again.StatusCode, await ReadAsync(again)));
        Assert.Single(await LedgerAsync(merchant, dispute.OrderId), entry => entry.Kind == "CHARGEBACK_REVERSED");
        using var other = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Lost" }""");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_ALREADY_DECIDED"), (other.StatusCode, await CodeAsync(other)));
    }

    [Fact]
    public async Task TheSandboxNetworkRulesAgainstTheMerchant_AtAnyTime_AndNothingMoreIsBooked()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant); // not answered
        factory.Time.Advance(TimeSpan.FromHours(3));
        var now = factory.Time.GetUtcNow();

        using var response = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "LOST" }""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var lost = await ReadAsync(response);
        Assert.Equal(
            ("Lost", "NETWORK_RULED_AGAINST_MERCHANT", now, now, (DisputeEvidenceResponse?)null),
            (lost.Status, lost.Cause, lost.UpdatedAt, lost.DecidedAt, lost.Evidence));
        var ledger = await LedgerAsync(merchant, dispute.OrderId);
        Assert.Single(ledger, entry => entry.Kind == "CHARGEBACK");
        Assert.DoesNotContain(ledger, entry => entry.Kind == "CHARGEBACK_REVERSED");
        using var won = await DecideAsync(merchant, dispute.DisputeId, """{ "outcome": "Won" }""");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "DISPUTE_ALREADY_DECIDED"), (won.StatusCode, await CodeAsync(won)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ }")]
    [InlineData("""{ "outcome": null }""")]
    [InlineData("""{ "outcome": "" }""")]
    [InlineData("""{ "outcome": "Draw" }""")]
    [InlineData("""{ "outcome": "1" }""")]
    [InlineData("""{ "outcome": "Won, Lost" }""")]
    public async Task ARulingNeedsItsOutcomeByName_AndNothingElseDecidesTheDispute(string? body)
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        var dispute = await OpenedDisputeAsync(host, merchant);

        using var response = await DecideAsync(merchant, dispute.DisputeId, body);

        var error = (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error;
        Assert.Equal(
            (HttpStatusCode.UnprocessableEntity, "INVALID_REQUEST", "outcome must be one of \"Won\", \"Lost\"."),
            (response.StatusCode, error.Code, error.Message));
        Assert.Equal(dispute, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
    }

    [Fact]
    public async Task AnotherMerchantsDispute_OrNone_IsNotFound_ToAnswerAcceptOrRuleOn()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var otherMerchant = Client(host, GatewayApiFactory.ClientBKey);
        var dispute = await OpenedDisputeAsync(host, merchant);
        var nobody = Guid.NewGuid();

        foreach (var disputeId in new[] { dispute.DisputeId, nobody })
        {
            using var answer = await AnswerAsync(otherMerchant, disputeId, """{ "text": "Delivered." }""");
            using var accept = await AcceptAsync(otherMerchant, disputeId);
            using var decide = await DecideAsync(otherMerchant, disputeId, """{ "outcome": "Lost" }""");
            foreach (var refused in new[] { answer, accept, decide })
            {
                Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (refused.StatusCode, await CodeAsync(refused)));
            }
        }

        using var noOne = await AnswerAsync(merchant, nobody, """{ "text": "Delivered." }""");
        Assert.Equal((HttpStatusCode.NotFound, "DISPUTE_NOT_FOUND"), (noOne.StatusCode, await CodeAsync(noOne)));
        Assert.Equal(dispute, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
    }

    [Fact]
    public async Task AnsweringAcceptingAndRuling_NeedTheMerchantsKey()
    {
        using var host = Host();
        using var merchant = Client(host, GatewayApiFactory.ClientAKey);
        using var anonymous = host.CreateClient();
        var dispute = await OpenedDisputeAsync(host, merchant);

        using var answer = await AnswerAsync(anonymous, dispute.DisputeId, """{ "text": "Delivered." }""");
        using var accept = await AcceptAsync(anonymous, dispute.DisputeId);
        using var decide = await DecideAsync(anonymous, dispute.DisputeId, """{ "outcome": "Lost" }""");

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized),
            (answer.StatusCode, accept.StatusCode, decide.StatusCode));
        Assert.Equal(dispute, (await merchant.GetFromJsonAsync<DisputeResponse>(new Uri($"/v1/disputes/{dispute.DisputeId}", UriKind.Relative)))!);
    }

    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Fiat:Provider", "Processor"));

    private static HttpClient Client(WebApplicationFactory<Program> host, string apiKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    /// <summary>A 10,000 INR order the customer paid by card on the hosted page, with its crypto confirmed unless asked not to.</summary>
    private static async Task<OrderResponse> CardPaidOrderAsync(WebApplicationFactory<Program> host, HttpClient merchant, bool confirm = true)
    {
        var order = await ApiFlows.CreateOrderAsync(merchant);
        using (var browser = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        using (var card = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["method"] = "card", ["card_number"] = "4111 1111 1111 1111", ["card_expiry"] = "12/28", ["card_code"] = "737", ["card_name"] = "Asha Verma",
        }))
        using (var paid = await browser.PostAsync(new Uri($"{order.CheckoutUrl!.AbsolutePath}/pay", UriKind.Relative), card))
        {
            Assert.Equal((HttpStatusCode.SeeOther, order.CheckoutUrl), (paid.StatusCode, paid.Headers.Location));
        }

        if (!confirm)
        {
            return order;
        }

        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);
        return completed;
    }

    private static Task<HttpResponseMessage> DisputeAsync(HttpClient client, Guid orderId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/orders/{orderId}/dispute", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    /// <summary>A card payment of the merchant's, disputed by the sandbox network for all of it (10,000 INR), not yet answered.</summary>
    private static async Task<DisputeResponse> OpenedDisputeAsync(WebApplicationFactory<Program> host, HttpClient merchant)
    {
        var order = await CardPaidOrderAsync(host, merchant);
        using var response = await DisputeAsync(merchant, order.OrderId, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync(response);
    }

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid disputeId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/disputes/{disputeId}/evidence", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    private static Task<HttpResponseMessage> AcceptAsync(HttpClient client, Guid disputeId) =>
        client.PostAsync(new Uri($"/v1/disputes/{disputeId}/accept", UriKind.Relative), null);

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid disputeId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/disputes/{disputeId}/decide", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<DisputeResponse> ReadAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;

    private static async Task<List<LedgerEntryResponse>> LedgerAsync(HttpClient merchant, Guid orderId) =>
        (await merchant.GetFromJsonAsync<List<LedgerEntryResponse>>(new Uri($"/v1/orders/{orderId}/ledger", UriKind.Relative)))!;

    private static Task<List<DisputeResponse>?> ListAsync(HttpClient merchant, string query = "") =>
        merchant.GetFromJsonAsync<List<DisputeResponse>>(new Uri($"/v1/disputes{query}", UriKind.Relative));

    private static Task<List<DisputeResponse>?> ListForOrderAsync(HttpClient merchant, Guid orderId) =>
        merchant.GetFromJsonAsync<List<DisputeResponse>>(new Uri($"/v1/orders/{orderId}/disputes", UriKind.Relative));

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code;

    /// <summary>A store without disputes that notes how many disputes each list of a merchant's asked for.</summary>
    private sealed class LimitNotingDisputeStore : ICardDisputeStore
    {
        private readonly ConcurrentQueue<int> _limits = new();

        public IReadOnlyList<int> Limits => [.. _limits];

        private static Task<IReadOnlyList<CardDispute>> NoDisputes => Task.FromResult<IReadOnlyList<CardDispute>>([]);

        public Task AddAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store only lists.");

        public Task SaveAsync(CardDispute dispute, IReadOnlyList<JournalEntry> journalEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store only lists.");

        public Task<CardDispute?> FindAsync(Guid disputeId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<CardDispute?> FindByNetworkCaseAsync(string networkCaseId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<IReadOnlyList<CardDispute>> ListOpenPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) => NoDisputes;

        public Task<IReadOnlyList<CardDispute>> ListDecidedBetweenAsync(
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) => NoDisputes;

        public Task<CardDispute?> FindForAttemptAsync(Guid attemptId, CancellationToken cancellationToken) => Task.FromResult<CardDispute?>(null);

        public Task<IReadOnlyList<CardDispute>> ListForOrderAsync(Guid orderId, CancellationToken cancellationToken) => NoDisputes;

        public Task<IReadOnlyList<CardDispute>> ListForMerchantAsync(string clientId, int limit, CancellationToken cancellationToken)
        {
            _limits.Enqueue(limit);
            return NoDisputes;
        }

        public Task<IReadOnlyList<CardDispute>> ListOpenedBetweenAsync(
            DateTimeOffset windowStart, DateTimeOffset windowEnd, CancellationToken cancellationToken) => NoDisputes;
    }
}
