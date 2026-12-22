using FiatCryptoGateway.Api.Pages;
using FiatCryptoGateway.Application.Configuration;
using FiatCryptoGateway.Application.Reconciliation;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Review;

public sealed class ReviewConsoleOptions
{
    public const string SectionName = "Gateway:Review";

    /// <summary>Serve the compliance console at <c>/review</c>. In production, consider serving it only on an internal network.</summary>
    public bool ConsoleEnabled { get; set; } = true;
}

/// <summary>
/// The compliance officer's console: one page where a reviewer signs in with a username, a password and an
/// authenticator code, then works through the reviewer API. The session token stays in the page's memory (no cookie,
/// so no cross-site request forgery, and nothing left behind when the page closes). The page itself holds no data;
/// everything comes from the API under the reviewer's session.
/// </summary>
public static class ReviewConsole
{
    private static readonly EmbeddedPage Page = new("ReviewConsole.html");

    public static IEndpointRouteBuilder MapReviewConsole(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/review", Show);
        return app;
    }

    private static IResult Show(
        HttpContext http,
        IOptions<ReviewConsoleOptions> options,
        IOptions<ReconciliationOptions> reconciliation,
        IOptions<GatewaySafetyOptions> safety) =>
        options.Value.ConsoleEnabled
            ? Page.Show(
                http.Response,
                ("__TIME_ZONE__", reconciliation.Value.TimeZone),
                ("__SANDBOX__", safety.Value.Mode == GatewayMode.Sandbox ? "true" : "false"))
            : Results.NotFound();
}
