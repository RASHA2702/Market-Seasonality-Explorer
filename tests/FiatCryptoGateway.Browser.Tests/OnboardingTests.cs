using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>
/// A new merchant, from the link that staff make to its first payment. Staff, the merchant and its customer each use a browser of their own,
/// and nobody changes a setting of the gateway.
/// </summary>
public sealed class OnboardingTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Id = "acme-books";
    private const string Name = "Acme Books";
    private const string ItsWallet = "0x2222222222222222222222222222222222222222";

    [Fact]
    public async Task ANewMerchant_TakesItsFirstPayment_WithoutAnyoneChangingASetting()
    {
        await using var desk = await chrome.BrowserAsync(desk: true);
        await using var phone = await chrome.BrowserAsync();
        await using var otherPhone = await chrome.BrowserAsync();
        var staff = new ReviewerVisit(chrome, await desk.NewPageAsync());
        using var merchant = new MerchantVisit(chrome, new KeptMerchant(Id, "it has none yet", Guid.Empty), await phone.NewPageAsync());
        var customer = new Visitor(await otherPhone.NewPageAsync());

        await staff.CheckAsync(() => merchant.CheckAsync(() => customer.CheckAsync(async () =>
        {
            // Staff open its account, and make the link.
            await staff.OpenAsync();
            await staff.SignInAsync();
            await staff.At("#open-account summary").ClickAsync();
            await staff.At("#open-id").FillAsync(Id);
            await staff.At("#open-name").FillAsync(Name);
            await staff.At("#open-reason").FillAsync("Agreement signed on 20 December.");
            await staff.At("#open-form button[type=submit]").ClickAsync();
            await staff.SaysAsync("#merchant-account", $"Merchant ID {Id}");
            await staff.DecideAsync("Make a sign-in link", "For the owner.");
            var link = new Uri(await staff.TextAsync("#merchant-link .secret"));
            await staff.At("#merchant-link button", "I have passed it on").ClickAsync();
            await staff.ReadsAsync("#merchant-link", "");

            // The merchant sets up its sign-in with it, and then everything that is missing.
            await merchant.OpenAsync(link);
            await merchant.SaysAsync("#set-up", $"For {Name}.");
            await merchant.SetUpAsync();
            await merchant.CountsAsync("#to-do-list li:has-text('Done')", 0);
            await merchant.PressAsync("settings");
            await merchant.At("#business-number").FillAsync(SandboxBusinesses.Clean);
            await merchant.At("#business-form button[type=submit]").ClickAsync();
            await merchant.SaysAsync("#business-now", "Verified since ");
            await merchant.At("#key-label").FillAsync("Shop server");
            await merchant.At("#key-form button[type=submit]").ClickAsync();
            var key = await merchant.TextAsync("#new-key .secret");
            await merchant.PressAsync("payouts");
            await merchant.At("#wallets-add summary").ClickAsync();
            await merchant.At("#wallet-network").SelectOptionAsync("ethereum");
            await merchant.At("#wallet-address").FillAsync(ItsWallet);
            await merchant.At("#wallet-form button[type=submit]").ClickAsync();
            await merchant.SaysAsync("#wallets-now", "In use");
            await merchant.PressAsync("home");
            await merchant.SaysAsync("#to-do-list li:last-child", new Regex("^Our staff activate your account .+ Waiting$"));
            await merchant.CountsAsync("#to-do-list li:has-text('Done')", 3);

            // Staff are told that it is ready, and activate it.
            await staff.At("#refresh").ClickAsync();
            await staff.SaysAsync("#hint-merchants", "1 ready to activate");
            await staff.SaysAsync("#merchant-account", "Signs in Since ");
            await staff.DecideAsync("Activate", "Everything is there.");
            await staff.SaysAsync("#merchant-account .account-title", $"{Name} Active");

            // Its server asks for a payment, and a customer pays it.
            using var server = new KeptMerchant(Id, key, Guid.Empty).Client(chrome.Host);
            var order = await ApiFlows.CreateOrderAsync(server, wallet: ItsWallet);
            await customer.Page.GotoAsync(order.CheckoutUrl!.ToString());
            await customer.ReadsAsync("h1", Name);
            await customer.ReadsAsync(".amount", "₹10,000.00");
            await customer.At("#card-number").FillAsync("4111 1111 1111 1111");
            await customer.At("#card-expiry").FillAsync("12/28");
            await customer.At("#card-code").FillAsync("737");
            await customer.At("form:has(#card-number) button").ClickAsync();
            await customer.SaysAsync("main", "Payment received");
            Assert.Equal("Completed", (await ApiFlows.PostAsync<OrderResponse>(server, $"/v1/sandbox/orders/{order.OrderId}/confirm", new { })).Status);

            // The merchant sees it, and everybody what the others have done.
            await merchant.RefreshAsync();
            await merchant.HidesAsync("#to-do");
            await merchant.CountsAsync("#home-payments li", 1);
            await merchant.At("#home-payments a").ClickAsync();
            await merchant.ArrivedAsync("payment");
            await merchant.ReadsAsync("#payment-view h1", "₹10,000.00 Paid out");
            await merchant.SaysAsync("#payment-facts", $"Your wallet {ItsWallet}");
            await staff.At("#refresh").ClickAsync();
            await staff.At("#merchant-account summary", "History").ClickAsync();
            Assert.Equal(
                ["Account opened", "Sign-in link made", "Sign-in set up", "Business sent", "API key made", "Activated"],
                await staff.TextsAsync("#merchant-account details:has(summary:has-text('History')) tbody td:nth-child(2)"));
        })));
    }
}
