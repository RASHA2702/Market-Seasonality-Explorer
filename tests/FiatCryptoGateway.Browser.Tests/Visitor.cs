using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Somebody with one of the gateway's pages open in a browser of their own.</summary>
internal partial class Visitor
{
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<string> _complaints = new();

    public Visitor(IPage page)
    {
        Page = page;
        page.PageError += (_, error) => _complaints.Enqueue(error);
        page.Console += (_, message) =>
        {
            if (message.Type == "error" && !Refusal().IsMatch(message.Text))
            {
                _complaints.Enqueue(message.Text);
            }
        };
        page.Request += (_, request) =>
        {
            if (PathOf(request.Url) is var path && path.StartsWith("/v1/", StringComparison.Ordinal))
            {
                _asked.Enqueue($"{request.Method} {path}");
            }
        };
    }

    public IPage Page { get; }

    /// <summary>What the page has asked the gateway for so far, such as "GET /v1/account/balance".</summary>
    public IReadOnlyCollection<string> Asked => [.. _asked];

    public ILocator At(string selector, string? withText = null) => Page.Locator(selector, new() { HasText = withText });

    /// <summary>What can be read there now, each gap as one blank.</summary>
    public async Task<string> TextAsync(string selector) => Gap().Replace(await At(selector).InnerTextAsync(), " ").Trim();

    public async Task<IReadOnlyList<string>> TextsAsync(string selector) =>
        [.. (await At(selector).AllInnerTextsAsync()).Select(text => Gap().Replace(text, " ").Trim())];

    /// <summary>Waits until <paramref name="words"/> are all that can be read there.</summary>
    public Task ReadsAsync(string selector, string words) => Expect(At(selector)).ToHaveTextAsync(words, new() { UseInnerText = true });

    /// <summary>Waits until <paramref name="words"/> can be read there, among other things.</summary>
    public Task SaysAsync(string selector, string words) => Expect(At(selector)).ToContainTextAsync(words, new() { UseInnerText = true });

    /// <summary>Waits until something that fits the pattern can be read there. A space in the pattern is any gap on the page, and a dot anything.</summary>
    public Task SaysAsync(string selector, Regex words) => Expect(At(selector)).ToContainTextAsync(
        new Regex(words.ToString().Replace(" ", @"\s+", StringComparison.Ordinal), RegexOptions.Singleline), new() { UseInnerText = true });

    public Task ShowsAsync(string selector) => Expect(At(selector)).ToBeVisibleAsync();

    public Task HidesAsync(string selector) => Expect(At(selector)).ToBeHiddenAsync();

    /// <summary>Waits until it can be seen without scrolling. A sliver may be missing: a page scrolls by whole pixels.</summary>
    public Task IsInSightAsync(string selector) => Expect(At(selector)).ToBeInViewportAsync(new() { Ratio = 0.75f });

    /// <summary>Waits until this is what stands in a field.</summary>
    public Task HoldsAsync(string field, string value) => Expect(At(field)).ToHaveValueAsync(value);

    public Task CountsAsync(string selector, int count) => Expect(At(selector)).ToHaveCountAsync(count);

    /// <summary>Gives the page the time to do what it should not do, before a test checks that it did not.</summary>
    public Task WaitAsync(int milliseconds = 250) => Page.WaitForTimeoutAsync(milliseconds);

    /// <summary>Stops the browser's clock, so that nothing the page does by itself after a while happens before the test lets it.</summary>
    public async Task StopClockAsync() =>
        await Page.Clock.PauseAtAsync(DateTimeOffset.FromUnixTimeMilliseconds(await Page.EvaluateAsync<long>("() => Date.now()") + 1000).UtcDateTime);

    /// <summary>What was copied last on the page.</summary>
    public Task<string> CopiedAsync() => Page.EvaluateAsync<string>("() => navigator.clipboard.readText()");

    /// <summary>Waits until something is so that the page does not show.</summary>
    public async Task UntilAsync(Func<Task<bool>> isSo)
    {
        for (var waited = 0; !await isSo(); waited += 50)
        {
            Assert.True(waited < GatewayInChrome.PatienceMs, "What the test waited for did not come.");
            await WaitAsync(50);
        }
    }

    /// <summary>Does what a test does with the page. If it fails, says what the page showed then; if not, the browser must have had nothing to complain about.</summary>
    public async Task CheckAsync(Func<Task> look)
    {
        try
        {
            await look();
            Assert.Empty(_complaints);
        }
        catch (Exception failure)
        {
            throw new InvalidOperationException($"{failure.Message}\n{await DescribeAsync()}", failure);
        }
    }

