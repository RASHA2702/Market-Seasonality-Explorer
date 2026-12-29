using FiatCryptoGateway.Application.Access;
using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Application.Reviewers;
using FiatCryptoGateway.Application.Wallets;

namespace FiatCryptoGateway.Sandbox;

/// <summary>Sign-in state in memory: lost on restart, one instance only. Each method holds one lock.</summary>
public abstract class InMemoryAccessStore : IAccessStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AccessGuard> _guards = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, AccessSession> _sessions = [];
    private readonly Dictionary<string, Guid> _sessionsByToken = new(StringComparer.Ordinal);
    private readonly List<AccessEvent> _events = [];

    public Task<AccessGuard> GetGuardAsync(string account, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_guards.GetValueOrDefault(account, AccessGuard.Fresh));
        }
    }

    public Task<bool> RecordFailureAsync(string account, DateTimeOffset now, int maxFailedAttempts, DateTimeOffset lockedUntil, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var guard = _guards.GetValueOrDefault(account, AccessGuard.Fresh);
            var failures = guard.FailedAttempts + 1;
            var locks = failures >= maxFailedAttempts;
            _guards[account] = locks ? guard with { FailedAttempts = 0, LockedUntil = lockedUntil } : guard with { FailedAttempts = failures };
            _events.Add(new AccessEvent(account, AccessEventKind.SignInFailed, now, null));
            if (locks)
            {
                _events.Add(new AccessEvent(account, AccessEventKind.LockedOut, now, null));
            }

            return Task.FromResult(locks);
        }
    }

    public Task CountWrongPasswordAsync(string account, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var guard = _guards.GetValueOrDefault(account, AccessGuard.Fresh);
            _guards[account] = guard with { WrongPasswords = guard.WrongPasswords + 1 };
            return Task.CompletedTask;
        }
    }

    public Task RecordBlockedAsync(string account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _events.Add(new AccessEvent(account, AccessEventKind.SignInBlocked, now, null));
            return Task.CompletedTask;
        }
    }

    public Task StartAfreshAsync(string account, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _guards[account] = AccessGuard.Fresh with { WrongPasswords = _guards.GetValueOrDefault(account, AccessGuard.Fresh).WrongPasswords };
            return Task.CompletedTask;
        }
    }

    public Task<bool> OpenSessionAsync(AccessSession session, long? totpStep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            var guard = _guards.GetValueOrDefault(session.Account, AccessGuard.Fresh);
            if (guard.LastTotpStep >= totpStep || guard.IsLockedAt(session.CreatedAt))
            {
                return Task.FromResult(false);
            }

            _guards[session.Account] = AccessGuard.Fresh with { LastTotpStep = totpStep ?? guard.LastTotpStep };
            _sessions.Add(session.SessionId, session);
            _sessionsByToken.Add(Convert.ToHexString(session.TokenSha256), session.SessionId);
            _events.Add(new AccessEvent(session.Account, AccessEventKind.SignedIn, session.CreatedAt, session.SessionId));
            return Task.FromResult(true);
        }
    }

    public Task<AccessSession?> FindSessionAsync(byte[] tokenSha256, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenSha256);
        lock (_gate)
        {
            return Task.FromResult(
                _sessionsByToken.TryGetValue(Convert.ToHexString(tokenSha256), out var sessionId) ? _sessions[sessionId] : null);
        }
    }

    public Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session) && session.EndedAt is null && session.LastSeenAt < now)
            {
                _sessions[sessionId] = session with { LastSeenAt = now };
            }

            return Task.CompletedTask;
        }
    }

    public Task<bool> EndSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var session) || session.EndedAt is not null)
            {
                return Task.FromResult(false);
            }

            _sessions[sessionId] = session with { EndedAt = now };
            _events.Add(new AccessEvent(session.Account, AccessEventKind.SignedOut, now, sessionId));
            return Task.FromResult(true);
        }
    }

    public Task<AccessHistory> ReadHistoryAsync(string account, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var newestFirst = Enumerable.Reverse(_events).Where(entry => entry.Account == account).ToList();
            return Task.FromResult(new AccessHistory(
                newestFirst.FirstOrDefault(entry => entry.Kind == AccessEventKind.SignedIn)?.OccurredAt,
                newestFirst
                    .TakeWhile(entry => entry.Kind != AccessEventKind.SignedIn)
                    .Count(entry => entry.Kind is AccessEventKind.SignInFailed or AccessEventKind.SignInBlocked),
                _guards.GetValueOrDefault(account, AccessGuard.Fresh).WrongPasswords));
        }
    }

    public Task<IReadOnlyList<AccessEvent>> ListEventsAsync(string account, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<AccessEvent> events = [.. Enumerable.Reverse(_events).Where(entry => entry.Account == account).Take(limit)];
            return Task.FromResult(events);
        }
    }
}

public sealed class InMemoryReviewerAccessStore : InMemoryAccessStore, IReviewerAccessStore;

public sealed class InMemoryMerchantAccessStore : InMemoryAccessStore, IMerchantAccessStore;

public sealed class InMemoryWalletAccessStore : InMemoryAccessStore, IWalletAccessStore;
