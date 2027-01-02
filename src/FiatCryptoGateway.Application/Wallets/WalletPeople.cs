using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Wallets;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>What staff see first of the people with a wallet.</summary>
/// <param name="Waiting">Everybody whose papers they have yet to decide about, whoever has waited longest first.</param>
/// <param name="Latest">The last people who signed up, the latest first.</param>
public sealed record WalletPeopleList(IReadOnlyList<WalletHolderOverview> Waiting, IReadOnlyList<WalletHolderOverview> Latest);

/// <summary>
/// The people with a wallet: the passport and visa they send, what staff decide about those, and freezing. The two numbers go to the
/// verification company and nowhere else. One change to a person runs at a time, on every instance, and that goes for their PIN
/// (<see cref="WalletPins"/>) and their phones (<see cref="WalletAccessService"/>) too.
/// </summary>
public sealed partial class WalletPeople(
    IWalletHolderStore store, IPersonVerifier verifier, IOrderLocks locks, TimeProvider time, ILogger<WalletPeople> logger)
{
    /// <summary>How many of the last people who signed up staff see.</summary>
    public const int LatestShown = 50;

    private readonly OneAtATime<Guid> _checks = new();

    public async Task<WalletHolder> GetAsync(Guid walletId, CancellationToken cancellationToken) =>
        await store.FindAsync(walletId, cancellationToken) ?? throw new ResourceNotFoundException("Nobody signed up for this wallet.");

    /// <summary>For staff: whoever signs in with this address. They ask for the person in front of them, who knows their own address.</summary>
    public async Task<WalletHolder> GetByAddressAsync(string? address, CancellationToken cancellationToken) =>
        await store.FindSignInAsync(MailAddresses.Parse(address), cancellationToken) is { } signIn
            ? await GetAsync(signIn.WalletId, cancellationToken)
            : throw new ResourceNotFoundException("Nobody signs in to a wallet with this address.");

    public async Task<WalletPeopleList> ListAsync(CancellationToken cancellationToken) =>
        new(await store.ListWaitingAsync(cancellationToken), await store.ListLatestAsync(LatestShown, cancellationToken));

    /// <summary>
    /// The person sends the numbers of their passport and visa. Papers that nobody can be approved with, because they are unknown, the visa
    /// has ended or the person is a child, are refused at once and nothing about them is kept. All others wait for staff.
    /// </summary>
    public Task<WalletHolder> SendPapersAsync(Guid walletId, string? passportNumber, string? visaNumber, CancellationToken cancellationToken)
    {
        var passport = PapersNumber.ReadPassport(passportNumber);
        var visa = PapersNumber.ReadVisa(visaNumber);
        return _checks.DoAsync(
            walletId,
            "WALLET_BUSY",
            "A passport and a visa are being checked for this wallet already. Wait a moment, then try again.",
            () => CheckPapersAsync(walletId, passport, visa, cancellationToken));
    }

    private async Task<WalletHolder> CheckPapersAsync(
        Guid walletId, PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken)
    {
        var asking = await GetAsync(walletId, cancellationToken);
        asking.EnsureCanSendPapers(time.GetUtcNow());

        // The company is asked before anything is locked: nothing shared is touched while it answers.
        var report = await AskAsync(walletId, passport, visa, cancellationToken);
        var refusal = report is null
            ? new GatewayRuleException("PAPERS_NOT_FOUND", "No passport and visa with these numbers belong together. Check both and try again.")
            : report.WhyRefused(time.GetUtcNow());
        if (refusal is not null)
        {
            await ChangeAsync(walletId, (holder, now) => holder.NotePapersNotAccepted(now), cancellationToken);
            throw refusal;
        }

        return await ChangeAsync(walletId, (holder, now) => holder.SendPapers(Guid.NewGuid(), passport, visa, report!, now), cancellationToken);
    }

    /// <summary>Staff have seen the passport and the visa, and approve the person. A reason is required, as for everything staff do here.</summary>
    public Task<WalletHolder> ApproveAsync(Guid walletId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.ApprovePapers(checkId, reviewer, reason, now), cancellationToken);

    /// <summary>Staff refuse the papers that are waiting. The person can send others.</summary>
    public Task<WalletHolder> RejectAsync(Guid walletId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.RejectPapers(checkId, reviewer, reason, now), cancellationToken);

    /// <summary>Staff take an approval back: no money moves any more.</summary>
    public Task<WalletHolder> RevokeApprovalAsync(Guid walletId, Guid checkId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.RevokeApproval(checkId, reviewer, reason, now), cancellationToken);

    /// <summary>The person freezes their wallet, and everybody who is signed in to it is signed out.</summary>
    public Task<WalletHolder> FreezeAsync(Guid walletId, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.Freeze(now), cancellationToken);

    /// <summary>The person lifts the freeze that was theirs. They have signed in since, because freezing signed them out.</summary>
    public Task<WalletHolder> LiftFreezeAsync(Guid walletId, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.LiftFreeze(now), cancellationToken);

    public Task<WalletHolder> FreezeByStaffAsync(Guid walletId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.FreezeByStaff(reviewer, reason, now), cancellationToken);

    public Task<WalletHolder> LiftFreezeByStaffAsync(Guid walletId, string reviewer, string? reason, CancellationToken cancellationToken) =>
        ChangeAsync(walletId, (holder, now) => holder.LiftFreezeByStaff(reviewer, reason, now), cancellationToken);

    /// <summary>Reads the person, changes them and saves that, if anything changed.</summary>
    internal async Task<WalletHolder> ChangeAsync(
        Guid walletId, Action<WalletHolder, DateTimeOffset> change, CancellationToken cancellationToken)
    {
        await using (await locks.AcquireAsync(walletId, cancellationToken))
        {
            var holder = await GetAsync(walletId, cancellationToken);
            var (recorded, signIn, pin) = (holder.History.Count, holder.SignIn, holder.Pin);
            change(holder, time.GetUtcNow());
            if (holder.History.Count == recorded && holder.SignIn == signIn && holder.Pin == pin)
            {
                return holder;
            }

            return await store.SaveAsync(holder, cancellationToken) is { } other
                ? throw new GatewayRuleException(
                    "PERSON_HAS_WALLET", $"This person has an approved wallet already, {other}. They sign in to it with another address.")
                : holder;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Fail closed: if the verification company cannot be reached, nobody is let in, and the person is told to try again.")]
    private async Task<PersonReport?> AskAsync(Guid walletId, PapersNumber passport, PapersNumber visa, CancellationToken cancellationToken)
    {
        try
        {
            return await verifier.CheckAsync(passport, visa, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken) && exception is not GatewayRuleException)
        {
            LogNoAnswer(logger, walletId, exception);
            throw new GatewayRuleException(
                "PAPERS_CHECK_UNAVAILABLE", "Your passport and visa could not be checked just now, and nothing was kept. Try again later.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The verification company could not check the papers sent for wallet {WalletId}; nothing was kept.")]
    private static partial void LogNoAnswer(ILogger logger, Guid walletId, Exception exception);
}
