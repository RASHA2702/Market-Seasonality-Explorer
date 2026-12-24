using FiatCryptoGateway.Application.Payments;
using FiatCryptoGateway.Domain.Payments;

namespace FiatCryptoGateway.Api.Checkout;

/// <summary>
/// What the checkout page tells a customer when a payment does not go through. One place for the wording, so it is easy
/// to review: every message is short, says what to do next, and never repeats anything the customer typed. Codes are
/// stable; the page only ever picks a message by code, so nothing from the address bar or a form is shown back to the
/// customer.
/// <para>
/// A message says "nothing was charged" only where we know it is true: the customer said no, or the bank could not
/// confirm it was them, so no money was ever asked for. Wherever the network may have acted without our hearing (it
/// could not be reached, the request timed out, an approval was given up) the message says instead that we could not
/// confirm a charge and that a debit will be reversed by the bank (<see cref="CannotConfirmACharge"/>). A test pins both
/// sets, so a new message cannot claim more than we know.
/// </para>
/// </summary>
public static class CustomerMessages
{
    private const string Fallback = "That did not work. Check the details and try again.";

    /// <summary>The wording for every case where we cannot be sure whether the customer was charged. It follows "so ".</summary>
    public const string CannotConfirmACharge = "we could not confirm a charge. If you were debited, it will be reversed by your bank.";

    private static readonly Dictionary<string, string> Declines = new(StringComparer.Ordinal)
    {
        [DeclineCodes.DoNotHonor] = "Your bank declined this payment. Try a different way to pay.",
        [DeclineCodes.InsufficientFunds] = "There was not enough money available. Try a different way to pay.",
        [DeclineCodes.ExpiredCard] = "This card has expired. Try another card.",
        [DeclineCodes.IncorrectSecurityCode] = "The security code was not accepted. Check it and try again.",
        [DeclineCodes.InvalidUpiAddress] = "That UPI address could not be found. Check it and try again.",
        [DeclineCodes.CustomerDeclined] = "You declined the request, so nothing was charged. You can try again.",
        [DeclineCodes.AuthenticationFailed] = "Your bank could not confirm it was you, so nothing was charged. Try again or use a different way to pay.",
        [DeclineCodes.RailUnavailable] = $"We could not reach the payment network, so {CannotConfirmACharge} Try again in a moment.",
        [DeclineCodes.TimedOut] = $"The request timed out, so {CannotConfirmACharge} Try again.",
        [DeclineCodes.Superseded] = "A newer payment attempt replaced this one.",
        [DeclineCodes.OrderClosed] = "This payment can no longer be made. Ask the merchant for a new payment link.",
        [DeclineCodes.AuthorizationLapsed] = $"We could not complete this payment, so {CannotConfirmACharge} Contact the merchant if it has not been returned.",

        // Refused by the gateway's own rules before the payment network was asked, so it is certain nothing was charged.
        // None of these gives a limit away.
        [DeclineCodes.CurrencyNotAccepted] = "Only payments in rupees can be made here, so nothing was charged. Ask the merchant for a new payment link.",
        [DeclineCodes.CardCountryNotAccepted] = "Cards from the country this one was issued in cannot be used here, so nothing was charged. Use a different card, or pay by UPI.",
        [DeclineCodes.AmountAboveLimit] = "This amount is more than can be paid this way for this merchant, so nothing was charged. Ask the merchant about other ways to pay.",
        [DeclineCodes.MerchantDailyLimit] = "This merchant cannot take this payment right now, so nothing was charged. Please contact the merchant.",
        [DeclineCodes.InstrumentVelocityLimit] = "This card or UPI address has been tried too many times, so nothing was charged. Wait a while, or use a different way to pay.",
        [DeclineCodes.MerchantVelocityLimit] = "This merchant is receiving a lot of payments at once, so nothing was charged. Try again in a few minutes.",
    };

