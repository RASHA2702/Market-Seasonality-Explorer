using FiatCryptoGateway.Application.Access;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Application.Merchants;

/// <summary>How merchants' sign-in and sessions behave. Section <c>Gateway:MerchantSignIn</c>.</summary>
public sealed class MerchantAccessOptions : AccessOptions
{
    public const string SectionName = "Gateway:MerchantSignIn";
    public const int MaxInvitationDays = 30;

    /// <summary>How long the link works that staff make so that a merchant can set up its sign-in.</summary>
    public int InvitationDays { get; set; } = 7;
}

public sealed class MerchantAccessOptionsValidator : IValidateOptions<MerchantAccessOptions>
{
    public ValidateOptionsResult Validate(string? name, MerchantAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = options.AccessProblems("MerchantSignIn").ToList();
        if (options.InvitationDays is < 1 or > MerchantAccessOptions.MaxInvitationDays)
        {
            failures.Add($"MerchantSignIn InvitationDays must be between 1 and {MerchantAccessOptions.MaxInvitationDays}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
