using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Sandbox;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Every page fits the screens people have, from a desk to a small phone, and can be read on them, in light and in dark colours.</summary>
public sealed class LooksTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string AVisaWithACode = "4242 4242 4242 4242";
    private const string ALongName = "www.theshopwithaverylongwebaddress.example.com"; // nothing in it to break it at on a small screen

    [Fact]
    public Task TheMerchantsPage_LooksRight_WhereverSomebodyGoes() => chrome.VisitAsync(async it =>
    {
        await NameAsync(it.Merchant.Kept);
        var unpaid = await it.Merchant.OrderAsync();
        var refunded = await it.Merchant.PaidOrderAsync();
        var disputed = await it.Merchant.PaidOrderAsync("12000.00");
        var crypto = await it.Merchant.PaidInCryptoAsync();
        await it.Merchant.RefundAsync(refunded.OrderId, 1250.5m);
        await it.Merchant.DisputedAsync(disputed.OrderId, 2500m, "notReceived");
        await ApiFlows.PostAsync<SettlementWalletResponse>(it.Merchant.Server, "/v1/settlement/wallets",
            new { network = "polygon", address = SandboxWalletScreening.HighRiskAddress, label = ALongName });
        await ApiFlows.PostAsync<object>(it.Merchant.Server, "/v1/payout-destinations",
            new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankSimilar, ifsc = SandboxBeneficiaries.TestIfsc, label = "Current account" });
        foreach (var (place, view) in new (string, string)[]
        {
            ("#home", "home"), ("#payments", "payments"), ($"#payments/{unpaid.OrderId}", "payment"), ($"#payments/{refunded.OrderId}", "payment"),
            ($"#payments/{disputed.OrderId}", "payment"), ($"#payments/{crypto.PaymentId}", "payment"), ("#refunds", "refunds"), ("#disputes", "disputes"),
            ("#payouts", "payouts"), ("#statement", "statement"), ("#settings", "settings"),
        })
        {
            await it.GoAsync(place, view);
            await it.LooksRightAsync(place);
        }

        await it.At("#key-list button").First.ClickAsync();
        await it.ShowsAsync("#key-list .confirm");
        await it.At("#key-form button[type=submit]").ClickAsync();
        await it.ShowsAsync("#new-key .secret");
        await it.LooksRightAsync("What is asked once more, and a key that is shown once,");
        await KeptMerchants.SuspendAsync(chrome.Host, it.Merchant.Kept);
        await it.RefreshAsync();
        await it.PressAsync("home");
        await it.LooksRightAsync("What a suspended merchant sees");
    });

    [Fact]
    public async Task TheMerchantsPage_LooksRight_BeforeSomebodyIsSignedIn()
    {
        var merchant = await NameAsync(await KeptMerchants.OpenAsync(chrome.Host));
        var link = await KeptMerchantSignIns.InvitedAsync(chrome.Host, merchant);
        await chrome.VisitAsync(merchant, async it =>
        {
            await it.LooksRightAsync("Setting up the sign-in");
            await it.SetUpAsync();
            await it.LooksRightAsync("What a new merchant sees");
            await it.At("#sign-out").ClickAsync();
            await it.ShowsAsync("#sign-in");
            await it.SignInAsync(code: it.WrongCode());
            await it.ShowsAsync("#sign-in-form .error");
            await it.LooksRightAsync("Signing in");
            await it.Page.GotoAsync(link.ToString()); // it stopped working when the next one was made
            await it.ShowsAsync("#link-problem");
            await it.LooksRightAsync("A link that does not work");
        }, setUp: false);
    }

    [Fact]
    public async Task TheReviewersConsole_LooksRight_WithSomethingInEverySection()
    {
        var kept = await NameAsync(await KeptMerchants.ActiveAsync(chrome.Host));
        using var merchant = new SignedInMerchant(chrome.Host, kept, kept.Client(chrome.Host), KeptMerchantSignIns.Browser(chrome.Host, "nobody"));
        await merchant.PayAsync(await merchant.OrderAsync("20000.00")); // staff look at payments of this size
        var disputed = await merchant.PaidOrderAsync("6000.00");
        await merchant.DisputedAsync(disputed.OrderId, 2500m, "notReceived");
        await ApiFlows.PostAsync<SettlementWalletResponse>(merchant.Server, "/v1/settlement/wallets",
            new { network = "polygon", address = SandboxWalletScreening.HighRiskAddress, label = ALongName });
        await ApiFlows.PostAsync<object>(merchant.Server, "/v1/payout-destinations",
            new { kind = "BankAccount", accountNumber = SandboxBeneficiaries.BankSimilar, ifsc = SandboxBeneficiaries.TestIfsc, label = "Current account" });
        var visitor = WalletFlows.NewEmail();
        var signedUp = await chrome.Host.SignUpForAWalletAsync(visitor);
        using var app = chrome.Host.ClientWith(signedUp.Token);
        await WalletFlows.SendPapersAsync(app, "TEST30018");
        await chrome.Host.DecideAsync(signedUp.Wallet.WalletId, "reject", "The photo shows somebody else.");
        await WalletFlows.SendPapersAsync(app, "TEST30026");

        await using var browser = await chrome.BrowserAsync(desk: true);
        var it = new ReviewerVisit(chrome, await browser.NewPageAsync());
        await it.CheckAsync(async () =>
        {
            await it.OpenAsync();
            await it.LooksRightAsync("Signing in as a reviewer");
            await it.SignInAsync();
            await it.ReadsAsync("#count-held", "1");
            await it.ShowMerchantAsync(ALongName);
            await it.At("#merchant-account button", "Suspend").First.ClickAsync();
            await it.FindPersonAsync(visitor);
            await it.DecideAboutPersonAsync("Freeze the wallet", "Until it is clear whose passport this is.");
            await it.At("#person button", "Approve").ClickAsync();
            await it.LooksRightAsync("The console");
        });
    }

    [Fact]
    public async Task ThePageACustomerPaysOn_LooksRight_AtEveryStep()
    {
        var kept = await NameAsync(await KeptMerchants.ActiveAsync(chrome.Host));
        using var merchant = new SignedInMerchant(chrome.Host, kept, kept.Client(chrome.Host), KeptMerchantSignIns.Browser(chrome.Host, "nobody"));
        await using var browser = await chrome.BrowserAsync();
        var it = new Visitor(await browser.NewPageAsync());
        await it.CheckAsync(async () =>
        {
            var order = await merchant.OrderAsync();
            await it.Page.GotoAsync(order.CheckoutUrl!.ToString());
            await it.LooksRightAsync("Choosing how to pay");
            await it.At("#upi-address").FillAsync("insufficient@sandbox");
            await TryAsync("form:has(#upi-address) button");
            await it.SaysAsync("main", "Approve the request in your UPI app");
            await it.LooksRightAsync("Paying with UPI");
            await it.At("button", "Approve (sandbox)").ClickAsync();
            await it.ShowsAsync(".notice");
            await it.LooksRightAsync("A payment that was declined");
            await it.At("#bank").SelectOptionAsync("sandbox-bank");
            await TryAsync("form:has(#bank) button");
            await it.SaysAsync("main", "Approve the payment at your bank");
            await it.LooksRightAsync("Paying with netbanking");
            await it.At("button", "Decline at the bank (sandbox)").ClickAsync();
            await it.SaysAsync(".notice", "You declined the request");
            await TryAsync("form:has([value=bank_transfer]) button");
            await it.SaysAsync("main", "This account is for this payment only.");
            await it.LooksRightAsync("Paying by bank transfer");
            await it.At("#card-number").FillAsync(AVisaWithACode);
            await it.At("#card-expiry").FillAsync("12/28");
            await it.At("#card-code").FillAsync("737");
            await TryAsync("form:has(#card-number) button");
            await it.ShowsAsync("#otp");
            await it.LooksRightAsync("Entering the code from the bank");
            await it.At("#otp").FillAsync(SandboxTestInstruments.Otp);
            await it.At("button", "Confirm payment").ClickAsync();
            await it.SaysAsync("main", "Payment received");
            await it.LooksRightAsync("A payment that was received");

            var crypto = await merchant.AskedInCryptoAsync();
            await it.Page.GotoAsync(crypto.CheckoutUrl!.ToString());
            await it.LooksRightAsync("Paying in crypto");
            await it.At("#scenario").SelectOptionAsync("unconfirmed");
            await it.At("form:has(#scenario) button").ClickAsync();
            await it.SaysAsync("main", "Waiting for the network");
            await it.LooksRightAsync("Waiting for the network");
            await it.Page.GotoAsync(new Uri(chrome.Address, "/checkout/no-such-link").ToString());
            await it.SaysAsync("main", "Payment link not found");
            await it.LooksRightAsync("A link that leads nowhere");
        });

        // A second after the try before, so that it is the latest one.
        Task TryAsync(string button)
        {
            chrome.Time.Advance(TimeSpan.FromSeconds(1));
            return it.At(button).ClickAsync();
        }
    }

    /// <summary>Gives the merchant the long name.</summary>
    private async Task<KeptMerchant> NameAsync(KeptMerchant merchant)
    {
        await KeptMerchants.Registry(chrome.Host).RenameAsync(merchant.Id, ALongName, TestReviewer.Username, KeptMerchants.Why, CancellationToken.None);
        return merchant;
    }
}
