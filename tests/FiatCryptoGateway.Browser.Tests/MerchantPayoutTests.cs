using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Domain.Settlement;
using FiatCryptoGateway.Sandbox;
using static Microsoft.Playwright.Assertions;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Where the merchant is paid, on its page: what is missing at first, adding and stopping wallets and accounts, and what staff decide.</summary>
public sealed class MerchantPayoutTests(GatewayInChrome chrome) : IClassFixture<GatewayInChrome>
{
    private const string Wallets = "#wallets-now";
    private const string Accounts = "#accounts-now";
    private const string Item = " .item";
    private const string ToDo = "#to-do-list li";
    private const string AnEthereumWallet = "0x2222222222222222222222222222222222222222";

    [Fact]
    public async Task WhatIsMissing_IsSaidOnHome_UntilItIsDone() => await chrome.VisitAsync(await KeptMerchants.OpenAsync(chrome.Host), async it =>
    {
        await StepAsync(it, 0, "Have your business verified Send its registration number. To do");
        await StepAsync(it, 1, "Say where you are paid Add a wallet, a bank account or a UPI address. To do");
        await StepAsync(it, 2, "Make an API key for your server Done");
        await StepAsync(it, 3, "Our staff activate your account They can once your business is verified. Waiting");
        await it.SaysAsync("#status-notice", "Not active yet. You can set everything up now. You can take payments once your business is verified and our staff have activated your account.");

        await it.At(ToDo + " a").Nth(1).ClickAsync(); // a wallet that staff have to look at does not count yet
        await it.ArrivedAsync("payouts");
        await AddWalletAsync(it, "ethereum", SandboxWalletScreening.HighRiskAddress);
        await it.CountsAsync(Wallets + Item, 1);
        await it.PressAsync("home");
        await StepAsync(it, 1, "Say where you are paid Our staff are looking at it. This page shows what they decide. Waiting");
        await it.StaffAsync($"settlement-wallets/{(await WalletsAsync(it))[0].WalletId}/approve");
        await it.RefreshAsync();
        await StepAsync(it, 1, "Say where you are paid Done");

        await it.At(ToDo + " a").Nth(2).ClickAsync(); // nor does a key that is revoked
        await it.ArrivedAsync("settings");
        await it.At("#key-list button", "Revoke").ClickAsync();
        await it.SaysAsync("#key-list .confirm", "Whatever uses this key stops working at once. You cannot bring the key back.");
        await it.At("#key-list .confirm .danger").ClickAsync();
        await it.ReadsAsync("#key-list", "You have no key in use.");
        await it.ReadsAsync("#revoked-title", "Revoked keys (1)");
        await it.PressAsync("home");
        await StepAsync(it, 2, "Make an API key for your server Your server creates the payments with it. To do");

        await it.At(ToDo + " a").First.ClickAsync();
        await it.ArrivedAsync("settings");
        await it.At("#business-number").FillAsync("TESTBIZ0001");
        await it.At("#business-form button[type=submit]").ClickAsync();
        await it.SaysAsync("#business-now", "Verified since ");
        await it.HidesAsync("#business-form");
        await it.At("#key-label").FillAsync("Shop server");
        await it.At("#key-form button[type=submit]").ClickAsync();
        await it.SaysAsync("#new-key", "Save it now, because it is not shown again.");
        await it.At("#new-key button", "I have saved it").ClickAsync();
        await it.ReadsAsync("#new-key", "");
        await it.PressAsync("home");
        await StepAsync(it, 0, "Have your business verified Done");
        await StepAsync(it, 2, "Make an API key for your server Done");
        await it.StaffAsync($"merchants/{it.Merchant.Kept.Id}/activate");
        await it.RefreshAsync();
        await it.HidesAsync("#to-do");
        await it.HidesAsync("#status-notice");
    });

