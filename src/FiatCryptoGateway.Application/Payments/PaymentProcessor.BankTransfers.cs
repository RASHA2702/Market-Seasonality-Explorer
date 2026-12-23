using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Application.OnRamp;
using FiatCryptoGateway.Domain;
using FiatCryptoGateway.Domain.Assets;
using FiatCryptoGateway.Domain.Ledger;
using FiatCryptoGateway.Domain.Payments;
using Microsoft.Extensions.Logging;

namespace FiatCryptoGateway.Application.Payments;

/// <summary>
/// Money that arrived for an order and pays nothing, for one of <see cref="BankCreditReturnReasons"/>: it is being sent back to its
/// sender, or was (then with the bank's reference for it). Nothing of the sender is in it.
/// </summary>
public sealed record HeldTransfer(
    Money Amount, string Reason, DateTimeOffset ReceivedAt, DateTimeOffset? ReturnedAt, string? ReturnReference);

/// <summary>
/// The processor's part in bank transfers. A transfer is paid by money arriving at the gateway's bank, not by anything the customer
/// does on a page, so the work is done by the sweep: it reads the credits the bank reports, keeps each once, decides what each pays
/// (by the account it was sent to and nothing else), takes the payment it pays, and sends back what pays nothing.
/// </summary>
public sealed partial class PaymentProcessor
{
    /// <summary>What the bank credit part of a sweep did: credits moved on a step, and credits that failed and will be retried.</summary>
    private readonly record struct CreditSweep(int Steps, int Failed);

    /// <summary>
    /// Where the customer sends the money for a bank transfer, and how much: the account made for that payment alone, at the gateway's
    /// bank. Null unless the attempt is a bank transfer of that order that is still waiting for its money: not once money has been
    /// matched to it, and not after its time.
    /// </summary>
    public async Task<BankTransferInstructions?> FindBankTransferInstructionsAsync(Guid orderId, Guid attemptId, CancellationToken cancellationToken)
    {
        var attempt = await attempts.FindAsync(attemptId, cancellationToken);
        if (attempt is null
            || attempt.OrderId != orderId
            || attempt.Method != PaymentMethod.BankTransfer
            || attempt.Status != PaymentAttemptStatus.AwaitingAuthentication
            || attempt.IsExpiredAt(time.GetUtcNow())
            || rails.BankTransfers is not { } rail
            || await HasTransferArrivedAsync(attempt.AttemptId, cancellationToken))
        {
            return null;
        }

        return rail.InstructionsFor(attempt.RailReference!, attempt.Amount);
    }

    /// <summary>Whether money for this bank transfer has reached the bank and been matched to it: the payment is being completed.</summary>
    public async Task<bool> HasTransferArrivedAsync(Guid attemptId, CancellationToken cancellationToken) =>
        await credits.FindMatchedForAttemptAsync(attemptId, cancellationToken) is not null;