    /// <summary>What the browser sends along with the request for this path that <paramref name="ask"/> leads to.</summary>
    public async Task<IReadOnlyDictionary<string, string>> HeadersAsync(string path, Func<Task> ask) =>
        await (await Page.RunAndWaitForRequestAsync(ask, request => PathOf(request.Url).StartsWith(path, StringComparison.Ordinal))).AllHeadersAsync();

    // ---- What happens on the way between the page and the gateway.

    /// <summary>Changes the gateway's next answer to a request for this path before the page gets it.</summary>
    public Task ChangeNextAnswerAsync(string path, Action<JsonNode> change) => NextAsync(path, async route =>
    {
        var response = await route.FetchAsync();
        var answer = JsonNode.Parse(await response.TextAsync())!;
        change(answer);
        await route.FulfillAsync(new() { Response = response, Body = answer.ToJsonString() });
    });

    /// <summary>The gateway does what it is asked next, but its answer gets lost on the way.</summary>
    public Task LoseNextAnswerAsync(string path) => NextAsync(path, async route =>
    {
        await route.FetchAsync();
        await route.AbortAsync();
    });

    /// <summary>The gateway says next that it is still busy with the same request, sent before.</summary>
    public Task BusyNextAsync(string path) => NextAsync(path, route => route.FulfillAsync(new()
    {
        Status = 409,
        ContentType = "application/json",
        Body = """{"error":{"code":"REQUEST_IN_PROGRESS","message":"A request with this Idempotency-Key is still running."}}""",
    }));

    /// <summary>Holds the gateway's next answer back until the test lets it go.</summary>
    public async Task<HeldAnswer> HoldNextAnswerAsync(string path, string method = "GET")
    {
        var held = new HeldAnswer(this);
        await NextAsync(path, held.HoldAsync, method);
        return held;
    }

    /// <summary>What the page asks for on this path does not reach the gateway until the connection is back.</summary>
    public Task DisconnectAsync(string path) => Page.RouteAsync(url => PathOf(url).StartsWith(path, StringComparison.Ordinal), route => route.AbortAsync());

    public Task ReconnectAsync() => Page.UnrouteAllAsync();

    public Task NextAsync(string path, Func<IRoute, Task> answer, string? method = null)
    {
        var asked = 0;
        return Page.RouteAsync(url => PathOf(url).StartsWith(path, StringComparison.Ordinal), route =>
            (method is not null && route.Request.Method != method) || Interlocked.Increment(ref asked) > 1 ? route.FallbackAsync() : answer(route));
    }

    protected static string PathOf(string address) => new Uri(address).PathAndQuery;

    private async Task<string> DescribeAsync()
    {
        try
        {
            return $"The page was at {new Uri(Page.Url).Fragment} and said: {await TextAsync("body")}\nIt had asked for: {string.Join(", ", _asked.TakeLast(12))}\n"
                + $"The browser complained about: {string.Join(" | ", _complaints)}";
        }
        catch (PlaywrightException failure)
        {
            return "The page could not be read any more: " + failure.Message;
        }
    }

    // What the gateway refuses, and what a test keeps from it, is an error for the browser. Whether the page copes with it is up to the tests.
    [GeneratedRegex("the server responded with a status of (4(01|04|09|22|29)|503)|net::ERR_FAILED")]
    private static partial Regex Refusal();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Gap();
}

/// <summary>An answer of the gateway that does not reach the page until a test lets it go.</summary>
internal sealed class HeldAnswer(Visitor visitor)
{
    private readonly TaskCompletionSource<JsonNode> _came = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits until the gateway has answered, and returns what the page is yet to get.</summary>
    public Task<JsonNode> CameAsync() => _came.Task.WaitAsync(TimeSpan.FromMilliseconds(GatewayInChrome.PatienceMs));

    /// <summary>Lets the page have it, and gives it the time to do something with it.</summary>
    public Task LetGoAsync() => EndAsync(true);

    /// <summary>The answer gets lost after all.</summary>
    public Task LoseAsync() => EndAsync(false);

    internal async Task HoldAsync(IRoute route)
    {
        var response = await route.FetchAsync();
        _came.TrySetResult(JsonNode.Parse(await response.TextAsync())!);
        await (await _letGo.Task ? route.FulfillAsync(new() { Response = response }) : route.AbortAsync());
    }

    private Task EndAsync(bool arrives)
    {
        _letGo.TrySetResult(arrives);
        return visitor.WaitAsync();
    }
}
