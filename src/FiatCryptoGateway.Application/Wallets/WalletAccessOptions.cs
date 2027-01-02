using FiatCryptoGateway.Application.Access;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Wallets;

/// <summary>How people sign in to their wallets. <see cref="AccessOptions.MaxFailedAttempts"/> is also how many wrong PINs in a row block a PIN.</summary>
public sealed class WalletAccessOptions : AccessOptions
{
    public const string SectionName = "Gateway:Wallet:SignIn";

    /// <summary>Signing in takes two requests here, and a hotel full of visitors can share one network address.</summary>
    public WalletAccessOptions() => SignInAttemptsPerMinute = 20;

    /// <summary>How long a mailed code works.</summary>
    public int CodeMinutes { get; set; } = 10;

    /// <summary>How many codes are mailed to one address in an hour, so that nobody's mailbox is flooded and few can be guessed at.</summary>
    public int CodesPerHour { get; set; } = 6;
}

public sealed class WalletAccessOptionsValidator : IValidateOptions<WalletAccessOptions>
{
    public ValidateOptionsResult Validate(string? name, WalletAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = options.AccessProblems(WalletAccessOptions.SectionName).ToList();
        if (options.CodeMinutes is < 1 or > 60)
        {
            failures.Add($"{WalletAccessOptions.SectionName} CodeMinutes must be between 1 and 60.");
        }

        if (options.CodesPerHour is < 1 or > 100)
        {
            failures.Add($"{WalletAccessOptions.SectionName} CodesPerHour must be between 1 and 100.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