    /// <summary>
    /// The latest money that arrived for this order and pays nothing, which its customer is told about: it is being sent back, or was.
    /// Null if there is none.
    /// </summary>
    public async Task<HeldTransfer?> FindHeldTransferAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var credit = await credits.FindLatestHeldForOrderAsync(orderId, cancellationToken);
        return credit is null ? null : new HeldTransfer(credit.Amount, credit.ReturnReason!, credit.ReceivedAt, credit.ReturnedAt, credit.ReturnReference);
    }

    /// <summary>
    /// Reads what the bank reports now instead of at the next sweep, and takes each credit as far as it can go, exactly as a sweep
    /// does (which is safe to run beside one). The sandbox's stand-in for the customer's bank uses it so that the page shows at once
    /// what the money did.
    /// </summary>
    public async Task TakeBankCreditsAsync(CancellationToken cancellationToken) => await SweepCreditsAsync(options.Value.SweepBatchSize, cancellationToken);

    /// <summary>
    /// When the customer's money was taken, if that was before the gateway captured it: a bank transfer was paid when its money reached
    /// the bank, by the bank's clock, which the sweep learns afterwards. The order is judged on that time, so a payment that came in
    /// time is not made late by the sweep that noticed it. Never later than the capture itself, whatever the bank's clock says.
    /// </summary>
    private async Task<DateTimeOffset?> TakenAtAsync(PaymentAttempt attempt, DateTimeOffset capturedAt, CancellationToken cancellationToken)
    {
        if (attempt.Method != PaymentMethod.BankTransfer
            || await credits.FindMatchedForAttemptAsync(attempt.AttemptId, cancellationToken) is not { } credit)
        {
            return null;
        }

        return credit.ReceivedAt < capturedAt ? credit.ReceivedAt : capturedAt;
    }

    /// <summary>
    /// Reads the money the bank reports and takes it a step further, in an order that keeps every step safe to repeat after a crash:
    /// keep each credit once and only then tell the bank it is kept; decide what each pays; take the payment each pays; send back
    /// what pays nothing. A failure in one credit, or in the bank's feed, is logged and counted and never stops the rest.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failing credit store must not stop the card and UPI payments from being swept; it is logged, counted and retried.")]
    private async Task<CreditSweep> SweepCreditsAsync(int batch, CancellationToken cancellationToken)
    {
        if (rails.BankTransfers is not { } rail)
        {
            return default;
        }

        int steps = 0, failed = 0;

        void Tally(Swept result)
        {
            switch (result)
            {
                case Swept.Done:
                    steps++;
                    break;
                case Swept.Failed:
                    failed++;
                    break;
            }
        }

        try
        {
            var kept = await KeepReportedCreditsAsync(rail, batch, cancellationToken);
            steps += kept.Steps;
            failed += kept.Failed;

            foreach (var received in await credits.ListByStatusAsync(BankCreditStatus.Received, batch, cancellationToken))
            {
                Tally(await SweepCreditAsync(received, DecideCreditAsync, cancellationToken));
            }

            foreach (var matched in await credits.ListByStatusAsync(BankCreditStatus.Matched, batch, cancellationToken))
            {
                Tally(await SweepCreditAsync(matched, FinishCreditAsync, cancellationToken));
            }

            foreach (var held in await credits.ListByStatusAsync(BankCreditStatus.ToReturn, batch, cancellationToken))
            {
                Tally(await SweepCreditAsync(held, (credit, token) => ReturnCreditAsync(rail, credit, token), cancellationToken));
            }
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogCreditSweepAborted(logger, exception);
            failed++;
        }

        return new CreditSweep(steps, failed);
    }

    /// <summary>
    /// Stores each credit the bank reports, once, and only then acknowledges it, so a crash in between makes the bank report it again
    /// and not lose it. A credit the gateway cannot keep (an identifier or account of a shape it does not accept) is not acknowledged:
    /// the money stays reported by the bank until a person has looked, and every sweep says so.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The bank's feed or the store failing is logged and retried on the next sweep; the credits not yet acknowledged are reported again.")]
    private async Task<CreditSweep> KeepReportedCreditsAsync(IBankTransferRail rail, int batch, CancellationToken cancellationToken)
    {
        IReadOnlyList<IncomingBankCredit> reported;
        try
        {
            reported = await rail.PollCreditsAsync(batch, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogCreditFeedFailed(logger, exception);
            return new CreditSweep(0, 1);
        }

        int steps = 0, failed = 0;
        var kept = new List<string>(reported.Count);
        foreach (var item in reported)
        {
            try
            {
                var credit = BankCredit.Receive(
                    Guid.NewGuid(),
                    item.BankCreditId,
                    item.AccountNumber,
                    item.Amount,
                    item.Network,
                    CleanSenderLabel(item.SenderLabel),
                    item.ReceivedAt,
                    time.GetUtcNow());
                var added = await credits.AddIfNewAsync(credit, cancellationToken);
                kept.Add(item.BankCreditId);
                if (added.IsNew)
                {
                    steps++;
                }
            }
            catch (ArgumentException exception)
            {
                // Only what is safe to write down is written: the identifier if it has the shape the bank promises, and the name of
                // the field that is wrong, never its value.
                LogCreditRefused(logger, BankCredit.IsValidBankCreditId(item.BankCreditId) ? item.BankCreditId : "(unusable identifier)", exception.ParamName ?? "(unknown)");
                failed++;
            }
            catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
            {
                LogCreditNotKept(logger, exception);
                failed++;
            }
        }

        if (kept.Count > 0)
        {
            try
            {
                await rail.AcknowledgeCreditsAsync(kept, cancellationToken);
            }
            catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
            {
                // Harmless: the bank reports them again, and each is kept once however often it is reported.
                LogCreditFeedFailed(logger, exception);
                failed++;
            }
        }

        return new CreditSweep(steps, failed);
    }

    /// <summary>The sender as the bank describes them, or nothing when that is blank, too long, or looks like a card number. It is a display aid, never a reason to refuse money.</summary>
    private static string? CleanSenderLabel(string? label)
    {
        var trimmed = label?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > BankCredit.MaxSenderLabelLength || CardNumbers.ContainsCardLikeNumber(trimmed)
            ? null
            : trimmed;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "One failing credit is logged and counted, and the sweep goes on with the others.")]
    private async Task<Swept> SweepCreditAsync(BankCredit item, Func<BankCredit, CancellationToken, Task<Swept>> step, CancellationToken cancellationToken)
    {
        try
        {
            return await step(item, cancellationToken);
        }
        catch (BankCreditConcurrencyException)
        {
            return Swept.Skipped; // changed since it was listed: another sweep is deciding it, and the next one sees where it stands
        }
        catch (Exception exception) when (!exception.IsCancellationBy(cancellationToken))
        {
            LogCreditSweepFailed(logger, exception, item.CreditId);
            return Swept.Failed;
        }
    }

    /// <summary>
    /// Decides a credit that was just kept: it pays the payment whose account it was sent to, or it is held to be sent back, for the
    /// reason the rules give. Decided under the payment's lock, one credit at a time, so two credits for one payment can never both pay it.
    /// </summary>
    private async Task<Swept> DecideCreditAsync(BankCredit listed, CancellationToken cancellationToken)
    {
        var transfer = await attempts.FindBankTransferByAccountAsync(listed.AccountNumber, cancellationToken);
        if (transfer is null)
        {
            // Money sent to an account that is none of ours (a typing slip, or an account of another bank transfer long forgotten).
            var unknown = await credits.FindAsync(listed.CreditId, cancellationToken);
            if (unknown is null || unknown.Status != BankCreditStatus.Received)
            {
                return Swept.Skipped;
            }

            await HoldAsync(unknown, BankCreditReturnReasons.UnknownReference, null, cancellationToken);
            return Swept.Done;
        }

        await using (await locks.AcquireAsync(OrderLockKeys.Payment(transfer.OrderId), cancellationToken))
        {
            var credit = await credits.FindAsync(listed.CreditId, cancellationToken);
            if (credit is null || credit.Status != BankCreditStatus.Received)
            {
                return Swept.Skipped;
            }

            // What the payment, its order and the money already matched look like is read again under the lock.
            var payment = await attempts.FindAsync(transfer.AttemptId, cancellationToken) ?? transfer;
            var decision = await JudgeAsync(credit, payment, cancellationToken);
            if (decision.Pays)
            {
                credit.Match(payment, time.GetUtcNow());
                await credits.SaveAsync(credit, [], cancellationToken);
            }
            else
            {
                await HoldAsync(credit, decision.ReturnReason!, payment, cancellationToken);
            }

            return Swept.Done;
        }
    }

    private async Task<BankCreditDecision> JudgeAsync(BankCredit credit, PaymentAttempt payment, CancellationToken cancellationToken)
    {
        // Money already matched to this payment pays it, and is being applied: a second credit for it would pay the order twice.
        if (await credits.FindMatchedForAttemptAsync(payment.AttemptId, cancellationToken) is not null)
        {
            return BankCreditDecision.SendBack(BankCreditReturnReasons.AlreadyPaid);
        }

        var orderPayment = await attempts.FindCapturedForOrderAsync(payment.OrderId, cancellationToken);
        var order = await orders.FindAsync(payment.OrderId, cancellationToken);
        return BankCreditMatching.Judge(credit, payment, orderPayment, order);
    }

    /// <summary>The money pays nothing: it is held, with the books of the money held, until the sweep sends it back.</summary>
    private async Task HoldAsync(BankCredit credit, string reason, PaymentAttempt? payment, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        credit.Hold(reason, payment, now);
        await credits.SaveAsync(credit, [BankCreditPostings.Held(credit, GatewayProcessorProvider.ProviderName, now)], cancellationToken);
        LogCreditHeld(logger, credit.CreditId, reason);
    }

    /// <summary>
    /// Takes the payment a credit pays: approves it (which the database allows only for matched money), captures it, applies the
    /// credit and records the payment on its order. Each step is saved before the next, and a credit that is still matched is picked up
    /// again by the next sweep, wherever the last one stopped. Matched money is never given up: it is applied, or sent back, never left.
    /// </summary>
    private async Task<Swept> FinishCreditAsync(BankCredit listed, CancellationToken cancellationToken)
    {
        PaymentAttempt attempt;
        await using (await locks.AcquireAsync(OrderLockKeys.Payment(listed.OrderId!.Value), cancellationToken))
        {
            var credit = await credits.FindAsync(listed.CreditId, cancellationToken);
            if (credit is null || credit.Status != BankCreditStatus.Matched)
            {
                return Swept.Skipped;
            }

            attempt = await attempts.FindAsync(credit.AttemptId!.Value, cancellationToken)
                ?? throw new InvalidOperationException($"Bank credit {credit.CreditId} is matched to a payment that is not stored.");
            if (attempt.Status == PaymentAttemptStatus.AwaitingAuthentication)
            {
                attempt.Authorize(attempt.RailReference!, time.GetUtcNow());
                await attempts.SaveAsync(attempt, cancellationToken);
            }

            if (attempt.Status == PaymentAttemptStatus.Authorized)
            {
                attempt = await TryCaptureAsync(attempt, rails.Require(attempt.Method), cancellationToken);
            }

            if (!attempt.WasCaptured)
            {
                if (attempt.Status != PaymentAttemptStatus.Authorized)
                {
                    LogCreditStuck(logger, credit.CreditId, attempt.AttemptId, attempt.Status);
                }

                return Swept.Failed; // an approved payment whose capture failed is retried by the next sweep
            }

            credit.Apply(time.GetUtcNow());
            await credits.SaveAsync(credit, [], cancellationToken);
        }

        await RecordAfterCaptureAsync(attempt, cancellationToken);
        return Swept.Done;
    }

    /// <summary>
    /// Sends the money of a credit that pays nothing back to its sender. The bank answers a second request for the same credit with the
    /// return it already made, so a crash between the return and saving it never sends the money twice.
    /// </summary>
    private async Task<Swept> ReturnCreditAsync(IBankTransferRail rail, BankCredit listed, CancellationToken cancellationToken)
    {
        var credit = await credits.FindAsync(listed.CreditId, cancellationToken);
        if (credit is null || credit.Status != BankCreditStatus.ToReturn)
        {
            return Swept.Skipped;
        }

        var sent = await rail.ReturnCreditAsync(credit.BankCreditId, credit.Amount, credit.ReturnReason!, cancellationToken);
        var now = time.GetUtcNow();
        credit.MarkReturned(sent.ReturnReference, sent.ReturnedAt, now);
        await credits.SaveAsync(credit, [BankCreditPostings.Returned(credit, GatewayProcessorProvider.ProviderName, now)], cancellationToken);
        LogCreditReturned(logger, credit.CreditId, credit.ReturnReason!);
        return Swept.Done;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The bank reported a credit ({BankCreditId}) the gateway cannot keep: its {Field} is not acceptable. It was not acknowledged, so the bank reports it again. A person must check it with the bank.")]
    private static partial void LogCreditRefused(ILogger logger, string bankCreditId, string field);

    [LoggerMessage(Level = LogLevel.Error, Message = "A credit the bank reported could not be stored; the bank reports it again and the next sweep retries.")]
    private static partial void LogCreditNotKept(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reading or acknowledging the bank's credits failed; the next sweep retries.")]
    private static partial void LogCreditFeedFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sweeping the bank credits failed; the next sweep retries.")]
    private static partial void LogCreditSweepAborted(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sweeping the bank credit {CreditId} failed; it will be retried.")]
    private static partial void LogCreditSweepFailed(ILogger logger, Exception exception, Guid creditId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The bank credit {CreditId} pays nothing ({Reason}) and will be sent back.")]
    private static partial void LogCreditHeld(ILogger logger, Guid creditId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The bank credit {CreditId} was sent back ({Reason}).")]
    private static partial void LogCreditReturned(ILogger logger, Guid creditId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The bank credit {CreditId} is matched to the payment {AttemptId}, which is {Status} and cannot be paid. A person must check it.")]
    private static partial void LogCreditStuck(ILogger logger, Guid creditId, Guid attemptId, PaymentAttemptStatus status);
}
