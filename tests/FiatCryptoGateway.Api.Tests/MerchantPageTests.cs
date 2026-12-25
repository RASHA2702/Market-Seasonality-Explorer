using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Endpoints;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.CryptoPayments;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Application.Payouts;
using FiatCryptoGateway.Application.Settlement;
using FiatCryptoGateway.Domain.Compliance;
using FiatCryptoGateway.Domain.CryptoPayments;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Orders;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    // What follows is run by a browser, which these tests are not. They see that each rule is in the page that is sent, and where in it.
    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task ASession_EndsWhenNobodyIsThere_AndNothingIsShownAfterItsEnd(string path)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));
        var session = Function(page, "class Session {");

        // It ends by itself. For somebody who writes for long the page asks for something in time, so that the gateway does not end it either.
        InOrder(
            session,
            "if (now - this.#lastActivity > this.#idleLimitMs) {",
            "this.end('Signed out after ",
            "} else if (stayPath && this.#lastActivity > this.#lastAsked && now - this.#lastAsked > this.#idleLimitMs / 2) {",
            "this.api(stayPath)");
        InOrder(session, "begin(signIn) {", "this.#idleLimitMs = signIn.idleMinutes * 60 * 1000;", "this.#lastActivity = this.#lastAsked = Date.now();");

        // The gateway is told, and the page forgets the token whether or not that arrives.
        InOrder(session, "end(message) {", "if (this.#token) {", "fetch(this.#signOutPath, {", "this.#token = null;", "this.#ended(message);");

        // An answer that comes after the end is dropped, and one that refuses the session is its end.
        InOrder(
            session,
            "const token = this.#token;",
            "const data = await request(path, method, body, token, more);",
            "if (token === this.#token) {",
            "this.#lastAsked = asked;",
            "return data;",
            "} catch (error) {",
            "if (token === this.#token) {",
            "if (error.status !== 401 && error.status !== 403) { throw error; }",
            "this.end('Your session has ended. Sign in again.');",
            "throw new SessionOver();");
        InOrder(Function(page, "function show(target, error) {"), "if (error instanceof SessionOver) { return; }", "target.textContent = ");
    }

    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task AForm_IsSentOnceAtATime_AndAnAnswerThatCannotBeRead_IsAnError(string path)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));

        InOrder(
            Function(page, "function onSubmit(form, action) {"),
            "button.disabled = true;", "try { await action(); }", "catch (failure) { show(error, failure); }", "finally { button.disabled = false; }");
        InOrder(
            Function(page, "async function request("),
            "try { data = text ? JSON.parse(text) : null; }", "if (response.ok) { throw new ApiError(response.status, 'NOT_READABLE', ", "if (!response.ok) {");
    }

    [Theory]
    [InlineData("/merchant")]
    [InlineData("/review")]
    public async Task TheColoursOfAPage_CanBeRead_InLightAndInDark(string path)
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri(path, UriKind.Relative));
        var light = Colours(page, ":root { color-scheme: light dark; ");
        var dark = Colours(page, "@media (prefers-color-scheme: dark) { :root { ");

        Assert.Equal(light.Keys.Order(), dark.Keys.Order());
        foreach (var (name, colours) in new[] { ("light", light), ("dark", dark) })
        {
            // The words of a badge stand on a little of their own colour, on a card or beside one.
            var pairs = new List<(string Words, double[] Under)> { ("on-accent", colours["accent"]), ("on-accent", colours["danger"]), ("text", colours["chip"]) };
            foreach (var under in new[] { colours["card"], colours["bg"] })
            {
                pairs.AddRange(new[] { "text", "muted", "accent" }.Select(words => (words, under)));
                pairs.AddRange(new[] { "ok", "warn", "danger" }.Select(words => (words, Mixed(colours[words], under, 0.16))));
            }

            Assert.All(pairs, pair => Assert.True(
                Contrast(colours[pair.Words], pair.Under) >= 4.5, // WCAG 2, level AA
                $"{name}: {pair.Words} is hard to read ({Contrast(colours[pair.Words], pair.Under):0.00})."));
        }

        Assert.Contains("button.danger { background: var(--danger); color: var(--on-accent); }", page, StringComparison.Ordinal);
        Assert.Contains(".badge.ok { background: color-mix(in srgb, var(--ok) 14%, transparent); color: var(--ok); }", page, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"[^-]color: #", page); // a colour that is written out does not change in the dark
    }

    [Theory]
    [InlineData("/merchant", "/v1/account", 34)]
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
        Assert.Matches($"<textarea id=\"dispute-answer\" [^>]*maxlength=\"{CardDispute.MaxEvidenceLength}\"", page);
        Assert.Matches($"id=\"wallet-label\" type=\"text\" [^>]*maxlength=\"{MerchantSettlement.MaxLabelLength}\"", page);
        Assert.All(["bank-label", "upi-label"], label => Assert.Matches($"id=\"{label}\" type=\"text\" [^>]*maxlength=\"{MerchantPayouts.MaxLabelLength}\"", page));
        Assert.Contains($"const mostDisputes = {DisputeEndpoints.MaxLimit};", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InTheSandbox_ThePageListsTheTestBusinesses_AndSaysNeverToEnterARealOne()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        var listed = Listed<TestBusiness>(page, "test-businesses");

        Assert.Equal(SandboxBusinesses.All, listed);
        Assert.Equal(8, listed.Length);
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
    public async Task InTheSandbox_ThePageListsTheTestAccountsAndWallets_AndSaysNeverToEnterARealAccount()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var networks = factory.Services.GetRequiredService<IOptions<SettlementOptions>>().Value.NetworkList;

        Assert.Equal(networks, Listed<string>(page, "networks"));
        Assert.Equal(SandboxBeneficiaries.All, Listed<TestBeneficiary>(page, "test-accounts"));
        Assert.Equal(SandboxWalletScreening.TestWallets, Listed<TestWallet>(page, "test-wallets"));
        Assert.Contains($"The IFSC code of each bank account is <code>{SandboxBeneficiaries.TestIfsc}</code>.", page, StringComparison.Ordinal);

        // The warning stands before the field, so that it is read first, and whatever is said of the sandbox shows in the sandbox only.
        foreach (var (what, warning, field) in new[]
        {
            ("test-accounts", "Only the test accounts listed here can be added. Never enter a real one.", "bank-number"),
            ("test-accounts", "Only the test accounts listed here can be added. Never enter a real one.", "upi-address"),
            ("test-wallets", "Nothing is sent to a real wallet.", "wallet-address"),
        })
        {
            var part = page[page.IndexOf($"id=\"{what}\" hidden>", StringComparison.Ordinal)..];
            Assert.InRange(part.IndexOf(warning, StringComparison.Ordinal), 0, part.IndexOf($"id=\"{field}\"", StringComparison.Ordinal));
        }

        Assert.Contains("byId('test-accounts').hidden = testAccounts.length === 0;", page, StringComparison.Ordinal);
        Assert.Contains("byId('test-wallets').hidden = testWallets.length === 0;", page, StringComparison.Ordinal);
    }

    /// <summary>The gateway does not start outside a sandbox today. On the day it can, nobody may be told to type a test number.</summary>
    [Fact]
    public async Task OutsideASandbox_ThePageListsNothingToTestWith()
    {
        using var host = factory.WithWebHostBuilder(_ => { });
        using var browser = host.CreateClient();
        host.Services.GetRequiredService<IOptions<GatewaySafetyOptions>>().Value.Mode = GatewayMode.Production;

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("data-sandbox=\"false\"", page, StringComparison.Ordinal);
        Assert.Empty(Listed<TestBusiness>(page, "test-businesses"));
        Assert.Empty(Listed<TestBeneficiary>(page, "test-accounts"));
        Assert.Empty(Listed<TestWallet>(page, "test-wallets"));
    }

    [Fact]
    public async Task ThePage_OffersOnlyTheNetworksAMerchantCanBePaidOn()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Settlement:Networks", "polygon"));
        using var browser = host.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Equal(["polygon"], Listed<string>(page, "networks"));
        Assert.Equal(["polygon"], Listed<TestWallet>(page, "test-wallets").Select(wallet => wallet.Network));
        Assert.Contains(
            "byId('wallet-network').replaceChildren(...networks.map((network) => h('option', { value: network, text: networkName(network) })));",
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
        Assert.Equal(Enum.GetNames<CardDisputeStatus>().Order(), Named(page, "disputeWords").Order());
        Assert.Equal(Enum.GetNames<CardDisputeReason>().Order(), Named(page, "disputeReasons").Order());
        Assert.Equal(
            new[] { CardDisputeCauses.Accepted, CardDisputeCauses.DeadlinePassed, CardDisputeCauses.RuledAgainstMerchant }, // the three ways to lose one
            Regex.Matches(Words(page, "lostWords"), "[A-Z_]{6,}(?=: )").Select(cause => cause.Value));
        Assert.Equal(Enum.GetNames<MerchantMovementType>().Order(), Named(page, "movements").Order());
    }

    [Fact]
    public async Task WhatThePageSays_NeverReadsTheSameForThingsThatDiffer()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.All(["movements", "placeStandings", "lostWords", "disputeStandings", "disputed", "refundStandings", "methods", "kinds"], list =>
        {
            var said = Regex.Matches(Words(page, list), @"\w+: \[?'(?<words>[^']+)'").Select(one => one.Groups["words"].Value).ToList();
            Assert.True(said.Count > 1, list);
            Assert.Distinct(said);
        });
        Assert.Contains("Won: ['Won', 'ok'], Lost: ['Lost', '']", Words(page, "disputeStandings"), StringComparison.Ordinal);
        Assert.Contains("SettlementSent: 'Paid out to you'", Words(page, "movements"), StringComparison.Ordinal);
        Assert.Equal(["Active"], SaidOf("placeStandings", "'[^']*', 'ok'"));

        // While a payment can still go back to the customer, the merchant is told to wait. Only one that is through is said to be paid out.
        Assert.Contains("const notYet = 'Wait until it is accepted before you hand anything over.';", page, StringComparison.Ordinal);
        Assert.Equal(["Confirming", "FiatReceived", "OnHold", "Received"], SaidOf("paymentStandings", @"[^\]]* \+ notYet\]"));
        Assert.Equal(["Completed"], SaidOf("paymentStandings", "'Paid out', 'ok', "));
        Assert.Equal(["PayoutFailed"], SaidOf("paymentStandings", "'Payout failed', 'warn', "));

        IEnumerable<string> SaidOf(string list, string how) => Regex.Matches(Words(page, list), @"(?<name>\w+): \[" + how).Select(one => one.Groups["name"].Value).Order();
    }

    [Fact]
    public async Task ThePage_HasWordsForWhereAWalletAndAnAccountStand()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        var settlement = MerchantSettlement.Empty("merchant");
        var ofWallets = StandingsOf(
            (clean, at) => settlement.Register(Guid.NewGuid(), "ethereum", $"{Guid.NewGuid()}", null, new WalletScreeningResult(clean ? WalletRisk.Low : WalletRisk.High, "screener", null), "merchant", at, TimeSpan.FromDays(1), out _),
            (wallet, at) => settlement.Reject(wallet.WalletId, "reviewer", KeptMerchants.Why, at),
            (wallet, at) => settlement.Disable(wallet.WalletId, "merchant", null, at),
            SettlementWalletView.Status);
        var payouts = MerchantPayouts.Empty("merchant");
        var ofAccounts = StandingsOf(
            (clean, at) => payouts.Register(Guid.NewGuid(), new BeneficiaryCheck("partner", $"{Guid.NewGuid()}", PayoutDestinationKind.BankAccount, "Test Bank XXXX0001", clean ? "Acme" : "Someone Else", DestinationRisk.Low), "Acme", null, "merchant", at, TimeSpan.FromDays(1), out _),
            (account, at) => payouts.Reject(account.DestinationId, "reviewer", KeptMerchants.Why, at),
            (account, at) => payouts.Disable(account.DestinationId, "merchant", null, at),
            PayoutDestinationView.Status);

        Assert.Equal(Enum.GetValues<SettlementWalletStatus>(), settlement.Wallets.Select(wallet => wallet.Status).Distinct().Order()); // none was left out
        Assert.Equal(Enum.GetValues<PayoutDestinationStatus>(), payouts.Destinations.Select(account => account.Status).Distinct().Order());
        Assert.Equal(ofWallets, ofAccounts);                                                    // which is why the page has one list of words for both
        Assert.Equal(ofWallets.Order(), Named(page, "placeStandings").Order());
        Assert.Equal(["CoolingOff", "NotAccepted", "UnderReview"], Named(page, "placeWords").Order()); // the others say it all in the badge
        Assert.Equal(Enum.GetNames<PayoutDestinationKind>().Order(), Named(page, "kinds").Order());
        Assert.Contains("waiting ? placeWords[waiting.status](waiting) : ", page, StringComparison.Ordinal);
        Assert.Contains("const inWaiting = ['UnderReview', 'CoolingOff'];", page, StringComparison.Ordinal);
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
        var links = Regex.Matches(account, "href=\"#(?<name>[a-z]+)\"").Concat(Regex.Matches(page, "'#(?<name>[a-z]+)/?'"))
            .Select(link => link.Groups["name"].Value).Where(name => name != "ffffff").Distinct().ToList(); // that one is a colour

        Assert.Equal(["disputes", "home", "payment", "payments", "payouts", "refunds", "settings", "statement"], views.Order());
        Assert.All(views, view => Assert.Single(Regex.Matches(account, $"<div id=\"{view}-view\" hidden>\\s*(?:<p class=\"back\">.*</p>\\s*)?<h1 tabindex=\"-1\">")));
        Assert.Equal(views.Except(["payment"]).Order(), places.Order()); // one payment has an address of its own: #payments/…
        Assert.All(links, link => Assert.Contains(link, places));
        Assert.All(Regex.Matches(page, "tab: '(?<name>[a-z]+)'"), tab => Assert.Contains(tab.Groups["name"].Value, places));
        Assert.Equal(["disputes", "home", "payments", "payouts", "settings", "statement"], links.Except(["refunds"]).Order());
        Assert.Contains("name === 'payments' && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("location.hash = ", page, StringComparison.Ordinal);          // what somebody searches for cannot get into the address
    }

    [Fact]
    public async Task APayment_SaysWhatItCostsAndWhatWasKeptBack_AndNothingOfThatWhereNothingIsPaid()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("const counts = (status) => !['Expired', 'RefundPending', 'Refunded', 'Failed'].includes(status);", page, StringComparison.Ordinal);
        Assert.Contains("const fees = (asset, { serviceFee, gst }) => charge(asset, serviceFee) + ' and ' + charge(asset, gst) + ' GST';", page, StringComparison.Ordinal);
        InOrder(
            page,
            "const setOffFacts = (asset, setOff) => (setOff ? [",
            "['Taken out of it for what you owed', sum({ asset, amount: setOff.taken }) + ', which paid ' + money(setOff.owedRepaid, setOff.owedCurrency)],",
            "['Sent to you', sum({ asset, amount: setOff.amountSent })]] : []);");
        InOrder(
            Function(page, "function orderFacts(order, quote, paidWith) {"),
            "...(counts(status) ? [", "['Our fee', fees(sourceCurrency, quote)],", "['You get', sum({ asset: destinationAsset, amount: destinationAmount })],", "...setOffFacts(destinationAsset, order.setOff),", "] : []),");
        InOrder(
            Function(page, "function cryptoFacts(payment) {"),
            "...(counts(status) ? [", "['Our fee', fees(asset, terms)],", "['You get', sum({ asset, amount: terms.settlementAmount })],", "...setOffFacts(asset, payment.setOff),", "] : []),");

        // The customer's link is of use only until they have paid, and an ID that is looked for may hold any character.
        Assert.Contains("status.startsWith('Awaiting') && payment.checkoutUrl ? copyButton('Copy the link your customer pays on', payment.checkoutUrl) : null", page, StringComparison.Ordinal);
        Assert.Contains("ask: (part) => api('/payments?find=' + encodeURIComponent(own.finding) + '&' + part),", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefund_IsOfferedAsFarAsTheGatewayAllows_AndSaysWhatItMeansForTheMerchant()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        InOrder(
            Function(page, "function renderRefunds(status, made, refundable) {"),
            "const refusal = refundable ? refundable.refusal?.message : 'A payment made in crypto cannot be refunded here yet.';",
            "byId('refund-form').hidden = Boolean(refusal);",
            "byId('refund-room').textContent = refusal ?? (left.amount === most.amount",
            "'You can refund up to ' + sum(left) + ' of this payment until ' + when(until) + '.'",
            "'Of this payment ' + sum(left) + ' is left to refund, until ' + when(until) + '. You can refund up to ' + sum(most) + ' of it now, because of what you owe us already.'");
        Assert.Contains(
            "if (!/^\\d+(\\.\\d{1,2})?$/.test(typed) || Number(typed) === 0) { throw new Error('Write the amount as a number, such as 2500 or 2500.50.'); }",
            Function(page, "function amountIn(field) {"),
            StringComparison.Ordinal);
        Assert.Contains("'? You cannot take it back. You will owe it to us, and we take it out of your next payouts.', 'Refund ' + what)) { return; }", page, StringComparison.Ordinal);

        // The same refund again is not a second one, and one that is on its way is not said to be there.
        Assert.Contains("const again = before.some((known) => known.refundId === refund.refundId);", page, StringComparison.Ordinal);
        Assert.Contains(": refund.status === 'Succeeded' ? what + ' was refunded to customer ' + customerId + '.' : what + ' is on its way back to customer ' + customerId + '.';", page, StringComparison.Ordinal);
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
        InOrder(
            once,
            "unclear.set(what, key);",
            "unclear.delete(what);",                                            // done, so the same refund can be made again
            "return answer;",
            "if (failure.status >= 400 && failure.status < 500 && failure.status !== 409) { unclear.delete(what); }",
            "else { failure.message = 'No clear answer came, so it may or may not have been done. Send it again as it is: it is not done twice.'; }",
            "throw failure;");
        Assert.Equal(1, Regex.Count(page, "Idempotency-Key"));
        Assert.Contains("if (!await sure(byId('refund-form'), ", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnswerToADispute_IsAskedForOnceMore_AndIsNotLostOnTheWay()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Equal(["Text"], typeof(AnswerDisputeRequest).GetProperties().Select(property => property.Name));
        Assert.Contains("await api('/disputes/' + disputeId + '/evidence', 'POST', { text });", page, StringComparison.Ordinal);
        Assert.Contains("if (!await sure(byId('dispute-form'), 'Send this answer to the card network? You can answer only once, ", page, StringComparison.Ordinal);
        Assert.Contains("if (!text) { throw new Error('Write your answer first.'); }", page, StringComparison.Ordinal);
        Assert.Contains("byId('dispute-form').hidden = status !== 'Open';", page, StringComparison.Ordinal);
        InOrder(
            page,
            "...(status === 'Open' ? [careful('Accept the dispute',",
            "'You then give up on answering it. Your customer keeps the money, and you owe us ' + amount + ' for good. You cannot take this back.'",
            "() => api('/disputes/' + disputeId + '/accept', 'POST'))] : [])");

        // What is written is kept while the person looks something up elsewhere on the page, until it is sent, and closing the page asks first.
        Assert.Contains("own.drafts[own.payment.dispute.disputeId] = byId('dispute-answer').value;", page, StringComparison.Ordinal);
        Assert.Contains("byId('dispute-answer').value = own.drafts[disputeId] ?? '';", page, StringComparison.Ordinal);
        Assert.Matches(@"await api\('/disputes/' \+ disputeId \+ '/evidence', 'POST', \{ text \}\);\s*delete drafts\[disputeId\];", page);
        Assert.Contains(
            "if (document.querySelector('.once') || Object.values(own.drafts).some((text) => text.trim())) { event.preventDefault(); }",
            Function(page, "window.addEventListener('beforeunload', (event) => {"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisputesThatWaitForAnAnswer_ComeFirst_TheNearestDeadlineBeforeTheRest()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains(
            "const toAnswer = (disputes) => disputes.filter(({ status }) => status === 'Open').sort((a, b) => new Date(a.respondBy) - new Date(b.respondBy));",
            page,
            StringComparison.Ordinal);
        Assert.Contains("const inOrder = [...toAnswer(disputes), ...disputes.filter(({ status }) => status !== 'Open')];", page, StringComparison.Ordinal);
        Assert.Contains("disputes.length < mostDisputes ? '' : 'These are your newest ' + mostDisputes + ' disputes.'", page, StringComparison.Ordinal);
        InOrder(
            Function(page, "function renderHome("),
            "const [first, ...others] = toAnswer(disputes);", "others.length + 1 + ' disputes wait for your answer.'", "when(first.respondBy) + ', or you lose the money. '");
    }

    [Fact]
    public async Task WhereTheMerchantIsPaid_IsSentInTheFieldsTheApiTakes_AndIsStoppedOnlyAfterAWarning()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Equal(["Network", "Address", "Label"], typeof(RegisterWalletRequest).GetProperties().Select(property => property.Name));
        Assert.Contains("    network: byId('wallet-network').value, address: typed('wallet-address'), label: typed('wallet-label'),", page, StringComparison.Ordinal);
        Assert.Equal(["Kind", "AccountNumber", "Ifsc", "UpiAddress", "Label"], typeof(RegisterPayoutDestinationRequest).GetProperties().Select(property => property.Name));
        Assert.Contains("    kind: 'BankAccount', accountNumber: typed('bank-number'), ifsc: typed('bank-ifsc'), label: typed('bank-label'),", page, StringComparison.Ordinal);
        Assert.Contains("    kind: 'UpiAddress', upiAddress: typed('upi-address'), label: typed('upi-label'),", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, "=> \\(status === 'NotAccepted' \\? null : careful\\('Stop using it', inWaiting\\.includes\\(status\\) \\? neverUsed"));

        // What becomes of a payment begun before is not the same for the two. MerchantDashboardActionTests holds the gateway to both.
        InOrder(
            page,
            "const stopWallet = ", "What you were due before is still sent to this one.",
            "const stopAccount = ", "'Nothing is paid into it from then on. A payout meant for it waits until our staff send it to another '",
            "function renderPayouts(");

        // What is in use, waits, or was refused last stands above; a stopped one does not. A form is empty again once what it asked for is done.
        Assert.Matches(@"place\.status === 'Active' \|\| inWaiting\.includes\(place\.status\)\s*\|\| \(place\.status === 'NotAccepted' && ", page);
        InOrder(
            Function(page, "async function added(form, list, what, add) {"),
            "if (!await here(what, add)) { return; }", "form.reset();", "form.closest('details').open = false;", "await refresh();");

        // The gateway refuses these to a suspended merchant, so the page does not offer them.
        Assert.All(["wallets", "accounts"], places => Assert.Contains($"byId('{places}-add').hidden = account.status === 'Suspended';", page, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatTheGatewayOwesTheMerchant_IsNeverShownAsADebtOfTheMerchant()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        // The API says both in one list, and what the gateway owes is below zero in it.
        Assert.Contains("const owed = (amounts) => amounts.filter(({ amount }) => Number(amount) > 0);", page, StringComparison.Ordinal);
        Assert.Contains(
            "const owedBack = (amounts) => amounts.filter(({ amount }) => Number(amount) < 0).map(({ asset, amount }) => ({ asset, amount: amount.slice(1) }));",
            page,
            StringComparison.Ordinal);
        Assert.Contains("figure('You owe us', owed(owedToGateway), ", page, StringComparison.Ordinal);
        Assert.Contains("back.length ? figure('We owe you', back, ", page, StringComparison.Ordinal);
        Assert.Contains("balance('You owe us', ({ owedToGateway }) => owed(owedToGateway)),", page, StringComparison.Ordinal);
        Assert.Contains("...(back(opening).length || back(closing).length ? [balance('We owe you', back)] : []),", page, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(page, @"byId\('(home|payouts)-money'\)\.replaceChildren\(moneyFigures\(balance\)\);"));
    }

    [Fact]
    public async Task TheNextPayout_IsNamedOnlyWhileItIsStillToCome()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains(
            "figure('Waiting to be paid out to you', waiting, next && new Date(next) > new Date(asOf) ? 'The next payout is due on ' + when(next) + '.' : 'It is being sent.'),",
            page,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStatement_IsForTheDaysThatWereAskedFor_FromTheFirstToTheLast()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        Assert.Contains("ask: (part) => api('/statement?' + own.period + part),", page, StringComparison.Ordinal);
        Assert.Contains("if (from > to) { throw new Error('The first day comes after the last one.'); }", page, StringComparison.Ordinal);
        InOrder(
            Function(page, "function renderStatement(page) {"),
            "const balance = (what, of) => [what, amounts(of(opening)), amounts(of(closing))];", "table(['Balance', 'At the start', 'At the end'], [");
        InOrder( // the words of its rows are explained before the first of them; MerchantDashboardApiTests has the figures that go with it
            page,
            "<h2 id=\"statement-added-title\">Added up</h2>",
            "Your share of a payment is what is left after our charges. If you are paid in crypto, the network fee comes out of that share on its way to you, so your wallet gets that much less.",
            "<div id=\"statement-totals\"></div>");
    }

    [Fact]
    public async Task AListInParts_GoesOnAfterItsLastRow_AndIsAsLongAsBeforeWhenItIsRefreshed()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var inParts = Function(page, "function inParts(name, { ask, items, after, row, none }) {");

        InOrder(inParts, "shown.count += added.length;", "shown.last = added.at(-1) ?? shown.last;", "more.hidden = !page.hasMore;");
        Assert.Contains("await ask('limit=' + part + '&' + after(last, count));", inParts, StringComparison.Ordinal);
        Assert.Equal(MerchantPaymentService.MaxLimit, MerchantRefundService.MaxLimit); // the statement gives more in one answer
        Assert.Contains($"load: () => ask('limit=' + Math.min({MerchantPaymentService.MaxLimit}, Math.max(part, own.lists[name].count))),", inParts, StringComparison.Ordinal);
        Assert.Contains("after: (last) => 'before=' + last.paymentId,", page, StringComparison.Ordinal);
        Assert.Contains("after: (last) => 'before=' + last.refundId,", page, StringComparison.Ordinal);
        Assert.Contains("after: (last, count) => 'skip=' + count,", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListAskedForInAnotherWay_StaysAsItWas_WhenThatFails()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        // "Show more" asks in the same way as the list that is shown. It would mix two lists if a refused way of asking were kept.
        Assert.Matches(
            @"const before = mine\[what\];\s*mine\[what\] = value;\s*try \{ await refresh\(\); \} catch \(failure\) \{\s*mine\[what\] = before;\s*throw failure;",
            Function(page, "async function askFor(what, value) {"));
        Assert.Contains("onSubmit(byId('find-form'), () => askFor('finding', byId('find').value.trim()));", page, StringComparison.Ordinal);
        Assert.Contains("try { await askFor('finding', ''); } catch (failure) { show(byId('account-error'), failure); }", page, StringComparison.Ordinal);
        Assert.Contains("await askFor('period', 'from=' + from + '&to=' + to + '&');", page, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(page, @"\bown\.finding = "));              // once, when the list is started again
        Assert.Equal(1, Regex.Count(page, @"\bown\.period = "));
    }

    [Fact]
    public async Task MovingAround_ShowsOnlyWhatWasAskedForLast()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));

        // The question before a refund is about the payment that is left, and nothing of the place before can be used until the next one is there.
        InOrder(
            Function(page, "async function go(again = false) {"),
            "const back = !again && from?.id && own.left?.name === to.name ? own.left : null;",
            "leaveQuestion();",
            "if (!back) { views[to.name].enter?.(); }",
            "byId('shown').inert = true;",
            "await refresh();");

        // An answer that comes after a later question is dropped: in a view, in a list that grows, and once the session is over.
        InOrder(Function(page, "async function refresh() {"), "const turn = ++asked;", "await Promise.all(", "if (turn !== asked) { return; }", "renderStatus(account);", "views[name].render(data, account);");
        InOrder(Function(page, "function inParts(name, { ask, items, after, row, none }) {"), "const turn = asked;", "const page = await ask(", "if (turn === asked) { add(page); }");
        InOrder(Function(page, "function signedOut(message) {"), "own = nothing();", "asked++;");

        // Whoever signs out leaves no payment in the address for the next person.
        InOrder(page, "byId('sign-out').addEventListener('click', () => {", "history.replaceState(null, '', location.pathname);", "session.end('Signed out.');");
    }

    [Fact]
    public async Task BeforeWhatCannotBeTakenBack_ThePageAsksOnceMore_AndOnlyAYesGoesOn()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var sure = Function(page, "const sure = (form, warning, label) => new Promise((answer) => {");

        InOrder(
            sure,
            "text: label, onclick: () => end(true) });",
            "text: 'Cancel', onclick: () => end(false) })",
            "for (const field of fields) { field.disabled = true; }",           // what was asked about is what is sent
            "leaveQuestion = () => end(false);");                               // to go elsewhere is a no
        Assert.Equal(1, Regex.Count(sure, @"\bend\(true\)"));

        // Whoever goes elsewhere while it is being done does not see the form any more, so what went wrong is said at the top.
        InOrder(
            Function(page, "async function here(what, action) {"),
            "const at = own.place;", "if (own.place === at) { throw failure; }", "failure.message = what + ': ' + failure.message;", "show(byId('account-error'), failure);", "return own.place === at;");
    }

    [Fact]
    public async Task Home_SaysWhatIsMissing_BeforeTheMerchantCanTakePayments()
    {
        using var browser = factory.CreateClient();
        var page = await browser.GetStringAsync(new Uri("/merchant", UriKind.Relative));
        var toDo = Function(page, "function renderToDo({ status, business }, keys, places) {");

        // It names what the gateway asks for: a verified business, somewhere to be paid that is in use by now, a key that works and staff's word.
        Assert.Contains("active || business?.status === 'Verified' ? 'Done' : business?.status === 'UnderReview' ? 'Waiting' : 'ToDo',", toDo, StringComparison.Ordinal);
        Assert.Contains("places.some((place) => place.status === 'Active') ? 'Done' : waiting ? 'Waiting' : 'ToDo',", toDo, StringComparison.Ordinal);
        Assert.Contains("keys.some((key) => !key.revokedAt) ? 'Done' : 'ToDo', ", toDo, StringComparison.Ordinal);
        Assert.Contains("active ? 'Done' : 'Waiting', ", toDo, StringComparison.Ordinal);
        Assert.Contains("byId('to-do').hidden = status === 'Suspended' || toDo.every(([, , how]) => how === 'Done');", toDo, StringComparison.Ordinal);
        Assert.Equal(["Done", "ToDo", "Waiting"], Named(page, "toDoStandings").Order());
        Assert.Contains("renderToDo(account, keys, [...wallets, ...accounts]);", page, StringComparison.Ordinal);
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
            .Concat(Places().Matches(page).SelectMany(list => new[] { "now", "old-title", "old-list" }.Select(part => $"{list.Groups["name"].Value}-{part}")))
            .Where(ids.Contains).Distinct().ToList();
        Assert.True(filled.Count >= 58, $"The test found only {filled.Count}: {string.Join(", ", filled)}.");
        Assert.All(filled, id => Assert.Contains(id, empty));

        // What is the same for every merchant is filled in before that, so it stays, and nothing else is.
        const string taken = "const blanks = [...byId('account').querySelectorAll(':empty:not(input)')].map((element) => [element, element.hidden]);";
        var before = page[page.IndexOf("const session = new Session(", StringComparison.Ordinal)..page.IndexOf(taken, StringComparison.Ordinal)];
        Assert.Equal(
            ["test-account-list", "test-business-list", "test-wallet-list", "wallet-network"],
            Filled().Matches(before).Select(element => element.Groups["id"].Value).Order());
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

    /// <summary>The colours that a page names, such as --ok: #0b6a3b, from <paramref name="start"/> to the next bracket.</summary>
    private static Dictionary<string, double[]> Colours(string page, string start)
    {
        var from = page[(page.IndexOf(start, StringComparison.Ordinal) + start.Length)..];
        return NamedColour().Matches(from[..from.IndexOf('}', StringComparison.Ordinal)]).ToDictionary(
            colour => colour.Groups["name"].Value,
            colour => Convert.FromHexString(colour.Groups["value"].Value).Select(part => part / 255d).ToArray(),
            StringComparer.Ordinal);
    }

    private static double[] Mixed(double[] colour, double[] under, double share) => [.. colour.Zip(under, (top, below) => (top * share) + (below * (1 - share)))];

    /// <summary>How well two colours stand out from each other, as WCAG 2 works it out: from 1 (not at all) to 21.</summary>
    private static double Contrast(double[] one, double[] other)
    {
        var (first, second) = (Light(one), Light(other));
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);

        static double Light(double[] colour) =>
            colour.Select(part => part <= 0.03928 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4)).Zip([0.2126, 0.7152, 0.0722], (part, weight) => part * weight).Sum();
    }

    /// <summary>Sees that each of <paramref name="parts"/> is in <paramref name="text"/>, after the one before it.</summary>
    private static void InOrder(string text, params string[] parts)
    {
        var from = 0;
        foreach (var part in parts)
        {
            var found = text.IndexOf(part, from, StringComparison.Ordinal);
            Assert.True(found >= 0, $"This is not there, or not in its place: {part}");
            from = found + part.Length;
        }
    }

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

    /// <summary>
    /// How the gateway tells a merchant where a wallet, or an account, of its stands: once for each standing, by taking some through everything
    /// that can happen to one. A new one is used after a day.
    /// </summary>
    private static List<string> StandingsOf<T>(Func<bool, DateTimeOffset, T> add, Action<T, DateTimeOffset> reject, Action<T, DateTimeOffset> stop, Func<T, DateTimeOffset, string> standing)
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var first = add(true, start);
        var second = add(true, start.AddDays(2));                   // takes the place of the first a day later
        var refused = add(false, start.AddDays(4));
        reject(refused, start.AddDays(5));
        stop(second, start.AddDays(5));
        var unclear = add(false, start.AddDays(6));
        return
        [
            standing(first, start), standing(first, start.AddDays(1)), standing(first, start.AddDays(3)),
            standing(refused, start.AddDays(5)), standing(second, start.AddDays(5)), standing(unclear, start.AddDays(6)),
        ];
    }

    /// <summary>A list that the page is given with its body: data-<paramref name="name"/>="[ … ]".</summary>
    private static T[] Listed<T>(string page, string name) =>
        JsonSerializer.Deserialize<T[]>(WebUtility.HtmlDecode(Regex.Match(page, $" data-{name}=\"(?<list>[^\"]*)\"").Groups["list"].Value), JsonSerializerOptions.Web)!;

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

    // Verified: ['Verified', 'ok'], or: Verified: ({ since }) => …, or: Verified: 'It is verified.'
    [GeneratedRegex(@"(?<=[{,\n]\s*)(?<name>[A-Z][A-Za-z]+): [\[('t]")]
    private static partial Regex ListedName();

    // home: { title: 'Home', load: …
    [GeneratedRegex(@"\n    (?<name>[a-z]+): \{ title: ")]
    private static partial Regex ViewName();

    // --ok: #0b6a3b;
    [GeneratedRegex("--(?<name>[a-z-]+): #(?<value>[0-9a-f]{6});")]
    private static partial Regex NamedColour();

    // <div id="key-list"></div>, which the script fills
    [GeneratedRegex("<(?<tag>[a-z0-9]+)(?: [^>]*)? id=\"(?<id>[^\"]+)\"[^>]*></\\k<tag>>")]
    private static partial Regex EmptyElement();

    // byId('key-list').replaceChildren(…, show(byId('account-error'), …, and what shows a secret once
    [GeneratedRegex(@"\b(?:showOnce|show)\(\s*byId\('(?<id>[^']+)'\)|byId\('(?<id>[^']+)'\)\.(?:replaceChildren|append|textContent)\b")]
    private static partial Regex Filled();

    // inParts('payments', { … }: a list that comes in parts, with its error and what it says when there is nothing in it
    [GeneratedRegex(@"inParts\('(?<name>[a-z]+)', \{")]
    private static partial Regex InParts();

    // renderPlaces('wallets', …: the wallets or the accounts, those in use and below them the others
    [GeneratedRegex(@"renderPlaces\('(?<name>[a-z]+)', ")]
    private static partial Regex Places();
}
