using FiatCryptoGateway.Application.Merchants;

namespace FiatCryptoGateway.Tests;

/// <summary>The settings for signing in that reviewers and merchants each have. The merchants' are checked here; the rules are the same.</summary>
public sealed class AccessOptionsTests
{
    private const string Hours = "MerchantSignIn SessionMaxHours must be between 1 and 24, and at least as long as SessionIdleMinutes.";
    private const string Pause = "MerchantSignIn MaxFailedAttempts must be between 1 and 100, and LockoutMinutes between 1 and 1440.";

    [Fact]
    public void UnlessTheyAreSet_TheyAreWhatTheReadmeSays()
    {
        var options = new MerchantAccessOptions();
        Assert.Equal(
            (30, 12, 5, 15, 10),
            (options.SessionIdleMinutes, options.SessionMaxHours, options.MaxFailedAttempts, options.LockoutMinutes, options.SignInAttemptsPerMinute));
        Assert.Empty(ProblemsWith(options));
    }

    [Fact]
    public void TheFirstAndTheLastValueThatWillDo_Do()
    {
        Assert.Empty(ProblemsWith(new() { SessionIdleMinutes = 1, SessionMaxHours = 1, MaxFailedAttempts = 1, LockoutMinutes = 1, SignInAttemptsPerMinute = 1 }));
        Assert.Empty(ProblemsWith(new() { SessionIdleMinutes = 240, SessionMaxHours = 24, MaxFailedAttempts = 100, LockoutMinutes = 1_440, SignInAttemptsPerMinute = 1_000 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(241)]
    public void ASession_IsIdleForOneMinuteToFourHours(int minutes) =>
        Assert.Equal(
            ["MerchantSignIn SessionIdleMinutes must be between 1 and 240."],
            ProblemsWith(new() { SessionIdleMinutes = minutes, SessionMaxHours = 24 }));

    [Theory]
    [InlineData(0, 30)]
    [InlineData(25, 30)]
    [InlineData(1, 61)] // it would end before it was idle
    [InlineData(3, 240)]
    public void ASession_LastsUpToADay_AndNoShorterThanItMayBeIdle(int hours, int idleMinutes) =>
        Assert.Equal([Hours], ProblemsWith(new() { SessionMaxHours = hours, SessionIdleMinutes = idleMinutes }));

    [Fact]
    public void ASession_MayLastExactlyAsLongAsItMayBeIdle() =>
        Assert.Empty(ProblemsWith(new() { SessionMaxHours = 1, SessionIdleMinutes = 60 }));

    [Theory]
    [InlineData(0, 15)]
    [InlineData(101, 15)]
    [InlineData(5, 0)]
    [InlineData(5, 1_441)]
    public void APause_ComesAfterUpToAHundredFailures_AndLastsUpToADay(int failures, int minutes) =>
        Assert.Equal([Pause], ProblemsWith(new() { MaxFailedAttempts = failures, LockoutMinutes = minutes }));

    [Theory]
    [InlineData(0)]
    [InlineData(1_001)]
    public void OneAddress_MayTryOnceToAThousandTimesAMinute(int attempts) =>
        Assert.Equal(["MerchantSignIn SignInAttemptsPerMinute must be between 1 and 1000."], ProblemsWith(new() { SignInAttemptsPerMinute = attempts }));

    private static IEnumerable<string> ProblemsWith(MerchantAccessOptions options) => new MerchantAccessOptionsValidator().Validate(null, options).Failures ?? [];
}
