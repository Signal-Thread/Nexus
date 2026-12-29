using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Secrets;

/// <summary>
/// The operating system's credential store, with an owner-only file for computers where there is none. The file is
/// not encrypted (a key kept beside it would only look like protection), and says so in <see cref="Description"/>.
/// It is written atomically and never gets a backup or a set-aside damaged copy, which would keep a deleted secret.
/// A damaged or unreadable file is left untouched; only <see cref="ResetDamagedFile"/> removes a damaged one.
/// </summary>
/// <remarks>
/// A keyring can come and go between sessions, so the file also lists the names (never the values) given to the
/// credential store: a listed secret is "unavailable" while that store is away, an unlisted one is "absent". A value in
/// the file is always newer than one in the credential store, because writing there removes it from the file. Only a
/// store that is not there leads to the file; a locked or failing one does not quietly downgrade to it. Nor does one that
/// is gone after it worked here, which the file remembers, even without names once every secret is deleted: that needs the caller's <c>allowUnencrypted</c>.
/// </remarks>
internal sealed class FallbackSecretStore : ISecretStore
{
    private const string ReadArea = "Secrets: read the fallback file";
    private const string WriteArea = "Secrets: write the fallback file";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly ISecretStore? _os;
    private readonly string _path;
    private readonly string _mutexName;
    private volatile bool _osMissing;

    /// <param name="os">The credential store; null where the platform has none.</param>
    /// <param name="path">The fallback file.</param>
    public FallbackSecretStore(ISecretStore? os, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _os = os;
        _path = Path.GetFullPath(path);
        var identity = OperatingSystem.IsWindows() ? _path.ToUpperInvariant() : _path;
        _mutexName = "NexusSecretStore-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        _osMissing = os is null;
    }

    /// <summary>What the file holds.</summary>
    private sealed class Document
    {
        /// <summary>Secrets kept here, by name.</summary>
        public Dictionary<string, string> Secrets { get; set; } = [];

        /// <summary>Names of the secrets given to the credential store.</summary>
        public SortedSet<string> InCredentialStore { get; set; } = [];

        /// <summary>The credential store held a secret that was deleted since, so no name shows any more that it worked.</summary>
        public bool CredentialStoreWorked { get; set; }

        /// <summary>The credential store worked here at some time.</summary>
        [JsonIgnore]
        public bool HadCredentialStore => CredentialStoreWorked || InCredentialStore.Count > 0;

        /// <summary>Nothing worth keeping a file for.</summary>
        [JsonIgnore]
        public bool IsEmpty => Secrets.Count == 0 && !HadCredentialStore;
    }

    private enum FileState { Usable, Damaged, Unreadable }
    private enum Protection { Encrypted, Unencrypted, StoreAway, Unknown }

    /// <inheritdoc/>
    public bool IsEncrypted => ProtectionState() == Protection.Encrypted;

    /// <inheritdoc/>
    public string Description => ProtectionState() switch
    {
        Protection.Encrypted => _os!.Description,
        Protection.StoreAway => $"{_os!.Description} (not available right now)",
        Protection.Unknown => $"secret storage could not be verified; check the file ({_path}) before retrying",
        _ => OperatingSystem.IsWindows()
            ? $"an unencrypted file with a user-only Windows ACL ({_path})"
            : $"an unencrypted file that only your user account can read ({_path})",
    };

    private Protection ProtectionState() => WithExclusive(_ =>
        {
            var doc = Load(out var state);
            if (state != FileState.Usable || !TryRemoveInterruptedWrite()) return Protection.Unknown;
            if (doc.Secrets.Count > 0) return Protection.Unencrypted;
            if (!_osMissing) return Protection.Encrypted;
            return _os is not null && doc.HadCredentialStore ? Protection.StoreAway : Protection.Unencrypted;
        }, Protection.Unknown);

    /// <inheritdoc/>
    public SecretReadResult Read(string name, bool mayPrompt = false)
    {
        SecretStores.CheckName(name);
        return WithExclusive(deadline =>
        {
            var doc = Load(out var state);
            // A damaged file could hold a newer value than the OS store. Do not trust either one until repaired.
            if (state != FileState.Usable || !TryRemoveInterruptedWrite()) return SecretReadResult.Unavailable(SecretOutcome.Failed);
            if (doc.Secrets.TryGetValue(name, out var value)) return SecretReadResult.Found(value);

            var read = deadline.Remaining == TimeSpan.Zero ? SecretReadResult.Unavailable(SecretOutcome.Failed)
                : _os is LibSecretStore libsecret ? libsecret.Read(name, mayPrompt, deadline)
                : _os?.Read(name, mayPrompt) ?? SecretReadResult.Unavailable(SecretOutcome.NotAvailable);
            Note(read.Outcome);
            if (read.Status == SecretReadStatus.Found) return read;
            return read.Outcome == SecretOutcome.NotAvailable && !doc.InCredentialStore.Contains(name)
                ? SecretReadResult.Absent
                : read;
        }, SecretReadResult.Unavailable(SecretOutcome.Failed), mayPrompt);
    }

