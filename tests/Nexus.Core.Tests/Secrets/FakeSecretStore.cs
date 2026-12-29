using Nexus.Core.Secrets;

namespace Nexus.Core.Tests.Secrets;

/// <summary>A credential store in memory, whose state (locked, missing, failing) the test sets.</summary>
internal sealed class FakeSecretStore : ISecretStore
{
    public Dictionary<string, string> Values { get; } = [];

    /// <summary>What every call ends with; <see cref="SecretOutcome.Ok"/> to work normally.</summary>
    public SecretOutcome State { get; set; } = SecretOutcome.Ok;

    /// <summary>Runs before each write, to look at the disk at that moment or to fail one name.</summary>
    public Func<string, SecretOutcome>? OnWrite { get; set; }

    /// <summary>Claims success without keeping anything.</summary>
    public bool LosesWrites { get; set; }

    public int Writes { get; private set; }

    public string Description => "the fake store";

    public bool IsEncrypted => true;

    public SecretReadResult Read(string name, bool mayPrompt = false)
        => State != SecretOutcome.Ok ? SecretReadResult.Unavailable(State)
            : Values.TryGetValue(name, out var value) ? SecretReadResult.Found(value)
            : SecretReadResult.Absent;

    public SecretOutcome TryWrite(string name, string value, bool mayPrompt = false, bool allowUnencrypted = false)
    {
        Writes++;
        if (State != SecretOutcome.Ok) return State;
        if (OnWrite?.Invoke(name) is { } outcome and not SecretOutcome.Ok) return outcome;
        if (!LosesWrites) Values[name] = value;
        return SecretOutcome.Ok;
    }

    public SecretOutcome TryDelete(string name, bool mayPrompt = false)
    {
        if (State == SecretOutcome.Ok) Values.Remove(name);
        return State;
    }
}
