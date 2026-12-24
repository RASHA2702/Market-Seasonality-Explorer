using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Merchants;
using Net.Codecrete.QrCodeGenerator;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>A merchant's sign-in: its ID, its password and the current 6-digit code from its authenticator app.</summary>
public sealed record MerchantSignInRequest(string? ClientId, string? Password, string? Code);

/// <summary>What comes after the <c>#</c> of the link staff made.</summary>
public sealed record MerchantInvitationRequest(string? Invitation);

/// <summary>
/// The password a merchant chose, the authenticator key that came with the invitation, and the code its app shows for that key.
/// </summary>
public sealed record AcceptMerchantInvitationRequest(string? Invitation, string? Password, string? AuthenticatorKey, string? Code);

/// <summary>
/// A QR code: <c>Size</c> modules wide and high, and the dark ones as an SVG path in a square of that size. The quiet zone around it is
/// for whoever draws it.
/// </summary>
public sealed record QrCodeResponse(int Size, string Path)
{
    public static QrCodeResponse For(string text)
    {
        var code = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        return new QrCodeResponse(code.Size, code.ToGraphicsPath());
    }
}

/// <summary>
/// What a merchant sets up its sign-in with. The authenticator key is another one each time the link is opened: scan the QR code, or
/// type the key into the app, and send it back with a code. <c>ReplacesSignIn</c> says that the merchant signs in with something already,
/// which stops working then.
/// </summary>
public sealed record MerchantInvitationResponse(
    string ClientId,
    string Name,
    DateTimeOffset ExpiresAt,
    bool ReplacesSignIn,
    string AuthenticatorKey,
    string AuthenticatorLink,
    QrCodeResponse AuthenticatorQrCode)
{
    public static MerchantInvitationResponse From(InvitedMerchant invited)
    {
        ArgumentNullException.ThrowIfNull(invited);
        return new MerchantInvitationResponse(
            invited.ClientId,
            invited.Name,
            invited.ExpiresAt,
            invited.ReplacesSignIn,
            invited.AuthenticatorKey,
            invited.AuthenticatorLink,
            QrCodeResponse.For(invited.AuthenticatorLink));
    }
}

public sealed record SignedInMerchantResponse(string ClientId, string Name);

/// <summary>
/// Sign-ins that failed. One with the right password may be a mistyped code, or someone who knows the password; wrong passwords are
/// what anyone can try.
/// </summary>
public sealed record FailedSignInsResponse(int WithRightPassword, int WithWrongPassword);

/// <summary>
/// The session token to send as <c>Authorization: Bearer</c>, when the session ends at the latest, after how many idle minutes it ends
/// sooner, and the sign-in before this one with the failures since, so that a merchant notices someone else trying.
/// </summary>
public sealed record MerchantSignInResponse(
    string Token,
    DateTimeOffset ExpiresAt,
    int IdleMinutes,
    SignedInMerchantResponse Merchant,
    DateTimeOffset? PreviousSignInAt,
    FailedSignInsResponse FailedSincePrevious)
{
    public static MerchantSignInResponse From(AccessSignIn signIn, int idleMinutes)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        return new MerchantSignInResponse(
            signIn.Token,
            signIn.Identity.ExpiresAt,
            idleMinutes,
            new SignedInMerchantResponse(signIn.Identity.Account, signIn.Identity.DisplayName),
            signIn.History.PreviousSignInAt,
            new FailedSignInsResponse(signIn.History.FailedAttempts, signIn.History.WrongPasswords));
    }
}

/// <summary>
/// A merchant's own account, as whoever signed in for it sees it. The merchant sends its business to be verified (<c>Business</c>), and
/// sets where its notifications go (<c>Webhook</c>) and where the checkout sends its customers back to (<c>ReturnUrl</c>), each null when
/// there is none. Staff set the rest.
/// </summary>
public sealed record OwnMerchantResponse(
    string ClientId,
    string Name,
    string Status,
    string Tier,
    DateTimeOffset OpenedAt,
    PricingResponse Pricing,
    SettlementScheduleResponse SettlementSchedule,
    MerchantBusinessResponse? Business,
    MerchantWebhookResponse? Webhook,
    string? ReturnUrl);

/// <summary>A link that was made and not used, replaced or taken back. After <c>ExpiresAt</c> it does not work.</summary>
public sealed record ReviewMerchantInvitationResponse(DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset ExpiresAt)
{
    public static ReviewMerchantInvitationResponse? From(MerchantInvitation? invitation) =>
        invitation is null ? null : new ReviewMerchantInvitationResponse(invitation.CreatedAt, invitation.CreatedBy, invitation.ExpiresAt);
}

/// <summary>The link for the merchant, shown this once, and the merchant as it is now.</summary>
public sealed record InviteMerchantResponse(Uri Link, ReviewMerchantResponse Merchant);