    /// <inheritdoc/>
    public SecretOutcome TryWrite(string name, string value, bool mayPrompt = false, bool allowUnencrypted = false)
    {
        SecretStores.CheckName(name);
        if (!SecretStores.CanStoreValue(value)) return SecretOutcome.Failed;
        return WithExclusive(deadline =>
        {
            var doc = Load(out var state);
            // Refuse to replace an ambiguous document or claim success while an interrupted plaintext write remains.
            if (state != FileState.Usable || !TryRemoveInterruptedWrite()) return SecretOutcome.Failed;

            var newlyNoted = false;
            if (_os is not null)
            {
                // Noted before the write: a crash in between then reads as "ask the store", never as "there is none".
                newlyNoted = doc.InCredentialStore.Add(name);
                if (newlyNoted && !TrySave(doc)) return SecretOutcome.Failed;

                var outcome = deadline.Remaining == TimeSpan.Zero ? SecretOutcome.Failed
                    : _os is LibSecretStore libsecret ? libsecret.TryWrite(name, value, mayPrompt, deadline)
                    : _os.TryWrite(name, value, mayPrompt);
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

            // A name already in the file is there because the user agreed, or because there never was a store.
            if (!allowUnencrypted && doc.HadCredentialStore && !doc.Secrets.ContainsKey(name))
            {
                if (newlyNoted) TrySave(doc);
                return SecretOutcome.WouldBeUnencrypted;
            }

            doc.Secrets[name] = value;
            return TrySave(doc) ? SecretOutcome.Ok : SecretOutcome.Failed;
        }, SecretOutcome.Failed, mayPrompt);
    }

    /// <inheritdoc/>
    public SecretOutcome TryDelete(string name, bool mayPrompt = false)
    {
        SecretStores.CheckName(name);
        return WithExclusive(deadline =>
        {
            var doc = Load(out var state);
            // Refuse to replace an ambiguous document or claim success while an interrupted plaintext write remains.
            if (state != FileState.Usable || !TryRemoveInterruptedWrite()) return SecretOutcome.Failed;

            // The credential store first: were the newer value in the file removed and this then failed, the older
            // one would come back.
            var outcome = deadline.Remaining == TimeSpan.Zero ? SecretOutcome.Failed
                : _os is LibSecretStore libsecret ? libsecret.TryDelete(name, mayPrompt, deadline)
                : _os?.TryDelete(name, mayPrompt) ?? SecretOutcome.NotAvailable;
            Note(outcome);
            var noted = doc.InCredentialStore.Contains(name);
            var onlyInFile = !noted && (outcome == SecretOutcome.NotAvailable || doc.Secrets.ContainsKey(name));
            if (outcome != SecretOutcome.Ok && !onlyInFile) return outcome;

            if (noted) doc.CredentialStoreWorked = true;
            var changed = doc.Secrets.Remove(name) | doc.InCredentialStore.Remove(name);
            return !changed || TrySave(doc) ? SecretOutcome.Ok : SecretOutcome.Failed;
        }, SecretOutcome.Failed, mayPrompt);
    }

    /// <inheritdoc/>
    public SecretOutcome ResetDamagedFile() => WithExclusive(_ =>
        {
            Load(out var state);
            if (state == FileState.Usable) return SecretOutcome.Ok;
            // Unreadable is not damaged: what is in it may be fine once the file is free or its permissions are.
            return state == FileState.Damaged && TrySave(new()) ? SecretOutcome.Ok : SecretOutcome.Failed;
        }, SecretOutcome.Failed);

    // A read may clean an abandoned temporary file, so it must not race a write in another
    // instance of the app. Hash the normalized path rather than exposing it in the mutex name.
    private T WithExclusive<T>(Func<SecretDeadline, T> action, T failure, bool mayPrompt = false)
    {
        var deadline = SecretDeadline.Start(mayPrompt);
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, name: _mutexName);
            bool acquired;
            try { acquired = mutex.WaitOne(deadline.Remaining); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                Failures.Report(ReadArea, new TimeoutException("Secret storage is busy."));
                return failure;
            }
            try { return deadline.Remaining == TimeSpan.Zero ? failure : action(deadline); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            Failures.Report(ReadArea, ex);
            return failure;
        }
    }

    private void Note(SecretOutcome outcome) => _osMissing = outcome == SecretOutcome.NotAvailable;

    private Document Load(out FileState state)
    {
        state = FileState.Usable;
        try
        {
            var isPrivate = OperatingSystem.IsWindows()
                ? PrivateFile.HasWindowsPrivateAcl(_path)
                : PrivateFile.HasUnixPrivateMode(_path);
            if (!isPrivate) throw new UnauthorizedAccessException("The fallback file does not have owner-only permissions.");
            if (JsonSerializer.Deserialize<Document>(File.ReadAllText(_path)) is { Secrets: not null, InCredentialStore: not null } doc
                && doc.Secrets.Values.All(value => !string.IsNullOrEmpty(value)) && doc.InCredentialStore.All(name => !string.IsNullOrEmpty(name)))
                return doc;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException) { /* reported below without the parser's message, which can quote the file */ }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Failures.Report(ReadArea, ex);
            state = FileState.Unreadable;
            return new();
        }
        Failures.Report(ReadArea, new InvalidDataException($"{SecretStores.FileName} is damaged."));
        state = FileState.Damaged;
        return new();
    }

    // PrivateFile writes the complete new document before its atomic rename. A surviving .tmp is
    // not committed data: remove it even for a read or an otherwise no-op delete. A failure
    // must remain visible rather than claiming that storage contains no plaintext.
    private bool TryRemoveInterruptedWrite()
    {
        try
        {
            File.Delete(_path + PrivateFile.TempSuffix);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Failures.Report(WriteArea, ex);
            return false;
        }
    }

    private bool TrySave(Document doc)
    {
        try
        {
            if (doc.IsEmpty)
            {
                File.Delete(_path + PrivateFile.TempSuffix);
                File.Delete(_path);
            }
            else PrivateFile.Replace(_path, stream => JsonSerializer.Serialize(stream, doc, Options));
            return true;
        }
        catch (DirectoryNotFoundException) when (doc.IsEmpty)
        {
            return true;   // nothing to keep and nowhere it was kept
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Failures.Report(WriteArea, ex);
            return false;
        }
    }
}
