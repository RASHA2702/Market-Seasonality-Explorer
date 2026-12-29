using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Application.Access;
using Microsoft.Playwright;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>The reviewers' console open in a browser.</summary>
internal sealed class ReviewerVisit(GatewayInChrome gateway, IPage page) : Visitor(page)
{
    private const string Account = "#merchant-account";
    private const string Person = "#person";

    public async Task OpenAsync()
    {
        await Page.GotoAsync(new Uri(gateway.Address, "/review").ToString());
        await ShowsAsync("#sign-in");
    }

    /// <summary>Signs in on the page. A code works once, so the gateway's clock moves on to the next one first.</summary>
    public async Task SignInAsync()
    {
        gateway.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        await At("#username").FillAsync(TestReviewer.Username);
        await At("#password").FillAsync(TestReviewer.Password);
        await At("#code").FillAsync(TestReviewer.Code(Totp.StepAt(gateway.Time.GetUtcNow())));
        await At("#sign-in-form button[type=submit]").ClickAsync();
        await ShowsAsync("#console");
    }

    /// <summary>Opens the account of a merchant in the list.</summary>
    public async Task ShowMerchantAsync(string name)
    {
        await At($"#merchant-list button[aria-label='Show {name}']").First.ClickAsync();
        await SaysAsync(Account, "Merchant ID");
    }

    /// <summary>Decides something about the merchant whose account is open. Every decision takes a reason.</summary>
    public Task DecideAsync(string decision, string reason) => DecideAsync(Account, decision, reason);

    /// <summary>Has the console read everything again.</summary>
    public async Task RefreshAsync()
    {
        await Page.EvaluateAsync("() => { document.getElementById('updated').textContent = ''; }");
        await At("#refresh").ClickAsync();
        await SaysAsync("#updated", "Updated ");
    }

    /// <summary>Asks for the person who signs in to a wallet with this address.</summary>
    public async Task LookForPersonAsync(string typed)
    {
        await At("#find-person").FillAsync(typed);
        await At("#find-person-form button[type=submit]").ClickAsync();
    }

    /// <summary>Finds the person who signs in to a wallet with this address, and has them shown.</summary>
    public async Task FindPersonAsync(string typed, string? email = null)
    {
        await LookForPersonAsync(typed);
        await SaysAsync(Person, email ?? typed);
    }

    /// <summary>Decides something about the person with a wallet who is shown.</summary>
    public Task DecideAboutPersonAsync(string decision, string reason) => DecideAsync(Person, decision, reason);

    private async Task DecideAsync(string where, string decision, string reason)
    {
        await At($"{where} .decisions button", decision).ClickAsync();
        await At($"{where} .decision-form textarea").FillAsync(reason);
        await At($"{where} .decision-form button[type=submit]").ClickAsync();
        await CountsAsync($"{where} .decision-form", 0);
    }
}
