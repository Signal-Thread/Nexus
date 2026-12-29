using System.Text.Json;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Secrets;

/// <summary>
/// The operating system's credential store, with an owner-only file for computers where there is none. The file is
/// not encrypted (a key kept beside it would only look like protection), and says so in <see cref="Description"/>.
/// It is written atomically and never gets a backup or a set-aside damaged copy, which would keep a deleted secret.
/// </summary>
/// <remarks>
/// A keyring can come and go between sessions, so the file also lists the names (never the values) given to the
/// credential store: a listed secret is "unavailable" while that store is away, an unlisted one is "absent". A value in
/// the file is always newer than one in the credential store, because writing there removes it from the file. Only a
/// store that is not there leads to the file; a locked or failing one does not quietly downgrade to it.
/// </remarks>
internal sealed class FallbackSecretStore : ISecretStore
{
    private const string ReadArea = "Secrets: read the fallback file";
    private const string WriteArea = "Secrets: write the fallback file";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly ISecretStore? _os;
    private readonly string _path;
    private readonly object _gate = new();
    private volatile bool _osMissing;

    /// <param name="os">The credential store; null where the platform has none.</param>
    /// <param name="path">The fallback file.</param>
    public FallbackSecretStore(ISecretStore? os, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _os = os;
        _path = path;
        _osMissing = os is null;
    }

    /// <summary>What the file holds.</summary>
    private sealed class Document
    {
        /// <summary>Secrets kept here, by name.</summary>
        public Dictionary<string, string> Secrets { get; set; } = [];

        /// <summary>Names of the secrets given to the credential store.</summary>
        public SortedSet<string> InCredentialStore { get; set; } = [];
    }

    private enum FileState { Usable, Damaged, Unreadable }

    /// <inheritdoc/>
    public bool IsEncrypted
    {
        get
        {
            lock (_gate) return !_osMissing && Load(out _).Secrets.Count == 0;
        }
    }

    /// <inheritdoc/>
    public string Description => IsEncrypted
        ? _os!.Description
        : OperatingSystem.IsWindows()
            ? $"an unencrypted file in your Windows user folder ({_path})"
            : $"an unencrypted file that only your user account can read ({_path})";

    /// <inheritdoc/>
    public SecretReadResult Read(string name, bool mayPrompt = false)
    {
        SecretStores.CheckName(name);
        lock (_gate)
        {
            var doc = Load(out var state);
            if (state == FileState.Unreadable) return SecretReadResult.Unavailable(SecretOutcome.Failed);
            if (doc.Secrets.TryGetValue(name, out var value)) return SecretReadResult.Found(value);

            var read = _os?.Read(name, mayPrompt) ?? SecretReadResult.Unavailable(SecretOutcome.NotAvailable);
            Note(read.Outcome);
            if (read.Status == SecretReadStatus.Found) return read;
            // The damaged file may have held it, or the note that the credential store does.
            if (state == FileState.Damaged) return SecretReadResult.Unavailable(SecretOutcome.Failed);
            return read.Outcome == SecretOutcome.NotAvailable && !doc.InCredentialStore.Contains(name)
                ? SecretReadResult.Absent
                : read;
        }
    }

    /// <inheritdoc/>
    public SecretOutcome TryWrite(string name, string value, bool mayPrompt = false)
    {
        SecretStores.CheckName(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        lock (_gate)
        {
            var doc = Load(out var state);
            if (state == FileState.Unreadable) return SecretOutcome.Failed;

            if (_os is not null)
            {
                // Noted before the write: a crash in between then reads as "ask the store", never as "there is none".
                var newlyNoted = doc.InCredentialStore.Add(name);
                if (newlyNoted && !TrySave(doc)) return SecretOutcome.Failed;

                var outcome = _os.TryWrite(name, value, mayPrompt);
                Note(outcome);
                if (outcome == SecretOutcome.Ok)
                    // An older value left in the file would win over the new one, so that is a failure too.
                    return !doc.Secrets.Remove(name) || TrySave(doc) ? SecretOutcome.Ok : SecretOutcome.Failed;

                // After a time-out the store may still finish the write, so the note stays then.
                if (newlyNoted && outcome != SecretOutcome.Failed) doc.InCredentialStore.Remove(name);
                if (outcome != SecretOutcome.NotAvailable)
                {
                    if (newlyNoted && outcome != SecretOutcome.Failed) TrySave(doc);
                    return outcome;
                }
            }

            doc.Secrets[name] = value;
            return TrySave(doc) ? SecretOutcome.Ok : SecretOutcome.Failed;
        }
    }

    /// <inheritdoc/>
    public SecretOutcome TryDelete(string name, bool mayPrompt = false)
    {
        SecretStores.CheckName(name);
        lock (_gate)
        {
            var doc = Load(out var state);
            if (state == FileState.Unreadable) return SecretOutcome.Failed;

            // The credential store first: were the newer value in the file removed and this then failed, the older
            // one would come back.
            var outcome = _os?.TryDelete(name, mayPrompt) ?? SecretOutcome.NotAvailable;
            Note(outcome);
            var noted = doc.InCredentialStore.Contains(name);
            var onlyInFile = !noted && (outcome == SecretOutcome.NotAvailable || doc.Secrets.ContainsKey(name));
            if (outcome != SecretOutcome.Ok && !onlyInFile) return outcome;

            var changed = doc.Secrets.Remove(name) | doc.InCredentialStore.Remove(name);
            // Saving over a damaged file is what removes whatever it still holds.
            return !changed && state != FileState.Damaged || TrySave(doc) ? SecretOutcome.Ok : SecretOutcome.Failed;
        }
    }

    private void Note(SecretOutcome outcome) => _osMissing = outcome == SecretOutcome.NotAvailable;

    private Document Load(out FileState state)
    {
        state = FileState.Usable;
        try
        {
            if (!File.Exists(_path)) return new();
            if (JsonSerializer.Deserialize<Document>(File.ReadAllText(_path)) is { Secrets: not null, InCredentialStore: not null } doc)
                return doc;
        }
        catch (JsonException) { /* reported below without the parser's message, which can quote the file */ }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Failures.Report(ReadArea, ex);
            state = FileState.Unreadable;
            return new();
        }
        Failures.Report(ReadArea, new InvalidDataException($"{SecretStores.FileName} is damaged."));
        state = FileState.Damaged;
        return new();
    }

    private bool TrySave(Document doc)
    {
        try
        {
            if (doc.Secrets.Count == 0 && doc.InCredentialStore.Count == 0)
            {
                File.Delete(_path + PrivateFile.TempSuffix);
                File.Delete(_path);
            }
            else PrivateFile.Replace(_path, stream => JsonSerializer.Serialize(stream, doc, Options));
            return true;
        }
        catch (DirectoryNotFoundException) when (doc.Secrets.Count == 0 && doc.InCredentialStore.Count == 0)
        {
            return true;   // nothing to keep and nowhere it was kept
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Failures.Report(WriteArea, ex);
            return false;
        }
    }
}
