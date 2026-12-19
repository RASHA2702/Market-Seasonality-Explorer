using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>Steps the dispute tests share, done over HTTP as a merchant, the sandbox card network or a reviewer would.</summary>
internal static class DisputeFlows
{
    /// <summary>A 10,000 INR order the customer paid by card on the hosted page, with its crypto confirmed unless asked not to.</summary>
    public static async Task<OrderResponse> CardPaidOrderAsync(WebApplicationFactory<Program> host, HttpClient merchant, bool confirm = true)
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

        // What the merchant owes for earlier disputes may have taken the whole settlement: then nothing was sent to confirm.
        var settled = (await merchant.GetFromJsonAsync<OrderResponse>($"/v1/orders/{order.OrderId}"))!;
        if (settled.Status == "Completed")
        {
            return settled;
        }

        var completed = await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { });
        Assert.Equal("Completed", completed.Status);
        return completed;
    }

    public static Task<HttpResponseMessage> DisputeAsync(HttpClient client, Guid orderId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/orders/{orderId}/dispute", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    /// <summary>A card payment of the merchant's, disputed by the sandbox network for all of it (10,000 INR), not yet answered.</summary>
    public static async Task<DisputeResponse> OpenedDisputeAsync(WebApplicationFactory<Program> host, HttpClient merchant)
    {
        var order = await CardPaidOrderAsync(host, merchant);
        using var response = await DisputeAsync(merchant, order.OrderId, null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync(response);
    }

    public static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid disputeId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/disputes/{disputeId}/evidence", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    public static Task<HttpResponseMessage> AcceptAsync(HttpClient client, Guid disputeId) =>
        client.PostAsync(new Uri($"/v1/disputes/{disputeId}/accept", UriKind.Relative), null);

    public static Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid disputeId, string? body) =>
        client.PostAsync(
            new Uri($"/v1/sandbox/disputes/{disputeId}/decide", UriKind.Relative),
            body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

    public static async Task<DisputeResponse> ReadAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<DisputeResponse>())!;


    public static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code;
}

/// <summary>
/// A store without disputes that notes how many disputes each list asked for: a merchant's, or a reviewer's of the ones still
/// going and of the ones that ended.
/// </summary>
internal sealed class LimitNotingDisputeStore : ICardDisputeStore
{
    private readonly ConcurrentQueue<int> _limits = new();
    private readonly ConcurrentQueue<int> _ongoingLimits = new();
    private readonly ConcurrentQueue<int> _endedLimits = new();

    public IReadOnlyList<int> Limits => [.. _limits];

    public IReadOnlyList<int> OngoingLimits => [.. _ongoingLimits];

    public IReadOnlyList<int> EndedLimits => [.. _endedLimits];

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

    public Task<IReadOnlyList<CardDispute>> ListOngoingAsync(int limit, CancellationToken cancellationToken)
    {
        _ongoingLimits.Enqueue(limit);
        return NoDisputes;
    }

    public Task<IReadOnlyList<CardDispute>> ListEndedAsync(int limit, CancellationToken cancellationToken)
    {
        _endedLimits.Enqueue(limit);
        return NoDisputes;
    }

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
