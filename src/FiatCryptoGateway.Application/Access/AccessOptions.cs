namespace FiatCryptoGateway.Application.Access;

/// <summary>How sign-in and sessions behave. Reviewers and merchants each have these settings in a section of their own.</summary>
public abstract class AccessOptions
{
    /// <summary>A session ends after this long without a request.</summary>
    public int SessionIdleMinutes { get; set; } = 30;

    /// <summary>A session ends this long after sign-in, however active.</summary>
    public int SessionMaxHours { get; set; } = 12;

    /// <summary>Failed sign-ins in a row before sign-in pauses for <see cref="LockoutMinutes"/> (see <see cref="AccessService"/> for which ones count).</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 15;

    /// <summary>Sign-in requests allowed per network address per minute, whoever they are for.</summary>
    public int SignInAttemptsPerMinute { get; set; } = 10;

    /// <summary>What is wrong with these settings, in words that name them after <paramref name="section"/>.</summary>
    protected internal IEnumerable<string> AccessProblems(string section)
    {
        if (SessionIdleMinutes is < 1 or > 240)
        {
            yield return $"{section} SessionIdleMinutes must be between 1 and 240.";
        }

        if (SessionMaxHours is < 1 or > 24 || SessionMaxHours * 60 < SessionIdleMinutes)
        {
            yield return $"{section} SessionMaxHours must be between 1 and 24, and at least as long as SessionIdleMinutes.";
        }

        if (MaxFailedAttempts is < 1 or > 100 || LockoutMinutes is < 1 or > 1440)
        {
            yield return $"{section} MaxFailedAttempts must be between 1 and 100, and LockoutMinutes between 1 and 1440.";
        }

        if (SignInAttemptsPerMinute is < 1 or > 1000)
        {
            yield return $"{section} SignInAttemptsPerMinute must be between 1 and 1000.";
        }
    }
}