    [Fact]
    public async Task AWallet_IsAddedOnEveryNetwork_AndWhatIsWrongWithOneIsSaid() => await chrome.VisitAsync(await KeptMerchants.OpenAsync(chrome.Host), async it =>
    {
        await it.PressAsync("payouts");
        await it.ReadsAsync(Wallets, "You have no wallet yet.");
        await it.ReadsAsync("#payouts-when", "You are paid for each payment as soon as it is ready.");
        await AddWalletAsync(it, "tron", AnEthereumWallet);
        await it.SaysAsync("#wallet-form .error", "Not a valid tron address.");
        await it.HoldsAsync("#wallet-address", AnEthereumWallet);
        await it.SaysAsync("#test-wallets", "This is a sandbox. Nothing is sent to a real wallet.");
        await it.CountsAsync("#test-wallet-list li", SandboxWalletScreening.TestWallets.Count);

        await AddWalletAsync(it, "ethereum", AnEthereumWallet, "Company wallet");
        await it.SaysAsync(Wallets + Item, new Regex($@"^Company wallet In use Stop using it {AnEthereumWallet} Ethereum\. Added .+\.$"));
        await it.HidesAsync("#wallet-form");
        await Expect(it.At(Wallets)).ToBeFocusedAsync(); // where the person goes on
        foreach (var (network, address, _) in SandboxWalletScreening.TestWallets.Take(4).Where(wallet => wallet.Network != "ethereum"))
        {
            var before = await it.At(Wallets + Item).CountAsync();
            await AddWalletAsync(it, network, address);
            await it.CountsAsync(Wallets + Item, before + 1);
        }

        await it.CountsAsync(Wallets + Item + " .badge.ok", 4);

        // Whoever adds another one, or comes back, starts anew.
        await it.At("#wallets-add summary").ClickAsync();
        await it.HoldsAsync("#wallet-address", "");
        await it.HoldsAsync("#wallet-label", "");
        await it.At("#wallet-address").FillAsync("0x123");
        await it.PressAsync("home");
        await it.PressAsync("payouts");
        await it.HidesAsync("#wallet-form");
        await it.HoldsAsync("#wallet-address", "");
    });

    [Fact]
    public Task WhatStaffDecide_IsShownWithoutTheReason_AndANewWalletTakesThePlaceOfTheOldOne() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("payouts");
        await AddWalletAsync(it, "ethereum", SandboxWalletScreening.HighRiskAddress);
        await it.CountsAsync(Wallets + Item, 2); // the one in use stays in use
        var waiting = (await it.TextsAsync(Wallets + Item))[0];
        Assert.Matches(@"^Ethereum Our staff are looking at it Stop using it 0x7e7e\w+ Added .+\. Our staff are looking at it\. This page shows what they decide\.$", waiting);

        await it.StaffAsync($"settlement-wallets/{await WaitingWalletAsync(it)}/reject");
        await it.RefreshAsync();
        await it.SaysAsync(Wallets, "Not accepted");
        Assert.Matches(@"^Ethereum Not accepted 0x7e7e\w+ Added .+\. Our staff decided against it\. Ask them if you do not know why\.$", (await it.TextsAsync(Wallets + Item))[0]);
        await it.CountsAsync(Wallets + Item + " button", 1); // there is nothing to stop about it
        Assert.DoesNotContain(MerchantVisit.StaffsReason, await it.TextAsync("#payouts-view"), StringComparison.Ordinal);

