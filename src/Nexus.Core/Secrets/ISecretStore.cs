namespace Nexus.Core.Secrets;

/// <summary>
/// Keeps an app's few secrets (API keys, tokens, passphrases) outside its settings file. Get one from
/// <see cref="SecretStores.Create"/>. Nothing here throws for a store that is locked, missing or broken: the result
/// says so, and "could not look" is never reported as "there is none". No secret value is ever logged or put in an
/// exception or a <c>ToString</c>. Thread-safe.
/// </summary>
/// <remarks>
/// Names are constants of the app ("uex-app-token"): letters, digits, '.', '_' and '-'. A name is not secret.
/// Without <c>mayPrompt</c> keyring waits are bounded to a few seconds, including competing calls. With it, the
/// desktop may ask the user to unlock the keyring and the call waits for the answer (up to two minutes), so pass it
/// only for something the user just asked for, and never on the UI thread.
/// </remarks>
public interface ISecretStore
{
    /// <summary>
    /// Where the secrets are, as a phrase for the settings page: "Windows Credential Manager, ...". It can change from
    /// one call to the next, because whether a keyring answers is only known once it was asked.
    /// </summary>
    string Description { get; }

    /// <summary>False when secrets are (or would be) in an unencrypted file, or protection cannot be verified, so the settings page can warn.</summary>
    bool IsEncrypted { get; }

    /// <summary>Reads one secret.</summary>
    SecretReadResult Read(string name, bool mayPrompt = false);

    /// <summary>Saves one secret, replacing any previous value. Anything but <see cref="SecretOutcome.Ok"/> means it is not safely stored.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="value">Its value; not empty (delete it instead).</param>
    /// <param name="mayPrompt">See the remarks on <see cref="ISecretStore"/>.</param>
    /// <param name="allowUnencrypted">
    /// The user agreed to an unencrypted file for this secret, after <see cref="SecretOutcome.WouldBeUnencrypted"/>. Only
    /// used when there is no credential store; a locked one still refuses.
    /// </param>
    SecretOutcome TryWrite(string name, string value, bool mayPrompt = false, bool allowUnencrypted = false);

    /// <summary>Removes one secret. <see cref="SecretOutcome.Ok"/> means it is not there any more, including when it never was.</summary>
    SecretOutcome TryDelete(string name, bool mayPrompt = false);

    /// <summary>
    /// Deletes a damaged fallback file, which blocks every other call until then, for a user who agreed to lose the
    /// secrets in it. A secret whose newer value was in the file may go back to the older one in the credential store.
    /// <see cref="SecretOutcome.Ok"/> without a change when the file is healthy or absent; a file that merely cannot be
    /// opened is left alone and <see cref="SecretOutcome.Failed"/>.
    /// </summary>
    SecretOutcome ResetDamagedFile() => SecretOutcome.Ok;
}

/// <summary>How an <see cref="ISecretStore"/> call ended.</summary>
public enum SecretOutcome
{
    /// <summary>It worked.</summary>
    Ok,

    /// <summary>The keyring is locked or was never set up; the user can fix that and try again.</summary>
    Locked,

    /// <summary>The credential store that holds (or would hold) the secret is not there in this session.</summary>
    NotAvailable,

    /// <summary>Anything else: it did not answer in time, refused, or the disk failed. Already reported.</summary>
    Failed,

    /// <summary>
    /// Nothing was saved: this computer had a working credential store, it is gone, and only an unencrypted file is left.
    /// Ask the user, then write again with <c>allowUnencrypted</c>, or wait until the store is back.
    /// </summary>
    WouldBeUnencrypted,
}

/// <summary>What <see cref="ISecretStore.Read"/> learned.</summary>
public enum SecretReadStatus
{
    /// <summary>The secret is in <see cref="SecretReadResult.Value"/>.</summary>
    Found,

    /// <summary>The store was asked and there is no such secret.</summary>
    Absent,

    /// <summary>The store could not be asked, so there may well be one. Never treat this as <see cref="Absent"/>.</summary>
    Unavailable,
}

/// <summary>The result of <see cref="ISecretStore.Read"/>. Not a record, whose <c>ToString</c> would print the secret.</summary>
public sealed class SecretReadResult
{
    private SecretReadResult(SecretReadStatus status, string? value, SecretOutcome outcome)
        => (Status, Value, Outcome) = (status, value, outcome);

    /// <summary>What was learned.</summary>
    public SecretReadStatus Status { get; }

    /// <summary>The secret; null unless <see cref="Status"/> is <see cref="SecretReadStatus.Found"/>.</summary>
    public string? Value { get; }

    /// <summary>Why the store was unavailable; <see cref="SecretOutcome.Ok"/> when it was not.</summary>
    public SecretOutcome Outcome { get; }

    /// <summary>There is no such secret.</summary>
    public static SecretReadResult Absent { get; } = new(SecretReadStatus.Absent, null, SecretOutcome.Ok);

    /// <summary>The secret was read.</summary>
    public static SecretReadResult Found(string value) => new(SecretReadStatus.Found, value, SecretOutcome.Ok);

    /// <summary>The store could not be asked.</summary>
    public static SecretReadResult Unavailable(SecretOutcome why)
        => why == SecretOutcome.Ok
            ? throw new ArgumentException("An unavailable store needs a reason.", nameof(why))
            : new(SecretReadStatus.Unavailable, null, why);

    /// <summary>The status only, never the value.</summary>
    public override string ToString() => Status == SecretReadStatus.Unavailable ? $"{Status} ({Outcome})" : Status.ToString();
}

/// <summary>A shared wall-clock budget for a fallback operation and any nested native keyring call.</summary>
internal readonly struct SecretDeadline(TimeSpan limit)
{
    private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();

    public static SecretDeadline Start(bool mayPrompt)
        => new(mayPrompt ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(5));

    public TimeSpan Remaining
    {
        get
        {
            var remaining = limit - System.Diagnostics.Stopwatch.GetElapsedTime(_start);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
}
