using System.Text.RegularExpressions;

namespace FiatCryptoGateway.Domain.Payouts;

/// <summary>
/// The shapes of a bank account and a UPI address. These checks only reject what cannot be an account at all; whether it
/// exists, is open and whose it is, is for the payout partner to say. Account numbers are never kept: <see cref="Mask"/>
/// gives the form that is.
/// </summary>
public static partial class PayoutDestinationFormats
{
    /// <summary>An IFSC code: four letters for the bank, a zero, and six letters or digits for the branch.</summary>
    public static bool TryIfsc(string? input, out string ifsc)
    {
        ifsc = (input ?? string.Empty).Trim().ToUpperInvariant();
        return IfscPattern().IsMatch(ifsc);
    }

    /// <summary>An account number: nine to eighteen digits (spaces and hyphens people type are dropped).</summary>
    public static bool TryAccountNumber(string? input, out string accountNumber)
    {
        accountNumber = (input ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return AccountNumberPattern().IsMatch(accountNumber);
    }

    /// <summary>A UPI address (a virtual payment address): a name, an at sign and the handle of the app or bank.</summary>
    public static bool TryUpiAddress(string? input, out string address)
    {
        address = (input ?? string.Empty).Trim().ToLowerInvariant();
        return UpiPattern().IsMatch(address);
    }

    /// <summary>The last four digits behind a fixed mask, for example <c>XXXX0001</c>.</summary>
    public static string Mask(string accountNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountNumber);
        return "XXXX" + accountNumber[Math.Max(0, accountNumber.Length - 4)..];
    }

    /// <summary>The first character of a UPI address's name and its handle, for example <c>t***@testbank</c>.</summary>
    public static string MaskUpi(string upiAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upiAddress);
        var at = upiAddress.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 ? "***" : upiAddress[0] + "***" + upiAddress[at..];
    }

    [GeneratedRegex("^[A-Z]{4}0[A-Z0-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex IfscPattern();

    [GeneratedRegex("^[0-9]{9,18}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountNumberPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{1,63}@[a-z][a-z0-9]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UpiPattern();
}