        await AddWalletAsync(it, "ethereum", SandboxWalletScreening.OutageAddress);
        await it.ReadsAsync("#wallets-old-title", "Wallets not used any more (1)");
        await it.StaffAsync($"settlement-wallets/{await WaitingWalletAsync(it)}/approve");
        await it.RefreshAsync();
        await it.ReadsAsync("#wallets-old-title", "Wallets not used any more (2)");
        await it.CountsAsync(Wallets + Item, 1);
        await it.SaysAsync(Wallets, "In use Stop using it 0xfa11");
        await it.At("#wallets-old-title").ClickAsync();
        await it.CountsAsync("#wallets-old-list .item:has-text('Replaced')", 1);
        await it.CountsAsync("#wallets-old-list .item:has-text('Not accepted')", 1);
        await it.CountsAsync("#wallets-old-list button", 0);
    });

    [Fact]
    public Task StoppingAWallet_SaysWhatItMeans_AndTakesAYes() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("payouts");
        await it.At(Wallets + " button", "Stop using it").ClickAsync();
        await it.SaysAsync(Wallets + " .confirm", "New payments that you are paid for on Ethereum are refused until another wallet of yours is in use there. "
            + "What you were due before is still sent to this one.");
        await it.At(Wallets + " .confirm .secondary").ClickAsync();
        await it.SaysAsync(Wallets, "In use");
        await Expect(it.At(Wallets + " button")).ToBeFocusedAsync();
        Assert.DoesNotContain(it.Asked, asked => asked.EndsWith("/disable", StringComparison.Ordinal));

        await it.LoseNextAnswerAsync("/v1/account/settlement/wallets/"); // said beside the button
        await it.At(Wallets + " button").ClickAsync();
        await it.At(Wallets + " .confirm .danger").ClickAsync();
        await it.ReadsAsync(Wallets + " .confirm .error", "The gateway could not be reached. Try again.");
        await it.RefreshAsync();
        await it.ReadsAsync(Wallets, "You have no wallet yet.");
        await it.ReadsAsync("#wallets-old-title", "Wallets not used any more (1)");
        await it.At("#wallets-old-title").ClickAsync();
        await it.SaysAsync("#wallets-old-list", "Ethereum Stopped");
    });

    [Fact]
    public Task AnAccount_IsShownByItsEndOnly_AndARefusalIsSaidInWords() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("payouts");
        await it.SaysAsync("#test-accounts", "This is a sandbox. Only the test accounts listed here can be added. Never enter a real one.");
        await it.At("#test-accounts summary").ClickAsync();
        await it.CountsAsync("#test-account-list li", SandboxBeneficiaries.All.Count);
        await it.SaysAsync("#test-accounts", SandboxBeneficiaries.TestIfsc);

        await AddBankAccountAsync(it, "123456789012");
        await it.SaysAsync("#bank-form .error", "test");
        Assert.DoesNotContain("123456789012", await it.TextAsync("#bank-form .error"), StringComparison.Ordinal);
        await AddBankAccountAsync(it, SandboxBeneficiaries.BankClosed);
        await it.SaysAsync("#bank-form .error", "could not be verified");
        await AddBankAccountAsync(it, SandboxBeneficiaries.BankOutage);
        await it.SaysAsync("#bank-form .error", new Regex("[Tt]ry again"));

        await AddBankAccountAsync(it, SandboxBeneficiaries.BankMatching, "Current account");
        await it.CountsAsync(Accounts + Item, 1);
        await Expect(it.At(Accounts)).ToBeFocusedAsync();
        await it.HidesAsync("#bank-form");
        Assert.Matches(@"^Current account In use Stop using it .*0001.* Bank account\. Added .+\.$", await it.TextAsync(Accounts + Item));
        Assert.DoesNotContain(SandboxBeneficiaries.BankMatching, await it.TextAsync("#accounts-now"), StringComparison.Ordinal);

        await it.At("#accounts-add summary", "Add a UPI address").ClickAsync();
        await it.At("#upi-address").FillAsync(SandboxBeneficiaries.UpiSimilar);
        await it.At("#upi-form button[type=submit]").ClickAsync();
        await it.CountsAsync(Accounts + Item, 2);
        var address = (await it.TextsAsync(Accounts + Item))[0];
        Assert.StartsWith("UPI address Our staff are looking at it", address, StringComparison.Ordinal);
        Assert.DoesNotContain(SandboxBeneficiaries.UpiSimilar, address, StringComparison.Ordinal);

        await it.At(Accounts + Item, "Current account").Locator("button").ClickAsync();
        await it.SaysAsync(Accounts + " .confirm", "Nothing is paid into it from then on. A payout meant for it waits until our staff send it to another bank account of yours.");
        await it.At(Accounts + " .confirm .danger").ClickAsync();
        await it.ReadsAsync("#accounts-old-title", "Accounts not used any more (1)");
        await it.CountsAsync(Accounts + Item, 1);
    });

    [Fact]
    public Task AnAccountThatWaits_SaysFromWhenItIsUsed_AndIsNeverUsedOnceItIsStopped() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("payouts");
        await AddBankAccountAsync(it, SandboxBeneficiaries.BankMatching);
        await it.CountsAsync(Accounts + Item, 1);
        await it.ChangeNextAnswerAsync("/v1/account/payout-destinations", accounts =>
        {
            accounts[0]!["status"] = "CoolingOff";
            accounts[0]!["usableFrom"] = it.Now.AddHours(24).ToString("O");
        });
        await it.RefreshAsync();
        await it.SaysAsync(Accounts + Item, new Regex(@"^Bank account Not used yet Stop using it .+ Added .+\. It is used from \d+ \w+ \d{4}, .+\.$"));
        await it.At(Accounts + " button").ClickAsync();
        await it.SaysAsync(Accounts + " .confirm", "It is then never used. Nothing else changes.");
    });

    [Fact]
    public Task ASuspendedMerchant_CanAddNothing_ButStillStopWhatItHas() => chrome.VisitAsync(async it =>
    {
        await it.PressAsync("settings");
        await it.At("#key-list button").ClickAsync(); // then a key would be missing
        await it.At("#key-list .confirm .danger").ClickAsync();
        await it.ReadsAsync("#key-list", "You have no key in use.");
        await it.PressAsync("home");
        await it.ShowsAsync("#to-do");
        await KeptMerchants.SuspendAsync(chrome.Host, it.Merchant.Kept);
        await it.RefreshAsync();
        await it.HidesAsync("#to-do"); // it could do nothing about it
        await it.SaysAsync("#status-notice", "Suspended. You cannot take new payments, make API keys, or add a wallet, an account or an address.");
        await it.PressAsync("payouts");
        await it.HidesAsync("#wallets-add");
        await it.HidesAsync("#accounts-add");
        await it.At(Wallets + " button").ClickAsync();
        await it.At(Wallets + " .confirm .danger").ClickAsync();
        await it.ReadsAsync(Wallets, "You have no wallet yet.");
        await it.PressAsync("settings");
        await it.HidesAsync("#key-form");
    });

    [Fact]
    public async Task WhoeverIsPaidOnceADay_IsToldWhenTheNextPayoutIsDue()
    {
        var merchant = await KeptMerchants.OpenAsync(chrome.Host, schedule: new MerchantScheduleTerms(SettlementMode.Daily, new TimeOnly(18, 0), 1));
        await KeptMerchants.VerifyBusinessAsync(chrome.Host, merchant);
        await KeptMerchants.Registry(chrome.Host).ActivateAsync(merchant.Id, TestReviewer.Username, KeptMerchants.Why, CancellationToken.None);
        await chrome.VisitAsync(merchant, async it =>
        {
            await it.PressAsync("payouts");
            await it.ReadsAsync("#payouts-when", "You are paid every day at 18:00 UTC, for what was ready by then, one day later.");
            await AddWalletAsync(it, "ethereum", merchant.Wallet);
            await it.CountsAsync(Wallets + Item, 1);
            var order = await it.Merchant.OrderAsync();
            await it.Merchant.PayAsync(order);
            await it.PressAsync("home");
            await it.SaysAsync("#home-money", new Regex(@"^Waiting to be paid out to you 115\.331843 USDC on Ethereum The next payout is due on \d+ Nov 2026, 11:30 pm\. You owe us Nothing$"));
            await it.PaymentAsync(order.OrderId);
            await it.ReadsAsync("#payment-view h1", "₹10,000.00 Accepted");
            await it.ReadsAsync("#payment-means", "You will be paid for this payment.");

            await it.ChangeNextAnswerAsync("/v1/account/balance", balance => balance["nextSettlementAt"] = it.Now.AddMinutes(-1).ToString("O"));
            await it.PressAsync("home");
            await it.SaysAsync("#home-money", "115.331843 USDC on Ethereum It is being sent. You owe us Nothing");
        });
    }

    private static Task StepAsync(MerchantVisit it, int step, string words) => Expect(it.At(ToDo).Nth(step)).ToHaveTextAsync(new Regex($"^{Regex.Escape(words).Replace(@"\ ", @"\s*", StringComparison.Ordinal)}$"), new() { UseInnerText = true });

    private static async Task AddWalletAsync(MerchantVisit it, string network, string address, string label = "")
    {
        if (!await it.At("#wallet-form").IsVisibleAsync())
        {
            await it.At("#wallets-add summary").ClickAsync();
        }

        await it.At("#wallet-network").SelectOptionAsync(network);
        await it.At("#wallet-address").FillAsync(address);
        await it.At("#wallet-label").FillAsync(label);
        await it.At("#wallet-form button[type=submit]").ClickAsync();
    }

    private static async Task AddBankAccountAsync(MerchantVisit it, string number, string label = "")
    {
        if (!await it.At("#bank-form").IsVisibleAsync())
        {
            await it.At("#accounts-add summary", "Add a bank account").ClickAsync();
        }

        await it.At("#bank-number").FillAsync(number);
        await it.At("#bank-ifsc").FillAsync(SandboxBeneficiaries.TestIfsc);
        await it.At("#bank-label").FillAsync(label);
        await it.At("#bank-form button[type=submit]").ClickAsync();
        await Expect(it.At("#bank-form button[type=submit]")).ToBeEnabledAsync();
    }

    private static async Task<SettlementWalletResponse[]> WalletsAsync(MerchantVisit it) =>
        (await it.Merchant.Server.GetFromJsonAsync<SettlementWalletResponse[]>("/v1/settlement/wallets"))!;

    private static async Task<Guid> WaitingWalletAsync(MerchantVisit it) => (await WalletsAsync(it)).Single(wallet => wallet.Status == "UnderReview").WalletId;
}