    private static readonly Dictionary<string, string> Refusals = new(StringComparer.Ordinal)
    {
        ["INVALID_CARD_NUMBER"] = "That card number does not look right. Check it and try again.",
        ["TEST_CARDS_ONLY"] = "This is a sandbox, so only the listed test cards work. Your card was not accepted and nothing was kept.",
        ["INVALID_EXPIRY"] = "The expiry date is not valid. Use the month and year on the card, in the future.",
        ["INVALID_SECURITY_CODE"] = "The security code is not valid. It has 3 digits, or 4 on American Express.",
        ["INVALID_INSTRUMENT"] = "Those payment details could not be read. Check them and try again.",
        ["INVALID_UPI_ADDRESS"] = "A UPI address looks like name@bank.",
        ["INVALID_BANK"] = "Choose your bank from the list.",
        ["TEST_BANK_ONLY"] = "This is a sandbox, so only the listed test banks work. Your choice was not accepted and nothing was kept.",
        ["WRONG_CODE"] = "That code was not right. Check the message from your bank and try again.",
        ["TEST_UPI_ONLY"] = "This is a sandbox, so only the listed test UPI addresses work. Your address was not accepted and nothing was kept.",
        ["PAYMENT_METHOD_UNAVAILABLE"] = "That way of paying is not available.",
        ["ORDER_NOT_PAYABLE"] = "This payment can no longer be made. Ask the merchant for a new payment link.",
        ["ORDER_ALREADY_PAID"] = "This order has already been paid.",
        ["MERCHANT_NOT_ACTIVE"] = "This merchant cannot take payments right now. Please contact the merchant.",
        ["PAYMENT_IN_PROGRESS"] = "Your payment is being completed. This page updates by itself.",
        ["TOO_MANY_ATTEMPTS"] = "There have been too many attempts for this order. Ask the merchant for a new payment link.",
    };

    /// <summary>The decline codes that have a message. Every <see cref="DeclineCodes"/> value must be one of them.</summary>
    public static IReadOnlyCollection<string> DeclineCodesWithMessages => Declines.Keys;

    /// <summary>The refusal codes the payment form can send back. Anything else gets the general message.</summary>
    public static IReadOnlyCollection<string> RefusalCodesWithMessages => Refusals.Keys;

    /// <summary>Why an attempt ended. An unknown code gets the general message and never claims anything about charges.</summary>
    public static string ForDecline(string? code) => code is not null && Declines.TryGetValue(code, out var text) ? text : Fallback;

    /// <summary>
    /// Why a bank transfer ended. Running out of time means no money had reached us: money that arrives later is sent back, so the
    /// customer who did send it is told that, and never that nothing was charged.
    /// </summary>
    public static string ForTransferDecline(string? code) =>
        code == DeclineCodes.TimedOut
            ? "We did not receive your bank transfer in time. If you have sent it and it arrives late, it will be sent back to you."
            : ForDecline(code);

    /// <summary>
    /// What a customer is told about money that reached us for their order and pays nothing: how much (<paramref name="amount"/>,
    /// already formatted), why, and whether it has gone back yet, with the reference of the return once it has.
    /// </summary>
    public static string ForMoneyBack(HeldTransfer held, string amount)
    {
        ArgumentNullException.ThrowIfNull(held);
        var why = held.Reason switch
        {
            BankCreditReturnReasons.WrongAmount => $"{amount} reached us, which is not the amount due",
            BankCreditReturnReasons.AlreadyPaid => $"{amount} reached us after this order was already paid",
            BankCreditReturnReasons.LateOrClosed => $"{amount} reached us too late, or after that way of paying was closed",
            BankCreditReturnReasons.OrderClosed => $"{amount} reached us after this order had closed",
            _ => $"{amount} reached us and could not be used to pay",
        };
        return held.ReturnedAt is null
            ? $"{why}, so it is being sent back to you."
            : $"{why}, so it has been sent back to you. Return reference: {held.ReturnReference}.";
    }

    /// <summary>Why the form was refused. Takes the code from the address bar, so an unknown code gets the general message.</summary>
    public static string ForRefusal(string? code) => code is not null && Refusals.TryGetValue(code, out var text) ? text : Fallback;

    /// <summary>Whether a code from the address bar is one this page knows how to explain.</summary>
    public static bool IsKnownRefusal(string? code) => code is not null && Refusals.ContainsKey(code);
}
