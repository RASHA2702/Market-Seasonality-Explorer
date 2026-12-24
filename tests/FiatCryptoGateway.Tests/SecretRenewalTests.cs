using FiatCryptoGateway.Application.Secrets;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Tests;

/// <summary>What happens to the kept secrets when the gateway starts with another key.</summary>
public sealed class SecretRenewalTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly string Old = SomeKey(1);
    private static readonly string Current = SomeKey(101);
    private readonly LogSink _log = new();

    [Fact]
    public async Task SecretsUnderAnEarlierKey_AreEncryptedAgain_AndTheKeyIsNoLongerNeeded()
    {
        var before = Protector(Old);
        var first = new Store(new("a:1", Guid.NewGuid(), before.Protect("one", "a:1")), new("a:2", Guid.NewGuid(), before.Protect("two", "a:2")));
        var second = new Store(new KeptSecret("b:1", Guid.NewGuid(), before.Protect("three", "b:1")));

        Assert.Equal((3, 0), await RunAsync(Protector(Current, Old), first, second));

        var withoutTheOld = Protector(Current);
        Assert.Equal(["one", "two", "three"], first.Kept.Concat(second.Kept).Select(secret => withoutTheOld.Reveal(secret.Text, secret.Purpose)));
        Assert.Equal("Information: 3 kept secrets were encrypted again with the current Gateway:Secrets:Key. ", Assert.Single(_log.Lines));
        Assert.Equal((0, 0), await RunAsync(Protector(Current, Old), first, second));
        Assert.Single(_log.Lines);
    }

    [Fact]
    public async Task SecretsUnderTheCurrentKey_AreLeftAsTheyAre()
    {
        var protector = Protector(Current, Old);
        var store = new Store(new KeptSecret("a:1", Guid.NewGuid(), protector.Protect("one", "a:1")));
        var text = store.Kept[0].Text;

        Assert.Equal((0, 0), await RunAsync(protector, store));

        Assert.Equal(text, store.Kept[0].Text);
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public async Task ASecretThatCannotBeRead_IsReportedAndLeft_AndTheOthersGoOn()
    {
        var lost = Protector(SomeKey(51)).Protect("lost", "merchant-authenticator:acme-books");
        var store = new Store(
            new("merchant-authenticator:acme-books", Guid.NewGuid(), lost),
            new("merchant-authenticator:globex-tea", Guid.NewGuid(), Protector(Old).Protect("two", "merchant-authenticator:globex-tea")));

        Assert.Equal((1, 1), await RunAsync(Protector(Current, Old), store));

        Assert.Equal(lost, store.Kept[0].Text);
        Assert.Equal("two", Protector(Current).Reveal(store.Kept[1].Text, store.Kept[1].Purpose));
        var said = Assert.Single(_log.Lines, line => line.StartsWith("Error: ", StringComparison.Ordinal));
        Assert.Contains("merchant-authenticator:acme-books: A kept secret cannot be read: it needs the key", said, StringComparison.Ordinal);
        Assert.DoesNotContain(lost, said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecretThatChangedMeanwhile_IsNotCounted()
    {
        var store = new Store(new KeptSecret("a:1", Guid.NewGuid(), Protector(Old).Protect("one", "a:1"))) { SomeoneElseWasFirst = true };

        Assert.Equal((0, 0), await RunAsync(Protector(Current, Old), store));
        Assert.Empty(_log.Lines);
    }

    private static string SomeKey(int start) => Convert.ToBase64String([.. Enumerable.Range(start, 32).Select(value => (byte)value)]);

    private static SecretProtector Protector(string key, params string[] previousKeys)
    {
        var options = new SecretsOptions { Key = key };
        foreach (var previous in previousKeys)
        {
            options.PreviousKeys.Add(previous);
        }

        return new SecretProtector(Options.Create(options), []);
    }

    private Task<(int Renewed, int Unreadable)> RunAsync(SecretProtector protector, params ISecretStore[] stores) =>
        new SecretRenewal(stores, protector, new CapturingLogger<SecretRenewal>(_log)).RunAsync(None);

    private sealed class Store(params KeptSecret[] secrets) : ISecretStore
    {
        public List<KeptSecret> Kept { get; } = [.. secrets];

        public bool SomeoneElseWasFirst { get; init; }

        public Task<IReadOnlyList<KeptSecret>> ListSecretsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<KeptSecret>>([.. Kept]);

        public Task<bool> ReplaceSecretAsync(KeptSecret secret, string text, CancellationToken cancellationToken)
        {
            if (SomeoneElseWasFirst)
            {
                return Task.FromResult(false);
            }

            Kept[Kept.IndexOf(secret)] = secret with { Text = text };
            return Task.FromResult(true);
        }
    }
}
