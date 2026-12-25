using System.Net;
using FiatCryptoGateway.Api.Tests;
using FiatCryptoGateway.Application.Access;
using Microsoft.Playwright;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>A merchant's page open in a browser, and the merchant whose page it is.</summary>
internal sealed class MerchantVisit : Visitor, IDisposable
{
    private readonly GatewayInChrome _gateway;
    private readonly KeptMerchant _merchant;
    private string _authenticatorKey = "";
    private string _session = "";

    public MerchantVisit(GatewayInChrome gateway, KeptMerchant merchant, IPage page)
        : base(page)
    {
        (_gateway, _merchant) = (gateway, merchant);
        Merchant = new SignedInMerchant(gateway.Host, merchant, merchant.Client(gateway.Host), KeptMerchantSignIns.Browser(gateway.Host, "not signed in"));
        page.Request += (_, request) =>
        {
            if (request.Headers.TryGetValue("authorization", out var value))
            {
                _session = value["Bearer ".Length..];
            }
        };
    }

    /// <summary>The merchant's server, and the customers that pay it.</summary>
    public SignedInMerchant Merchant { get; }

    /// <summary>The end of the page's address, which says what is shown.</summary>
    public string Place => new Uri(Page.Url).Fragment;

    public void Dispose() => Merchant.Dispose();

    /// <summary>Opens the link staff made.</summary>
    public async Task OpenAsync(Uri link)
    {
        await Page.GotoAsync(link.ToString());
        await ShowsAsync("#set-up");
        _authenticatorKey = (await TextAsync("#authenticator-key")).Replace(" ", "", StringComparison.Ordinal);
    }

    /// <summary>Sets the sign-in up on the page, after which Home is shown.</summary>
    public async Task SetUpAsync()
    {
        await At("#new-password").FillAsync(KeptMerchantSignIns.Password);
        await At("#repeat-password").FillAsync(KeptMerchantSignIns.Password);
        await At("#set-up-code").FillAsync(Code());
        await At("#set-up-form button[type=submit]").ClickAsync();
        await ArrivedAsync("home");
    }

    /// <summary>Signs in on the page. A code works once, so the gateway's clock moves on to the next one first.</summary>
    public async Task SignInAsync(string password = KeptMerchantSignIns.Password, string? code = null)
    {
        _gateway.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        await At("#client-id").FillAsync(_merchant.Id);
        await At("#password").FillAsync(password);
        await At("#code").FillAsync(code ?? Code());
        await At("#sign-in-form button[type=submit]").ClickAsync();
    }

    /// <summary>What the merchant's authenticator app shows now.</summary>
    public string Code() => Totp.Code(Base32.TryDecode(_authenticatorKey), Totp.StepAt(_gateway.Time.GetUtcNow()));

    /// <summary>A code its authenticator app does not show.</summary>
    public string WrongCode() => Code() == "123456" ? "654321" : "123456";

    /// <summary>Goes to a place through the address, as a link on the page does, and waits until it is shown.</summary>
    public async Task GoAsync(string place, string view)
    {
        await StartGoingAsync(place);
        await ArrivedAsync(view);
    }

    /// <summary>Goes there without waiting for what the gateway answers.</summary>
    public Task StartGoingAsync(string place) => Page.EvaluateAsync(
        """
        place => new Promise((done) => {
          if (location.hash === place) { done(); return; }
          addEventListener('hashchange', () => done(), { once: true });
          location.hash = place;
        })
        """, place);

    public Task PaymentAsync(Guid id) => GoAsync($"#payments/{id}", "payment");

    /// <summary>Waits until this view is shown, and nothing is on its way any more.</summary>
    public Task ArrivedAsync(string view) => Page.WaitForFunctionAsync(
        "view => !document.getElementById('shown').inert && !document.getElementById(view + '-view').hidden", view);

    /// <summary>Presses a link in the navigation, and waits for the place it leads to.</summary>
    public async Task PressAsync(string name)
    {
        await At($"#views a[href='#{name}']").ClickAsync();
        await ArrivedAsync(name);
    }

    /// <summary>Presses Refresh, and waits until the gateway has answered.</summary>
    public async Task RefreshAsync()
    {
        await Page.RunAndWaitForResponseAsync(() => At("#refresh").ClickAsync(), response => PathOf(response.Url) == SignedInMerchant.Account);
        await WaitAsync(100);
    }

    /// <summary>Time passes, for the gateway and in the browser.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        _gateway.Time.Advance(time);
        await Page.Clock.FastForwardAsync((long)time.TotalMilliseconds);
    }

    /// <summary>Whether the gateway still knows the session the page has, or had last.</summary>
    public async Task<bool> SessionIsOpenAsync()
    {
        using var client = KeptMerchantSignIns.Browser(_gateway.Host, _session);
        using var response = await client.GetAsync(new Uri(SignedInMerchant.Account, UriKind.Relative));
        return response.StatusCode == HttpStatusCode.OK;
    }

    /// <summary>Ends the session the page has without the page being told, as the gateway may at any time.</summary>
    public async Task EndSessionAsync()
    {
        using var client = KeptMerchantSignIns.Browser(_gateway.Host, _session);
        using var response = await client.PostAsync(new Uri($"{SignedInMerchant.Account}/sign-out", UriKind.Relative), null);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Everything that can still be found in the page, seen or not: its words, what is in its fields, and its title. What is the same for every
    /// merchant is left out.</summary>
    public Task<string> LeftAsync() => Page.EvaluateAsync<string>(
        """
        () => {
          const copy = document.body.cloneNode(true);
          copy.querySelectorAll('script, .test, #wallet-network').forEach((part) => part.remove());
          const fields = [...document.querySelectorAll('input, textarea')].map((field) => field.value);
          return [copy.textContent, ...fields, document.title].join('\n').replace(/\s+/g, ' ');
        }
        """);
}
