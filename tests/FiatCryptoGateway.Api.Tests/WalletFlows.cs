using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>What somebody with a wallet, and the staff who look at their papers, do over HTTP.</summary>
internal static partial class WalletFlows
{
    public const string SignUp = "/v1/wallet/sign-up";
    public const string SignIn = "/v1/wallet/sign-in";
    public const string Session = "/v1/wallet/session";
    public const string Wallet = "/v1/wallet";
    public const string Papers = "/v1/wallet/papers";
    public const string TopUps = "/v1/wallet/top-ups";
    public const string Pay = "/v1/sandbox/wallet/payments";
    public const string ThePin = "/v1/wallet/pin";
    public const string Phones = "/v1/wallet/phones";
    public const string OnPhone = "/v1/wallet/phones/session";
    public const string Password = "monsoon in the western ghats";
    public const string Pin = "908172";

    private static int _people;

    public static Uri At(string path) => new(path, UriKind.Relative);

    public static string NewEmail() => $"visitor-{Guid.NewGuid():N}@example.com";

    /// <summary>
    /// A passport that nobody else has. What the last digit says about the person is in <c>SandboxPeople</c>: 2 is nothing, and so is the 1 at
    /// the end of those that the app makes up. Nobody here is somebody from there that way.
    /// </summary>
    public static string NewPassport(char lastDigit = '2') => $"TEST{Interlocked.Increment(ref _people):D4}{lastDigit}";

    public static string CodeIn(WalletCodeSentResponse sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        return SixDigits().Match(sent.TestMail!.Text).Value;
    }

    /// <summary>The app, or a browser, with this token.</summary>
    public static HttpClient ClientWith(this WebApplicationFactory<Program> host, string token)
    {
        ArgumentNullException.ThrowIfNull(host);
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static Task<WalletSignedInResponse> SignUpForAWalletAsync(this WebApplicationFactory<Program> host, string email) =>
        host.EnterAsync(SignUp, email);

    public static Task<WalletSignedInResponse> SignInToTheWalletAsync(this WebApplicationFactory<Program> host, string email) =>
        host.EnterAsync(SignIn, email);

    /// <summary>Somebody who signed up, and whose passport and visa staff have approved. Their money may move.</summary>
    public static async Task<WalletSignedInResponse> SignUpAndBeApprovedAsync(
        this WebApplicationFactory<Program> host, string email, string? passport = null, string visa = "VISA00030")
    {
        var signedIn = await host.SignUpForAWalletAsync(email);
        using var app = host.ClientWith(signedIn.Token);
        await SendPapersAsync(app, passport ?? NewPassport(), visa);
        await host.DecideAsync(signedIn.Wallet.WalletId, "approve");
        return signedIn;
    }

    public static async Task<WalletPersonResponse> SendPapersAsync(HttpClient app, string passport, string visa = "VISA00030")
    {
        ArgumentNullException.ThrowIfNull(app);
        using var response = await app.PostAsJsonAsync(At(Papers), new { passportNumber = passport, visaNumber = visa });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WalletPersonResponse>())!;
    }

    /// <summary>They choose the PIN they pay with.</summary>
    public static async Task ChoosePinAsync(HttpClient app, string pin = Pin)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var response = await app.PutAsJsonAsync(At(ThePin), new { password = Password, pin });
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Their phone opens the wallet with the PIN alone from now on.</summary>
    public static async Task<WalletPhoneResponse> RememberPhoneAsync(HttpClient app)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var response = await app.PostAsync(At(Phones), content: null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WalletPhoneResponse>())!;
    }

    /// <summary>Staff approve, reject or revoke the papers that the person sent last.</summary>
    public static async Task<ReviewWalletPersonResponse> DecideAsync(
        this WebApplicationFactory<Program> host, Guid walletId, string decision, string reason = "Seen at the counter.")
    {
        using var staff = await host.SignInReviewerAsync();
        var person = (await staff.GetFromJsonAsync<ReviewWalletPersonResponse>(At(Person(walletId))))!;
        using var response = await staff.PostAsJsonAsync(At($"{Person(walletId)}/papers/{person.Papers[^1].CheckId}/{decision}"), new { reason });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ReviewWalletPersonResponse>())!;
    }

    /// <summary>Where staff see this person.</summary>
    public static string Person(Guid walletId) => $"/v1/review/wallets/people/{walletId}";

    /// <summary>Adds so many rupees, 500 at least, with a British card.</summary>
    public static Task AddByCardAsync(HttpClient app, string amount) => AddByCardAsync(app, "4000008260000000", "GBP", amount);

    /// <summary>Adds money with a card whose bank agrees at once.</summary>
    public static async Task AddByCardAsync(HttpClient app, string number, string currency, string amount) =>
        Assert.Equal("Added", (await GiveCardAsync(app, number, currency, amount)).Status);

    /// <summary>Asks what adding so much costs, agrees to it with this card, and returns how far it got.</summary>
    public static async Task<WalletTopUpResponse> GiveCardAsync(HttpClient app, string number, string currency, string amount)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var offering = await app.PostAsJsonAsync(At(TopUps), new { amount, currency });
        offering.EnsureSuccessStatusCode();
        var offer = (await offering.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
        using var paying = await app.PostAsJsonAsync(At($"{TopUps}/{offer.TopUpId}/card"), new WalletCardRequest(number, 12, 2029, "123"));
        paying.EnsureSuccessStatusCode();
        return (await paying.Content.ReadFromJsonAsync<WalletTopUpResponse>())!;
    }

    /// <summary>Asks what can go back to the cards, agrees to it, and returns how far it got.</summary>
    public static async Task<WalletSendBackResponse> SendBackAsync(HttpClient app)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var offering = await app.PostAsync(At("/v1/wallet/send-backs"), content: null);
        offering.EnsureSuccessStatusCode();
        var offer = (await offering.Content.ReadFromJsonAsync<WalletSendBackResponse>())!;
        using var agreeing = await app.PostAsync(At($"/v1/wallet/send-backs/{offer.OfferId}/confirm"), content: null);
        agreeing.EnsureSuccessStatusCode();
        return (await agreeing.Content.ReadFromJsonAsync<WalletSendBackResponse>())!;
    }

    public static async Task<HttpResponseMessage> MoveMoneyAsync(HttpClient app, string path, object body)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, At(path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await app.SendAsync(request);
    }

    private static async Task<WalletSignedInResponse> EnterAsync(this WebApplicationFactory<Program> host, string path, string email)
    {
        using var browser = host.CreateClient();
        using var asking = await browser.PostAsJsonAsync(At(path), new { email, password = Password });
        asking.EnsureSuccessStatusCode();
        var sent = (await asking.Content.ReadFromJsonAsync<WalletCodeSentResponse>())!;
        using var entering = await browser.PostAsJsonAsync(At(Session), new { ticket = sent.Ticket, code = CodeIn(sent) });
        entering.EnsureSuccessStatusCode();
        return (await entering.Content.ReadFromJsonAsync<WalletSignedInResponse>())!;
    }

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex SixDigits();
}
