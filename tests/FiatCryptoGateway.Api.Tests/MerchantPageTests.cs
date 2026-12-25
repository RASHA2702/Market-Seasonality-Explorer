using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The merchants' own page, and what it shares with the reviewers' console.</summary>
public sealed partial class MerchantPageTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task APage_OpensForAnyone_AndRunsNothingButItsOwnStyleAndScript(string path)
    {
        using var browser = factory.CreateClient();

        using var response = await browser.GetAsync(new Uri(path, UriKind.Relative));
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal((HttpStatusCode.OK, "text/html; charset=utf-8"), (response.StatusCode, response.Content.Headers.ContentType!.ToString()));
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = CheckoutHosts.NonceInPolicy(policy);
        Assert.NotEmpty(nonce);
        Assert.All(["default-src 'none'", "form-action 'none'", "frame-ancestors 'none'", "connect-src 'self'"], rule => Assert.Contains(rule, policy, StringComparison.Ordinal));
        Assert.Single(Regex.Matches(page, $"<script nonce=\"{Regex.Escape(nonce)}\">"));
        Assert.Single(Regex.Matches(page, $"<style nonce=\"{Regex.Escape(nonce)}\">"));
        Assert.Equal((1, 1), (Regex.Count(page, "<script"), Regex.Count(page, "<style")));
        Assert.DoesNotMatch("\\s(style|on[a-z]+)=\"", page);            // the policy above would block it without a word
        Assert.DoesNotMatch("(src|href|action)=\"(https?:)?//", page);  // nothing from, or sent to, another site
        Assert.DoesNotMatch("__[A-Z_]+__", page);                       // every placeholder is filled in
        Assert.Contains("const Page = (() => {", page, StringComparison.Ordinal);
        Assert.Contains("[hidden] { display: none !important; }", page, StringComparison.Ordinal);

        using var again = await browser.GetAsync(new Uri(path, UriKind.Relative));
        Assert.NotEqual(nonce, CheckoutHosts.NonceInPolicy(again.Headers.GetValues("Content-Security-Policy").Single()));
    }

    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task APage_KeepsItsSessionInMemory_AndNeverReadsTextAsHtml(string path)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));

        foreach (var never in new[] { "localStorage", "sessionStorage", "indexedDB", "document.cookie", "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(" })
        {
            Assert.DoesNotContain(never, page, StringComparison.Ordinal);
        }

        Assert.Equal(2, Regex.Count(page, "\\bfetch\\("));              // asking the API, and signing out
        Assert.Equal(2, Regex.Count(page, "credentials: 'omit'"));
        Assert.Equal(2, Regex.Count(page, "redirect: 'error'"));
        Assert.Equal(2, Regex.Count(page, "cache: 'no-store'"));
    }

    [Theory]
    [InlineData("/merchant", "/v1/account", 21)]
    [InlineData("/review", "", 28)]
    public async Task APage_AsksOnlyForWhatTheApiHas(string path, string prefix, int atLeast)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(route => route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method => $"{method} {RouteParameter().Replace(route.RoutePattern.RawText!.TrimEnd('/'), "{}")}") ?? [])
            .ToHashSet(StringComparer.Ordinal);

        var calls = Call().Matches(page)
            .Select(call =>
            {
                var how = call.Groups["how"].Value;
                var address = string.Concat(AddressPart().Matches(call.Groups["address"].Value).Select(part => part.Groups["text"].Success ? part.Groups["text"].Value : "{}"));
                var method = how is "once" or "new Session" ? "POST" : call.Groups["method"].Success ? call.Groups["method"].Value : "GET";
                return $"{method} {(how is "api" or "once" ? prefix : string.Empty)}{address.Split('?')[0]}";
            })
            .Concat(Decision().Matches(page).Select(decision => $"POST {decision.Groups["start"].Value}{{}}{decision.Groups["end"].Value}"))
            .Concat(StayPath().Matches(page).Select(session => $"GET {session.Groups["path"].Value}"))
            .ToList();

        Assert.True(calls.Count >= atLeast, $"The test found only {calls.Count} calls in {path}: {string.Join(", ", calls)}");
        Assert.All(calls, call => Assert.Contains(call, routes));
    }

    [Fact]
    public async Task ThePage_HoldsNothingOfAnyMerchant_AndTellsAPasswordManagerWhatEachFieldIs()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.DoesNotContain(kept.Id, page, StringComparison.Ordinal);
        Assert.DoesNotContain(KeptMerchant.Name, page, StringComparison.Ordinal);
        Assert.Contains("id=\"set-up-id\" type=\"text\" autocomplete=\"username\" readonly", page, StringComparison.Ordinal);
        Assert.Contains("id=\"new-password\" type=\"password\" autocomplete=\"new-password\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"repeat-password\" type=\"password\" autocomplete=\"new-password\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"client-id\" type=\"text\" autocomplete=\"username\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"password\" type=\"password\" autocomplete=\"current-password\"", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, "inputmode=\"numeric\" autocomplete=\"one-time-code\""));
    }

    [Fact]
    public async Task ThePage_SaysTheSameLimitsAsTheApi()
    {
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Gateway:MerchantSignIn:SessionIdleMinutes", "17")
            .UseSetting("Gateway:Reconciliation:TimeZone", "Asia/Dubai"));
        using var browser = host.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("data-time-zone=\"Asia/Dubai\"", page, StringComparison.Ordinal);
        Assert.Contains("data-sandbox=\"true\"", page, StringComparison.Ordinal);
        Assert.Contains("17 minutes without activity ends the session", page, StringComparison.Ordinal);
        Assert.Contains($"minlength=\"{PasswordHashing.MinimumPasswordLength}\" maxlength=\"{PasswordHashing.MaximumPasswordLength}\"", page, StringComparison.Ordinal);
        Assert.Contains($"At least {PasswordHashing.MinimumPasswordLength} characters", page, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Count(page, $"type=\"password\" [^>]*maxlength=\"{PasswordHashing.MaximumPasswordLength}\""));
        Assert.Contains($"You can have {Merchant.MaxActiveKeys} in use at once", page, StringComparison.Ordinal);
        Assert.Contains($"id=\"key-label\" type=\"text\" autocomplete=\"off\" maxlength=\"{Merchant.MaxLabelLength}\"", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, $"type=\"url\" autocomplete=\"off\" maxlength=\"{MerchantUrls.MaxLength}\""));
        Assert.Matches($"id=\"find\" type=\"search\" [^>]*maxlength=\"{MerchantPaymentSearch.MaxLength}\"", page);
        Assert.Matches($"id=\"refund-reason\" type=\"text\" [^>]*maxlength=\"{MerchantRefund.MaxReasonLength}\"", page);
    }

    [Fact]
    public async Task InTheSandbox_ThePageListsTheTestBusinesses_AndSaysNeverToEnterARealOne()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        var listed = JsonSerializer.Deserialize<TestBusiness[]>(WebUtility.HtmlDecode(TestBusinesses().Match(page).Groups["list"].Value), JsonSerializerOptions.Web);

        Assert.Equal(SandboxBusinesses.All, listed!);
        Assert.Equal(8, listed!.Length);
        var form = page[page.IndexOf("<form class=\"setting\" id=\"business-form\">", StringComparison.Ordinal)..];
        var warning = form.IndexOf("Only the test businesses listed here can be checked. Never enter a real number.", StringComparison.Ordinal);
        Assert.InRange(warning, 0, form.IndexOf("id=\"business-number\"", StringComparison.Ordinal)); // before the field, so that it is read first
        Assert.Contains("byId('test-businesses').hidden = testBusinesses.length === 0;", page, StringComparison.Ordinal);
        Assert.Contains(
            "byId('test-business-list').replaceChildren(table(['Number', 'What happens'], testBusinesses.map(({ number, meaning }) => [h('code', { text: number }), meaning])));",
            page,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_HasWordsForWhereABusinessStands_AndTakesAnotherOnlyWhenTheGatewayWould()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var standings = Enum.GetValues<BusinessCheckStatus>()
            .Select(status => BusinessCheckView.Status(new BusinessCheck(Guid.NewGuid(), status, "XXXX0001", "company", "chk_1", "Acme", NameMatch.Matched, [], default, default)))
            .Distinct();

        Assert.All(["businessStandings", "businessWords"], list => Assert.Equal(standings.Order(), Named(page, list).Order()));

        Assert.Contains("byId('business-form').hidden = business?.status === 'UnderReview' || business?.status === 'Verified';", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_SendsTheBusiness_ShowsWhereItStands_AndSaysWhatIsMissing()
    {
        using var browser = factory.CreateClient();
        var page = (await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative))).Replace("\r\n", "\n", StringComparison.Ordinal);

        // The gateway refuses a field it does not know: the name has to be the one it takes.
        Assert.Equal(["RegistrationNumber"], typeof(SendBusinessRequest).GetProperties().Select(property => property.Name));
        Assert.Contains("await api('/business', 'POST', { registrationNumber: byId('business-number').value.trim() });", page, StringComparison.Ordinal);
        Assert.Contains("    renderBusiness(account.business);\n", page, StringComparison.Ordinal);
        Assert.Contains(
            "You can take payments once ' + (business?.status === 'Verified' ? '' : 'your business is verified and ')\n        + 'our staff have activated your account.',",
            page,
            StringComparison.Ordinal);
        Assert.Equal("XXXX0001", BusinessNumber.Read("TESTBIZ0001").Masked);
        Assert.Contains("We keep only the last 4 characters of the number.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_HasWordsForEverythingAMerchantCanSeeOfAPayment()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var statuses = Enum.GetValues<OrderStatus>().Select(MerchantView.Status).Concat(Enum.GetValues<CryptoPaymentStatus>().Select(CryptoPaymentMerchantView.Status)).Distinct().Order().ToList();

        Assert.Equal(statuses, Named(page, "paymentStandings").Order());
        Assert.Equal(statuses, Named(page, "steps").Order());
        Assert.Equal(Enum.GetNames<PaymentMethod>().Order(), Named(page, "methods").Order());
        Assert.Equal(Enum.GetNames<MerchantRefundStatus>().Order(), Named(page, "refundStandings").Order());
        Assert.Equal(Enum.GetNames<CardDisputeStatus>().Order(), Named(page, "disputeStandings").Order());
        Assert.Equal(Enum.GetNames<CardDisputeStatus>().Order(), Named(page, "disputed").Order());
    }

    [Fact]
    public async Task OnHold_IsShownWithoutAnyReason()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("OnHold: ['On hold', 'wait', 'You do not need to do anything. It goes on, or the money goes back to your customer. ' + notYet],", page, StringComparison.Ordinal);
        Assert.DoesNotMatch("(?i)sanction|compliance|suspicio|launder|risk", page[page.IndexOf("<div id=\"account\"", StringComparison.Ordinal)..]);
        var reasons = Words(page, "stepReasons");
        Assert.Equal(
            new[]
            {
                "PAYMENT_AFTER_DEADLINE", "DEPOSIT_AFTER_DEADLINE", "PAYMENT_AMOUNT_MISMATCH", "DEPOSIT_AMOUNT_MISMATCH", "SETTLED_BY_SET_OFF",
                PayoutFailureReasons.DestinationRejected, PayoutFailureReasons.LimitExceeded, PayoutFailureReasons.NetworkUnavailable, PayoutFailureReasons.Failed,
            },
            Regex.Matches(reasons, "[A-Z_]{6,}(?=: )").Select(reason => reason.Value));     // any other is left out rather than shown as a code
        Assert.Contains("stepReasons[event.reason]].filter(Boolean)", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryPlaceThePageLeadsTo_IsThere()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var account = AccountPart(page);
        var views = ViewName().Matches(Words(page, "views")).Select(view => view.Groups["name"].Value).ToList();
        var places = Regex.Match(page, @"const known = \[(?<list>[^\]]*)\]\.includes\(name\) \? name : 'home';").Groups["list"].Value.Split(", ").Select(name => name.Trim('\'')).Append("home").ToList();
        var links = Regex.Matches(account, "href=\"#(?<name>[a-z]+)\"").Select(link => link.Groups["name"].Value).Distinct().ToList();

        Assert.Equal(["home", "payment", "payments", "refunds", "settings"], views.Order());
        Assert.All(views, view => Assert.Single(Regex.Matches(account, $"<div id=\"{view}-view\" hidden>\\s*(?:<p class=\"back\">.*</p>\\s*)?<h1 tabindex=\"-1\">")));
        Assert.Equal(views.Except(["payment"]).Order(), places.Order()); // one payment has an address of its own: #payments/…
        Assert.All(links, link => Assert.Contains(link, places));
        Assert.Contains("name === 'payments' && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("location.hash = ", page, StringComparison.Ordinal);          // what somebody searches for cannot get into the address
    }

    [Fact]
    public async Task ARefund_IsSentUnderAKeyThatIsKeptUntilTheAnswerIsClear()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var once = Function(page, "async function once(path, body) {");

        // The gateway refuses a field it does not know: the names have to be the ones it takes.
        Assert.Equal(["Amount", "Currency", "Reason"], typeof(CreateRefundRequest).GetProperties().Select(property => property.Name));
        Assert.Contains("refund = await once('/payments/' + id + '/refunds', { amount, currency, reason });", page, StringComparison.Ordinal);
        Assert.Contains("const key = unclear.get(what) ??", once, StringComparison.Ordinal);
        Assert.Contains("crypto.getRandomValues(new Uint8Array(16))", once, StringComparison.Ordinal);
        Assert.Contains("await api(path, 'POST', body, { 'Idempotency-Key': key });", once, StringComparison.Ordinal);
        Assert.Contains("if (failure.status >= 400 && failure.status < 500 && failure.status !== 409) { unclear.delete(what); }", once, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(page, "Idempotency-Key"));
        Assert.Contains("if (!await sure(byId('refund-form'), ", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenASessionEnds_ThePageForgetsEverythingItShowed()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var account = AccountPart(page);
        var ending = Function(page, "function signedOut(message) {");

        // What the page forgets is every element that is empty in the page as it is sent. So whatever the script fills has to be one.
        var ids = Regex.Matches(account, " id=\"(?<id>[^\"]+)\"").Select(element => element.Groups["id"].Value).ToHashSet(StringComparer.Ordinal);
        var empty = EmptyElement().Matches(account).Select(element => element.Groups["id"].Value).ToHashSet(StringComparer.Ordinal);
        var filled = Filled().Matches(page).Select(element => element.Groups["id"].Value)
            .Concat(InParts().Matches(page).SelectMany(list => new[] { "list", "none", "error" }.Select(part => $"{list.Groups["name"].Value}-{part}")))
            .Where(ids.Contains).Distinct().ToList();
        Assert.True(filled.Count >= 29, $"The test found only {string.Join(", ", filled)}.");
        Assert.All(filled, id => Assert.Contains(id, empty));

        var blanks = page.IndexOf("const blanks = [...byId('account').querySelectorAll(':empty:not(input)')].map((element) => [element, element.hidden]);", StringComparison.Ordinal);
        Assert.InRange(page.IndexOf("byId('test-business-list').replaceChildren(", StringComparison.Ordinal), 0, blanks); // the same for everyone, so it stays
        Assert.Matches(@"for \(const \[element, hidden\] of blanks\) \{\s*element\.replaceChildren\(\);\s*element\.hidden = hidden;\s*\}", ending);
        Assert.Contains("own = nothing();", ending, StringComparison.Ordinal);
        Assert.Contains("leaveQuestion();", ending, StringComparison.Ordinal);
        Assert.Contains("for (const form of document.querySelectorAll('form')) { form.reset(); }", ending, StringComparison.Ordinal);
        Assert.DoesNotMatch("<(input|textarea|select)\\b", Regex.Replace(account, "<form\\b.*?</form>", string.Empty, RegexOptions.Singleline)); // each field is in a form
        Assert.Contains("<div id=\"account\" hidden>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALinkThatStaffMade_OpensThePage_WhichForgetsItOnceItIsUsed()
    {
        var kept = await KeptMerchants.OpenAsync(factory);
        var (_, link) = await factory.Services.GetRequiredService<MerchantAccessService>().InviteAsync(kept.Id, TestReviewer.Username, KeptMerchants.Why, CancellationToken.None);
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri(link.PathAndQuery, UriKind.Relative));

        Assert.StartsWith("#invitation=", link.Fragment, StringComparison.Ordinal);                       // a browser does not send this part
        Assert.Contains("new URLSearchParams(location.hash.slice(1)).get('invitation')", page, StringComparison.Ordinal);
        var forgetting = page[page.IndexOf("function forgetLink() {", StringComparison.Ordinal)..];
        Assert.Contains("history.replaceState(null, '', location.pathname);", forgetting[..forgetting.IndexOf("\n  }", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    /// <summary>The part of the page that a signed-in merchant sees.</summary>
    private static string AccountPart(string page) =>
        page[page.IndexOf("<div id=\"account\" hidden>", StringComparison.Ordinal)..page.IndexOf("</main>", StringComparison.Ordinal)];

    /// <summary>A function of the page's script, from its first line to the bracket that closes it.</summary>
    private static string Function(string page, string firstLine)
    {
        var from = page[page.IndexOf(firstLine, StringComparison.Ordinal)..];
        return from[..from.IndexOf("\n  }", StringComparison.Ordinal)];
    }

    /// <summary>What a list of words in the page's script holds: const <paramref name="list"/> = { … }.</summary>
    private static string Words(string page, string list)
    {
        var words = page[page.IndexOf($"const {list} = {{", StringComparison.Ordinal)..];
        return words[..words.IndexOf("};", StringComparison.Ordinal)];
    }

    private static IEnumerable<string> Named(string page, string list) => ListedName().Matches(Words(page, list)).Select(name => name.Groups["name"].Value);

    // How the pages ask: api('/keys/' + key.keyId + '/revoke', 'POST'), request('/v1/account/sign-in', 'POST', body), once('…', body), new Session('…').
    [GeneratedRegex(@"(?<![\w.])(?<how>api|request|once|new Session)\((?<address>'[^']*'(?: \+ (?:'[^']*'|[\w.]+(?:\([^()]*\))?))*)(?:, '(?<method>[A-Z]+)')?")]
    private static partial Regex Call();

    // One part of an address: '/keys/', or what stands between two of them.
    [GeneratedRegex(@"'(?<text>[^']*)'|[\w.]+(?:\([^()]*\))?")]
    private static partial Regex AddressPart();

    // new Session('/v1/account/sign-out', signedOut, '/v1/account'): what the page asks for only to keep the session
    [GeneratedRegex(@"new Session\('[^']*', \w+, '(?<path>[^']*)'\)")]
    private static partial Regex StayPath();

    // decision('Reject', '/v1/review/settlement-wallets/' + wallet.walletId + '/reject')
    [GeneratedRegex(@"\bdecision\('[^']*', '(?<start>[^']*)' \+ [\w.]+ \+ '(?<end>[^']*)'")]
    private static partial Regex Decision();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteParameter();

    [GeneratedRegex("data-test-businesses=\"(?<list>[^\"]*)\"")]
    private static partial Regex TestBusinesses();

    // Verified: ['Verified', 'ok'], or: Verified: ({ since }) => …, or: Verified: 'It is verified.'
    [GeneratedRegex(@"(?<=[{,\n]\s*)(?<name>[A-Z][A-Za-z]+): [\[('t]")]
    private static partial Regex ListedName();

    // home: { title: 'Home', load: …
    [GeneratedRegex(@"\n    (?<name>[a-z]+): \{ title: ")]
    private static partial Regex ViewName();

    // <div id="key-list"></div>, which the script fills
    [GeneratedRegex("<(?<tag>[a-z0-9]+)(?: [^>]*)? id=\"(?<id>[^\"]+)\"[^>]*></\\k<tag>>")]
    private static partial Regex EmptyElement();

    // byId('key-list').replaceChildren(…, show(byId('account-error'), …, and what shows a secret once
    [GeneratedRegex(@"\b(?:showOnce|show)\(\s*byId\('(?<id>[^']+)'\)|byId\('(?<id>[^']+)'\)\.(?:replaceChildren|append|textContent)\b")]
    private static partial Regex Filled();

    // inParts('payments', { … }: a list that comes in parts, with its error and what it says when there is nothing in it
    [GeneratedRegex(@"inParts\('(?<name>[a-z]+)', \{")]
    private static partial Regex InParts();
}
