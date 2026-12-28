using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Application.Access;
using Microsoft.Playwright;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>The reviewers' console open in a browser.</summary>
internal sealed class ReviewerVisit(GatewayInChrome gateway, IPage page) : Visitor(page)
{
    private const string Account = "#merchant-account";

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
    public async Task DecideAsync(string decision, string reason)
    {
        await At($"{Account} .decisions button", decision).ClickAsync();
        await At($"{Account} .decision-form textarea").FillAsync(reason);
        await At($"{Account} .decision-form button[type=submit]").ClickAsync();
        await CountsAsync($"{Account} .decision-form", 0);
    }
}
