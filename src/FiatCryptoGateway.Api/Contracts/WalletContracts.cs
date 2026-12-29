using System.Globalization;
using System.Text.Json.Serialization;
using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Wallets;
using FiatCryptoGateway.Domain.Wallets;

namespace FiatCryptoGateway.Api.Contracts;

/// <summary>Test money to add to the wallet.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddWalletMoneyRequest(decimal? Amount);

/// <summary>A payment to a pretend shop.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletPaymentRequest(string? Shop, decimal? Amount);

/// <summary>What someone signs up or signs in with. A code is mailed to <c>Email</c>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletSignInRequest(string? Email, string? Password);

/// <summary>
/// A code was mailed to <c>SentTo</c> and works until <c>ExpiresAt</c>. Send it back with <c>Ticket</c>. The sandbox mails nothing: there the
/// mail is <c>TestMail</c>. Everywhere else that is null.
/// </summary>
public sealed record WalletCodeSentResponse(string Ticket, string SentTo, DateTimeOffset ExpiresAt, WalletMailResponse? TestMail)
{
    public static WalletCodeSentResponse From(WalletCodeSent sent)
    {
        ArgumentNullException.ThrowIfNull(sent);
        return new WalletCodeSentResponse(
            sent.Ticket, sent.SentTo, sent.ExpiresAt, sent.TestMail is { } mail ? new WalletMailResponse(mail.To, mail.Subject, mail.Text) : null);
    }
}

/// <summary>A mail that the sandbox would have sent.</summary>
public sealed record WalletMailResponse(string To, string Subject, string Text);

/// <summary>The code from the mail, and the ticket that came when it was sent.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletCodeRequest(string? Ticket, string? Code);

/// <summary>
/// Signed in. <c>Token</c> opens the wallet until <c>ExpiresAt</c>, or until nothing was asked with it for <c>IdleMinutes</c>; it is shown here
/// only, so the app has to keep it.
/// </summary>
public sealed record WalletSignedInResponse(string Token, DateTimeOffset ExpiresAt, int IdleMinutes, WalletResponse Wallet)
{
    public static WalletSignedInResponse From(AccessSignIn signIn, int idleMinutes, WalletView wallet, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        return new WalletSignedInResponse(signIn.Token, signIn.Identity.ExpiresAt, idleMinutes, WalletResponse.From(wallet, now));
    }
}

/// <summary>The number of a passport, and the number of the visa in it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletPapersRequest(string? PassportNumber, string? VisaNumber);

/// <summary>
/// Whoever signed up for the wallet, and whether their money may move. <c>Status</c> is <c>NoPapers</c> until they send the numbers of their
/// passport and visa, <c>UnderReview</c> while staff look at those, <c>NotAccepted</c> when they have to send others, <c>Approved</c>, and
/// <c>VisaOver</c> when the visa that was approved has ended. Money moves while it is <c>Approved</c> and nobody froze the wallet.
/// <para>
/// Of the numbers that were sent last there are only the last characters. Whose they are and until when the visa runs is there once staff have
/// approved them: nobody learns that by typing somebody else's numbers. What was found, and why staff decided as they did, is never here.
/// </para>
/// </summary>
public sealed record WalletPersonResponse(
    string Email,
    string Status,
    string? Passport,
    string? Visa,
    DateTimeOffset? PapersSentAt,
    string? Name,
    DateOnly? VisaUntil,
    DateTimeOffset? FrozenByYouAt,
    DateTimeOffset? FrozenByUsAt)
{
    public static WalletPersonResponse From(WalletHolder holder, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holder);
        var papers = holder.LatestPapers;
        var approved = papers is { Status: PersonCheckStatus.Approved } ? papers : null;
        return new WalletPersonResponse(
            holder.SignIn.Address,
            StatusOf(papers, now),
            papers?.Passport,
            papers?.Visa,
            papers?.SentAt,
            approved?.Name,
            approved?.VisaUntil,
            holder.FrozenByHolderAt,
            holder.FrozenByStaffAt);
    }

    /// <summary>What a person is told about the papers they sent last.</summary>
    internal static string StatusOf(PersonCheck? papers, DateTimeOffset now) => papers?.Status switch
    {
        null => "NoPapers",
        PersonCheckStatus.UnderReview => "UnderReview",
        PersonCheckStatus.Approved => papers.IsOverAt(now) ? "VisaOver" : "Approved",
        _ => "NotAccepted",
    };
}

