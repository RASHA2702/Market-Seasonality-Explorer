using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Domain.Merchants;
using FiatCryptoGateway.Domain.Payouts;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The part of the compliance console where staff take on merchants and look after their accounts.</summary>
public sealed partial class ReviewConsoleMerchantTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    private const string Merchants = "/v1/review/merchants";

    [Fact]
    public async Task AnAccount_OffersEveryDecisionTheApiTakes_AndNoOther()
    {
        var page = await PageAsync();
        var account = Function(page, "renderAccount") + Function(page, "businessItem");

        var offered = Decision().Matches(account)
            .Select(match => match.Groups["start"].Value + (match.Groups["end"].Success ? "{}" + match.Groups["end"].Value : string.Empty));

        var taken = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(route => route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Select(route => RouteParameter().Replace(route.RoutePattern.RawText!, "{}"))
            .Where(route => route.StartsWith(Merchants + "/{}/", StringComparison.Ordinal))
            .Select(route => route[(Merchants + "/{}").Length..])
            .ToList();
        Assert.Equal(14, taken.Count);
        Assert.Equal(taken.Order(), offered.Distinct().Order());
        Assert.Equal(Regex.Count(account, @"\bdecision\("), Decision().Count(account));     // the test has found them all
        Assert.Contains("const base = merchantPath(merchant.clientId);", account, StringComparison.Ordinal);
        Assert.Contains("businessItem(merchant, base),", account, StringComparison.Ordinal);
        Assert.Contains($"const merchantPath = (clientId) => '{Merchants}/' + clientId;", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatNeedsAVerifiedBusiness_IsOfferedOnlyWithOne()
    {
        var account = Function(await PageAsync(), "renderAccount");

        Assert.Contains("const verified = merchant.business?.status === 'Approved';", account, StringComparison.Ordinal);
        Assert.Contains("merchant.status === 'Onboarding' && verified ? decision('Activate',", account, StringComparison.Ordinal);
        Assert.Contains("merchant.status === 'Suspended' && verified ? decision('Resume',", account, StringComparison.Ordinal);
        Assert.Contains("verified || merchant.tier !== 'Standard' ? decision('Change the limits',", account, StringComparison.Ordinal);
        Assert.Contains("kept && !verified ? h('p', { class: 'help', text: 'Until its business is verified, it cannot be", account, StringComparison.Ordinal);
        Assert.Contains("note: merchant.business ? 'Its business is not checked again under the new name.' : null", account, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABusiness_IsOfferedTheDecisionsTheGatewayTakes_AndSaysWhyTheOthersAreMissing()
    {
        var business = Function(await PageAsync(), "businessItem");

        Assert.Contains($"const waits = business.status === '{BusinessCheckStatus.UnderReview}';", business, StringComparison.Ordinal);
        Assert.Contains($"const verified = business.status === '{BusinessCheckStatus.Approved}';", business, StringComparison.Ordinal);
        Assert.Contains("const canBeTakenBack = merchant.status !== 'Active' && merchant.tier === 'Standard';", business, StringComparison.Ordinal);
        foreach (var (when, decision, path) in new[]
        {
            ("waits && business.canBeApproved", "Approve", "approve"),
            ("waits", "Reject", "reject"),
            ("verified && canBeTakenBack", "Take the approval back", "revoke"),
        })
        {
            Assert.Contains($"\n        {when} ? decision('{decision}', base + '/business/' + business.checkId + '/{path}', {{", business, StringComparison.Ordinal);
        }

        Assert.Contains("waits && !business.canBeApproved ? h('p', { class: 'help', text: 'A business that is on a sanctions list, or whose owner is, cannot be", business, StringComparison.Ordinal);
        Assert.Contains("verified && !canBeTakenBack ? h('p', { class: 'help', text: 'To take the approval back, suspend the merchant and put it on the", business, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABusinessUnderAnotherName_StandsOut_AndTheListSaysWhoHasSentNone()
    {
        var page = await PageAsync();

        Assert.Contains(
            $"h('span', {{ class: 'badge' + (business.nameMatch === '{NameMatch.Matched}' ? '' : ' warn'), text: 'Name: ' + business.nameMatch.toLowerCase() }})",
            Function(page, "businessItem"),
            StringComparison.Ordinal);
        Assert.Contains(
            "merchant.business ? businessStanding(merchant.business) : merchant.keptIn === 'Settings' ? '–' : 'Not sent yet',",
            Function(page, "renderMerchants"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTile_SaysWhoNeedsSomebody()
    {
        var list = Function(await PageAsync(), "renderMerchants");

        // A business to decide about, and one that was verified without anybody looking, whose merchant still waits to be activated.
        Assert.Contains($"const toDecide = merchants.filter((merchant) => merchant.business === '{BusinessCheckStatus.UnderReview}').length;", list, StringComparison.Ordinal);
        Assert.Contains(
            $"const ready = merchants.filter((merchant) => merchant.status === '{MerchantStatus.Onboarding}' && merchant.business === '{BusinessCheckStatus.Approved}').length;",
            list,
            StringComparison.Ordinal);
        Assert.Contains("(toDecide === 1 ? ' business' : ' businesses') + ' to decide about' : null,", list, StringComparison.Ordinal);
        Assert.Contains("ready ? ready + ' ready to activate' : null, waiting > ready ? waiting - ready + ' not active yet' : null,", list, StringComparison.Ordinal);
        Assert.Contains("].filter(Boolean).join(', '), toDecide + ready > 0);", list, StringComparison.Ordinal);        // what makes the tile stand out
    }

    [Fact]
    public async Task AnAccount_IsShownFromWhatTheApiSays()
    {
        var kept = await KeptMerchants.ActiveAsync(factory);
        using var merchant = await KeptMerchantSignIns.SignedInAsync(factory, kept);
        foreach (var (path, url) in new[] { ("/v1/account/webhook", "https://globex.example/hooks"), ("/v1/account/return-url", "https://globex.example/thanks") })
        {
            using var set = await merchant.PutAsJsonAsync(new Uri(path, UriKind.Relative), new { url });
            set.EnsureSuccessStatusCode();
        }

        using var reviewer = await factory.SignInReviewerAsync();
        await ApiFlows.PostAsync<JsonElement>(reviewer, $"{Merchants}/{kept.Id}/invitation", new { reason = KeptMerchants.Why });
        var shown = await reviewer.GetFromJsonAsync<JsonElement>(new Uri($"{Merchants}/{kept.Id}", UriKind.Relative));
        var listed = (await reviewer.GetFromJsonAsync<JsonElement>(new Uri(Merchants, UriKind.Relative))).EnumerateArray().First();

        var page = await PageAsync();
        var account = Function(page, "renderAccount");
        AssertSaid(shown, account + Function(page, "nameField") + Function(page, "limitsField"), "merchant", atLeast: 14);
        var business = Function(page, "businessItem");
        AssertSaid(shown, business, "merchant", atLeast: 3);
        AssertSaid(shown.GetProperty("business"), business, "business", atLeast: 11);
        AssertSaid(shown.GetProperty("webhook"), account, "merchant.webhook", atLeast: 1);
        AssertSaid(shown.GetProperty("invitation"), account, "link", atLeast: 2);
        AssertSaid(shown.GetProperty("keys")[0], account, "key", atLeast: 8);
        AssertSaid(shown.GetProperty("history")[0], account, "action", atLeast: 6);
        AssertSaid(listed, Function(page, "renderMerchants"), "merchant", atLeast: 6);
        var terms = Function(page, "termsFields");
        AssertSaid(shown.GetProperty("ownFees"), terms, "ownFees", atLeast: 3);
        AssertSaid(shown.GetProperty("ownSchedule"), terms, "ownSchedule", atLeast: 3);
        AssertHas(shown, Taken(page, "function termsFields({", "}").Select(name => name.Replace(" = {", string.Empty, StringComparison.Ordinal)));
        AssertHas(shown.GetProperty("pricing"), Taken(page, "const priceWords = ({", "})"));
        AssertHas(shown.GetProperty("settlementSchedule"), Taken(page, "const payoutWords = ({", "})"));
    }

    [Fact]
    public async Task EveryStatusLimitAndStep_HasItsWords()
    {
        var page = await PageAsync();

        Assert.Equal(Enum.GetNames<MerchantStatus>().Order(), Keys(page, "standings"));
        Assert.Equal(Enum.GetNames<MerchantTier>().Order(), Keys(page, "limitNames"));
        Assert.Equal(Enum.GetNames<MerchantActionKind>().Order(), Keys(page, "merchantActionNames"));
        Assert.Equal(Enum.GetNames<BusinessCheckStatus>().Order(), Keys(page, "businessStandings"));
        Assert.Equal(Enum.GetNames<BusinessFinding>().Order(), Keys(page, "findingNames"));
    }

    [Theory]
    [InlineData("tea-house", true)]
    [InlineData("t42", true)]
    [InlineData("tea--house", true)]
    [InlineData("Tea-house", false)]
    [InlineData("tea house", false)]
    [InlineData("tea_house", false)]
    [InlineData("4tea", false)]
    [InlineData("-tea", false)]
    [InlineData("tea-", false)]
    public async Task TheForm_TakesTheIdsThatTheGatewayTakes(string clientId, bool isValid)
    {
        // The browser reads the pattern as a whole match, and its lengths apart from it.
        var id = Input(await PageAsync(), "open-id");

        Assert.Equal(isValid, MerchantIds.IsValid(clientId));
        Assert.Equal(isValid, Regex.IsMatch(clientId, $"^(?:{Attribute(id, "pattern")})$"));
        Assert.Equal(("3", "64"), (Attribute(id, "minlength"), Attribute(id, "maxlength")));
        Assert.True(MerchantIds.IsValid(new string('a', 64)) && !MerchantIds.IsValid(new string('a', 65)) && !MerchantIds.IsValid("aa"));
    }

    [Fact]
    public async Task TheForms_StopWhereTheRulesDo()
    {
        var page = await PageAsync();

        var name = MerchantIds.MaxNameLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(name, Attribute(Input(page, "open-name"), "maxlength"));
        Assert.Contains($"maxlength: '{name}', required: true, value: merchant.name", Function(page, "nameField"), StringComparison.Ordinal);
        Assert.Contains($"<textarea id=\"open-reason\" rows=\"3\" maxlength=\"{Merchant.MaxReasonLength}\" required>", page, StringComparison.Ordinal);
        Assert.Contains($"const reason = h('textarea', {{ rows: '3', maxlength: '{Merchant.MaxReasonLength}', required: true }});", Function(page, "decision"), StringComparison.Ordinal);
        var terms = Function(page, "termsFields");
        foreach (var fee in new[] { "fixedFee", "minimumFee" })
        {
            Assert.Contains($"const {fee} = number(ownFees.{fee}, '{PricingPolicy.MaximumFeeAmount:0}', '0.01');", terms, StringComparison.Ordinal);
        }

        Assert.Contains($"const delayDays = number(ownSchedule.delayDays, '{SettlementSchedule.MaximumDelayDays}', '1');", terms, StringComparison.Ordinal);
        Assert.Contains("ownFees.serviceFeeBasisPoints / 100, '99.99', '0.01');", terms, StringComparison.Ordinal);
        Assert.Empty(new MerchantFeeTerms(ServiceFeeBasisPoints: 9_999).Problems());
        Assert.NotEmpty(new MerchantFeeTerms(ServiceFeeBasisPoints: 10_000).Problems());
        Assert.Contains("serviceFeeBasisPoints: percent.value === '' ? null : Math.round(percent.value * 100)", terms, StringComparison.Ordinal);
        Assert.Equal(["Daily", "Immediate"], Enum.GetNames<SettlementMode>().Order());
        Assert.Contains("[['', 'The gateway’s rule'], ['Immediate', 'As soon as a payment is ready'], ['Daily', 'Once a day']]", terms, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheList_IsRefreshedWithTheRest_TogetherWithTheAccountBeingLookedAt()
    {
        var refresh = Function(await PageAsync(), "refresh");

        Assert.Contains("bankCredits, returnedCredits, merchants, account, people, person, cardMoney] = await Promise.all([", refresh, StringComparison.Ordinal);     // taken in the order they are asked for
        Assert.Contains(
            "api('/v1/review/bank-credits'), api('/v1/review/bank-credits/returned'),\n      api('/v1/review/merchants'), shownMerchant ? api(merchantPath(shownMerchant)) : null,\n      api(peoplePath), shownPerson",
            refresh,
            StringComparison.Ordinal);
        Assert.Contains("renderMerchants(merchants);\n    renderAccount(account);", refresh, StringComparison.Ordinal);
        Assert.StartsWith("if (merchant?.clientId !== shownMerchant) { return; }", Body(Function(await PageAsync(), "renderAccount")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignInLink_IsShownOnce_AndSigningOutForgetsEverythingOfAMerchant()
    {
        var page = await PageAsync();

        Assert.Contains("base + '/invitation', {\n            quiet: true, done: showLink,", page, StringComparison.Ordinal);
        Assert.Contains("const showLink = ({ link, merchant }) => showOnce(byId('merchant-link'), 'The sign-in link for ' + merchant.name, link,", page, StringComparison.Ordinal);
        Assert.Contains("onclick: () => box.remove()", Function(page, "showOnce"), StringComparison.Ordinal);
        Assert.Single(Regex.Matches(page, "'merchant-link'\\)"));                                  // nothing else writes there, so a refresh leaves it
        var signedOut = Function(page, "signedOut");
        Assert.Contains("'merchant-list', 'merchant-link', 'merchant-account', 'people-waiting', 'people-latest', 'person', 'card-money-list']) { byId(id).replaceChildren(); }", signedOut, StringComparison.Ordinal);
        Assert.Contains("shownMerchant = null;", signedOut, StringComparison.Ordinal);
        Assert.Contains("byId('open-form').reset();", signedOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePage_HoldsNoMerchant()
    {
        var kept = await KeptMerchants.OpenAsync(factory);

        var page = await PageAsync();

        Assert.DoesNotContain(kept.Id, page, StringComparison.Ordinal);
        Assert.DoesNotContain(KeptMerchant.Name, page, StringComparison.Ordinal);
        foreach (var id in new[] { "merchants", "count-merchants", "hint-merchants", "merchant-list", "merchant-error", "merchant-link", "merchant-account", "open-account", "open-form", "open-terms" })
        {
            Assert.Single(Regex.Matches(page, $" id=\"{id}\""));
        }

        Assert.Contains("class=\"tile\" href=\"#merchants\"", page, StringComparison.Ordinal);
    }

    private async Task<string> PageAsync()
    {
        using var browser = factory.CreateClient();
        return (await browser.GetStringAsync(new Uri("/review", UriKind.Relative))).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>One function of the page's script, from its name to the brace that closes it at the same depth.</summary>
    private static string Function(string page, string name)
    {
        var start = Regex.Match(page, $@"^  (?:async )?function {name}\(", RegexOptions.Multiline);
        Assert.True(start.Success, $"The page has no function called {name}.");
        return page[start.Index..(page.IndexOf("\n  }\n", start.Index, StringComparison.Ordinal) + 4)];
    }

    private static string Body(string function) => function[(function.IndexOf(") {\n", StringComparison.Ordinal) + 4)..].TrimStart();

    /// <summary>The names in one of the script's tables of words, in order.</summary>
    private static IEnumerable<string> Keys(string page, string table)
    {
        var start = page.IndexOf($"const {table} = {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The page has no table called {table}.");
        return Key().Matches(page[start..page.IndexOf("};", start, StringComparison.Ordinal)]).Select(match => match.Groups[1].Value).Order();
    }

    /// <summary>The names a function takes out of what it is given: "a, b" in "({ a, b })".</summary>
    private static string[] Taken(string page, string opening, string closing)
    {
        var start = page.IndexOf(opening, StringComparison.Ordinal) + opening.Length;
        Assert.True(start >= opening.Length, $"The page has nothing like {opening}");
        return page[start..page.IndexOf(closing, start, StringComparison.Ordinal)].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Whatever the code reads from <paramref name="variable"/> is in the API's answer, by that very name.</summary>
    private static void AssertSaid(JsonElement answer, string code, string variable, int atLeast)
    {
        var read = Regex.Matches(code, $@"(?<![\w.'/]){Regex.Escape(variable)}\.(\w+)").Select(match => match.Groups[1].Value).Distinct().ToList();
        Assert.True(read.Count >= atLeast, $"The test found only {string.Join(", ", read)} read from {variable}.");
        AssertHas(answer, read);
    }

    private static void AssertHas(JsonElement answer, IEnumerable<string> names) =>
        Assert.All(names, name => Assert.True(answer.TryGetProperty(name, out _), $"The API's answer has no {name}."));

    private static string Input(string page, string id) => Regex.Match(page, $"<input id=\"{id}\"[^>]*>").Value;

    private static string Attribute(string input, string name) => Regex.Match(input, $" {name}=\"([^\"]*)\"").Groups[1].Value;

    // decision('Suspend', base + '/suspend', …) and decision('Revoke', base + '/keys/' + key.keyId + '/revoke', …)
    [GeneratedRegex(@"\bdecision\([^,]+, base \+ '(?<start>[^']*)'(?: \+ [\w.]+ \+ '(?<end>[^']*)')?")]
    private static partial Regex Decision();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteParameter();

    [GeneratedRegex(@"\b([A-Z][A-Za-z]+): [\['‘]")]
    private static partial Regex Key();
}