/// <summary>
/// What is in the wallet, the most it may hold, and whose it is. <c>Person</c> is whoever signed up for it. A test wallet that was opened with
/// one press has none, but a made-up <c>HolderName</c>.
/// </summary>
public sealed record WalletResponse(
    Guid WalletId,
    string? HolderName,
    DateTimeOffset OpenedAt,
    IReadOnlyList<AmountResponse> Balances,
    AmountResponse MostItMayHold,
    WalletPersonResponse? Person)
{
    public static WalletResponse From(WalletView view, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new WalletResponse(
            view.Wallet.WalletId,
            view.Wallet.HolderName,
            view.Wallet.OpenedAt,
            [.. view.Balances.Select(balance => AmountResponse.From(balance.Amount))],
            AmountResponse.From(view.MostItMayHold),
            view.Holder is null ? null : WalletPersonResponse.From(view.Holder, now));
    }
}

/// <summary>A wallet that was just opened. <c>Token</c> opens it until <c>ExpiresAt</c>; it is shown here only, so the app has to keep it.</summary>
public sealed record OpenedWalletResponse(string Token, DateTimeOffset ExpiresAt, WalletResponse Wallet)
{
    public static OpenedWalletResponse From(OpenedWallet opened)
    {
        ArgumentNullException.ThrowIfNull(opened);
        return new OpenedWalletResponse(opened.Token, opened.ExpiresAt, WalletResponse.From(opened.View, opened.View.Wallet.OpenedAt));
    }
}

/// <summary>
/// One movement of the balance. <c>Kind</c> is <c>MoneyAdded</c> or <c>Payment</c>; <c>Description</c> says where the money came from or
/// which shop it went to. <c>Number</c> counts the movements of the balance from 1.
/// </summary>
public sealed record WalletMovementResponse(
    Guid MovementId, int Number, string Kind, string Asset, string Amount, string BalanceAfter, string Description, DateTimeOffset At)
{
    public static WalletMovementResponse From(WalletMovement movement)
    {
        ArgumentNullException.ThrowIfNull(movement);
        return new WalletMovementResponse(
            movement.MovementId,
            movement.Number,
            movement.Kind.ToString(),
            movement.Amount.Asset.Id.ToString(),
            movement.Amount.ToFixedString(),
            movement.BalanceAfter.ToFixedString(),
            movement.Description,
            movement.At);
    }
}

/// <summary>Part of the statement, the latest movement first. <c>Next</c> is what to ask for as <c>before</c> to see the part after it; null at the end.</summary>
public sealed record WalletMovementsResponse(IReadOnlyList<WalletMovementResponse> Movements, int? Next)
{
    public static WalletMovementsResponse From(WalletMovementPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new WalletMovementsResponse([.. page.Movements.Select(WalletMovementResponse.From)], page.Next);
    }
}

/// <summary>For staff: how many wallets there are, what they hold together in each currency, and whether each holds what the books say.</summary>
public sealed record WalletBooksResponse(
    int Count, IReadOnlyList<AmountResponse> Held, bool AddUp, IReadOnlyList<WalletDifferenceResponse> Differences)
{
    public static WalletBooksResponse From(WalletBooksCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new WalletBooksResponse(
            check.Wallets,
            [.. check.Held.Select(AmountResponse.From)],
            check.AddUp,
            [.. check.Differences.Select(line => new WalletDifferenceResponse(
                line.WalletId,
                line.Currency.ToString(),
                line.Balance.ToString(CultureInfo.InvariantCulture),
                line.InBooks.ToString(CultureInfo.InvariantCulture)))]);
    }
}

/// <summary>What one wallet says it holds and what the books say, when the two differ. <c>WalletId</c> is null for what belongs to no wallet.</summary>
public sealed record WalletDifferenceResponse(Guid? WalletId, string Asset, string Balance, string InBooks);
