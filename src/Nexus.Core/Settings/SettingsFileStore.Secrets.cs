using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Core.Secrets;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Settings;

/// <summary>One secret an older version kept in the settings file, for <see cref="SettingsFileStore{TSettings}.MigrateSecrets"/>.</summary>
/// <typeparam name="TSettings">The app's settings document.</typeparam>
/// <param name="Name">Its name in the <see cref="ISecretStore"/>.</param>
/// <param name="JsonPath">Where it is in the file, property names joined by dots: <c>Uex.AppToken</c>.</param>
/// <param name="Get">Reads the old plaintext property.</param>
/// <param name="Clear">Empties that property.</param>
public sealed record LegacySecret<TSettings>(string Name, string JsonPath, Func<TSettings, string?> Get, Action<TSettings> Clear);

/// <summary>What became of the old plaintext secrets.</summary>
/// <param name="Pending">
/// The secrets still in the settings file, by name, and why: the store could not take them (keep using the settings
/// property only for authoritative primary settings), or, with <see cref="SecretOutcome.Ok"/>, it did but the settings
/// file could not be saved (read them from the store). Backup values in <see cref="SecretMigrationResult.RecoveryRequired"/>
/// must not be used; they require an explicit decision after reloading. The next start tries again.
/// </param>
/// <param name="StaleCopies">Whether old copies beside the settings file still hold them.</param>
public sealed record SecretMigrationResult(IReadOnlyDictionary<string, SecretOutcome> Pending, StaleCopyCleanup StaleCopies)
{
    /// <summary>Ambiguous legacy credentials from a backup, cleared in memory but preserved on disk until recovery is resolved.</summary>
    /// <remarks>Also holds <see cref="Conflicts"/>. Until they are resolved no settings are saved.</remarks>
    public IReadOnlyCollection<string> RecoveryRequired { get; init; } = [];

    /// <summary>
    /// The secrets of <see cref="RecoveryRequired"/> whose value in the settings file is not the stored one. An older
    /// version of the app may have saved a newer one there, or an old copy of the file was put back: only the user knows.
    /// </summary>
    public IReadOnlyCollection<string> Conflicts { get; init; } = [];

    /// <summary>No legacy plaintext setting is known to remain; see ISecretStore.IsEncrypted for destination protection.</summary>
    public bool IsComplete => RecoveryRequired.Count == 0 && Pending.Count == 0 && StaleCopies == StaleCopyCleanup.Clean;
}

/// <summary>How to handle a backup credential when the protected store confirms it is absent.</summary>
public enum BackupSecretRecovery
{
    /// <summary>Default: leave the backup intact and ask the user to decide. Never use its credential automatically.</summary>
    RequireDecision,
    /// <summary>After explicit user authorization, migrate the old backup credential when no protected value exists.</summary>
    RestoreWhenAbsent,
    /// <summary>After explicit user authorization, discard the old backup credential when no protected value exists.</summary>
    DiscardWhenAbsent,
}

/// <summary>Which value to keep when the settings file and the store hold different ones.</summary>
public enum SecretConflictChoice
{
    /// <summary>Default: change neither and ask the user to decide.</summary>
    RequireDecision,
    /// <summary>The user chose the one in the settings file. It replaces the stored one.</summary>
    UseFile,
    /// <summary>The user chose the stored one. The one in the settings file is removed.</summary>
    KeepStored,
}

/// <summary>How <see cref="SettingsFileStore.ScrubStaleCopies"/> ended.</summary>
public enum StaleCopyCleanup
{
    /// <summary>No copy is known to hold a secret any more.</summary>
    Clean,

    /// <summary>Nothing was touched: the settings file still holds a secret, or could not be read to check.</summary>
    NotMigrated,

    /// <summary>A copy could not be read, rewritten or deleted, so it may still hold one. Already reported.</summary>
    Incomplete,
}

public abstract partial class SettingsFileStore
{
    private const string ScrubArea = "Settings: remove secrets from old copies";

    /// <summary>
    /// Removes secrets from the copies kept beside the settings file, once the settings file itself no longer holds
    /// them. Safe on every start: it changes only copies that may hold one. Never throws.
    /// </summary>
    /// <param name="secretPaths">Where the secrets were, property names joined by dots: <c>Uex.AppToken</c>.</param>
    /// <remarks>
    /// <para><b>.bak</b> is what the next start falls back on, so it is replaced by a copy of the current settings rather
    /// than deleted.</para>
    /// <para><b>.corrupt-*</b> cannot reliably be parsed. A possibly secret-bearing copy may be the last one, so it is kept
    /// unless every credential it names is settled. Copies that do not mention secrets are kept for recovery.</para>
    /// <para><b>.tmp</b> and <b>.migrating</b> are only there after a crash, and are deleted.</para>
    /// <para>Copies the app did not make (backup software, a synced folder, the free space of the disk) are out of
    /// reach. A user who worries about those has to replace the key where it was issued.</para>
    /// </remarks>
    /// <param name="settledPaths">
    /// Those of <paramref name="secretPaths"/> whose old value nobody needs any more: the store holds one, or the user
    /// replaced or removed it. Null: none is known to be.
    /// </param>
    public StaleCopyCleanup ScrubStaleCopies(IReadOnlyCollection<string> secretPaths, IReadOnlyCollection<string>? settledPaths = null)
    {
        ArgumentNullException.ThrowIfNull(secretPaths);
        settledPaths ??= [];
        lock (_writeGate)
        {
            if (_primaryUnreadable || _recovery is not null) return StaleCopyCleanup.NotMigrated;
            byte[] current;
            try
            {
                if (!File.Exists(_path)) return StaleCopyCleanup.NotMigrated;
                current = File.ReadAllBytes(_path);
                if (HoldsSecret(current, secretPaths) != false) return StaleCopyCleanup.NotMigrated;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Failures.Report(ScrubArea, ex);
                return StaleCopyCleanup.NotMigrated;
            }

            var clean = Scrub(() =>
            {
                var quarantined = QuarantineMalformedBackup();
                if (quarantined || File.Exists(BackupPath) && HoldsSecret(File.ReadAllBytes(BackupPath), secretPaths) != false)
                    PrivateFile.Replace(BackupPath, stream => stream.Write(current));
            });
            foreach (var leftover in new[] { _path + PrivateFile.TempSuffix, BackupPath + PrivateFile.TempSuffix, _path + ".migrating" })
                clean &= Scrub(() => File.Delete(leftover));
            // Do not use clean &= Scrub(...) if the callback also updates clean: compound
            // assignment captures the old value and can overwrite a nested failure.
            var quarantineScanClean = Scrub(() =>
            {
                var full = System.IO.Path.GetFullPath(_path);
                var pattern = System.IO.Path.GetFileName(full) + ".corrupt-*";
                foreach (var damaged in Directory.GetFiles(System.IO.Path.GetDirectoryName(full)!, pattern))
                {
                    var copyClean = Scrub(() =>
                    {
                        var contents = File.ReadAllText(damaged);
                        var mentioned = secretPaths.Where(path => MayMentionSecret(contents, [path])).ToArray();
                        if (mentioned.Length == 0) return;
                        if (mentioned.All(path => settledPaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
                        {
                            File.Delete(damaged);
                            return;
                        }
                        // This may be the only recoverable copy, even if defaults were saved as a
                        // new primary on an earlier run. Keep it until the credentials are secured.
                        clean = false;
                        Failures.Report(ScrubArea, new InvalidDataException("A damaged settings copy may contain a credential not yet verified in the secret store. It was kept for recovery."));
                    });
                    clean &= copyClean;
                }
            });
            clean &= quarantineScanClean;
            return clean ? StaleCopyCleanup.Clean : StaleCopyCleanup.Incomplete;
        }
    }

    // A corrupt backup may hold the last recoverable copy of a credential not in the primary.
    // Move it into the same durable quarantine before ANY save can overwrite it. The later
    // verified cleanup can delete it.
    private bool QuarantineMalformedBackup()
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(BackupPath); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (HoldsSecret(bytes, []) is not null) return false;
        QuarantineBackup();
        return true;
    }

    /// <summary>
    /// False when the backup is in use (a virus scanner, a program that syncs the folder), so what is in it is not known.
    /// The save goes on, but must leave that backup as it is rather than replace it.
    /// </summary>
    private bool TrySetAsideMalformedBackup()
    {
        try { QuarantineMalformedBackup(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Failures.Report("Settings: back up", ex);
            return false;
        }
    }

    private void QuarantineBackup()
    {
        var quarantine = $"{_path}.corrupt-backup-{Guid.NewGuid():N}";
        File.Move(BackupPath, quarantine);
        RestrictToOwner(quarantine);
    }

    /// <summary>One step of the clean-up, so that a file in use does not keep the others from being cleaned.</summary>
    private static bool Scrub(Action step)
    {
        try { step(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Failures.Report(ScrubArea, ex);
            return false;
        }
    }

    /// <summary>Whether the document has a value at any of the paths; null when it is not a settings document at all.</summary>
    private static bool? HoldsSecret(byte[] json, IEnumerable<string> paths)
    {
        try
        {
            var utf8 = json.AsMemory();
            if (utf8.Span.StartsWith("\uFEFF"u8)) utf8 = utf8[3..];
            using var document = JsonDocument.Parse(utf8);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            return paths.Any(path => HasValue(document.RootElement, path.Split('.')));
        }
        catch (JsonException) { return null; }   // not reported: the caller treats it as "may hold one", and loading reports damage
    }

    /// <summary>Follows every property that matches, whatever its case: a repeated one would hide a value otherwise.</summary>
    private static bool HasValue(JsonElement element, ReadOnlySpan<string> path)
    {
        if (path.IsEmpty)
            return element.ValueKind != JsonValueKind.Null && !(element.ValueKind == JsonValueKind.String && element.GetString() is "");
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(path[0], StringComparison.OrdinalIgnoreCase) && HasValue(property.Value, path[1..])) return true;
        return false;
    }

    /// <summary>Whether damaged text names one of the secrets with anything but <c>null</c> or <c>""</c> after it.</summary>
    private static bool MayMentionSecret(string text, IEnumerable<string> paths)
        => paths.Select(path => path[(path.LastIndexOf('.') + 1)..]).Any(property =>
            Regex.IsMatch(text, $"{Regex.Escape(property)}(?!\"\\s*:\\s*(null|\"\")\\s*[,}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    /// <summary>
    /// Moves plaintext secrets into <paramref name="secrets"/>, in an order a crash cannot hurt: each is written to the
    /// store and read back; only then are they emptied in the settings and those saved; only then are the old copies
    /// cleaned.
    /// </summary>
    /// <remarks>
    /// The store may wait for a person, so it is never asked while <see cref="_writeGate"/> is held: other saves go on
    /// meanwhile (or are refused, while a recovery is unresolved).
    /// </remarks>
    private protected SecretMigrationResult MigrateSecretsCore<TSettings>(TSettings settings, ISecretStore secrets,
        IReadOnlyCollection<LegacySecret<TSettings>> legacy, bool mayPrompt, BackupSecretRecovery backupRecovery,
        SecretConflictChoice conflicts) where TSettings : NexusSettings
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(legacy);

        lock (_migrationGate)
        {
            bool unreadable, fromBackup;
            int savesBefore;
            IReadOnlyCollection<string> disputed;
            lock (_writeGate)
            {
                // The previous call cleared untrusted values from this object. Reload from disk before
                // trying again; an empty in-memory field is not proof that the backup was resolved.
                if (_recovery is { Reloaded: false })
                    return new(new Dictionary<string, SecretOutcome>(), StaleCopyCleanup.NotMigrated)
                    { RecoveryRequired = _recovery.Names, Conflicts = _recovery.Conflicts };
                (unreadable, fromBackup, savesBefore) = (_primaryUnreadable, _loadedFromBackup, _saves);
                disputed = _recovery?.Conflicts ?? [];
            }

            var pending = new Dictionary<string, SecretOutcome>();
            var moved = new List<LegacySecret<TSettings>>();
            var undecided = new List<string>();
            var differing = new List<string>();

            foreach (var secret in legacy)
            {
                if (secret.Get(settings) is not { Length: > 0 } value) continue;
                var (outcome, differs) = unreadable ? (SecretOutcome.Failed, false)
                    : fromBackup ? (RecoverFromBackup(secrets, secret.Name, value, mayPrompt, backupRecovery), false)
                    : MoveFromFile(secrets, secret.Name, value, mayPrompt, conflicts, disputed.Contains(secret.Name));
                if (differs) differing.Add(secret.Name);
                if (outcome != SecretOutcome.Ok && (unreadable || fromBackup || differs))
                {
                    undecided.Add(secret.Name);
                    // Never let a consumer use a stale credential while recovery is unresolved.
                    // Keep the file on disk untouched until the user chooses how to proceed.
                    secret.Clear(settings);
                }

                if (outcome == SecretOutcome.Ok) moved.Add(secret);
                else pending[secret.Name] = outcome;
            }

            // A damaged copy may go once the store has what it names, or the user just gave that up.
            var settled = HasDamagedCopy()
                ? legacy.Where(s => fromBackup && backupRecovery == BackupSecretRecovery.DiscardWhenAbsent && moved.Contains(s)
                    || secrets.Read(s.Name, mayPrompt).Status == SecretReadStatus.Found).Select(s => s.JsonPath).ToArray()
                : [];

            foreach (var secret in moved) secret.Clear(settings);
            lock (_writeGate)
            {
                if (undecided.Count > 0)
                {
                    _recovery = new([.. undecided], [.. differing], Reloaded: false);
                    return new(pending, StaleCopyCleanup.NotMigrated) { RecoveryRequired = _recovery.Names, Conflicts = _recovery.Conflicts };
                }

                // Every secret of a backup is settled here, so the saved file counts as current again.
                _recovery = null;
                _loadedFromBackup = false;
                // Settings saved in the meantime are newer than these, so they stay. They still hold the secrets, which
                // their owner reads from the store from now on, as after a save that failed.
                if ((moved.Count > 0 || fromBackup) && (_saves != savesBefore || !TrySave(settings)))
                {
                    _loadedFromBackup = fromBackup;
                    foreach (var secret in moved) pending[secret.Name] = SecretOutcome.Ok;
                }
                return new(pending, ScrubStaleCopies([.. legacy.Select(secret => secret.JsonPath)], settled));
            }
        }
    }

    /// <summary>Whether a set-aside copy exists, or the backup is about to become one.</summary>
    private bool HasDamagedCopy()
    {
        try
        {
            var full = System.IO.Path.GetFullPath(_path);
            return Directory.GetFiles(System.IO.Path.GetDirectoryName(full)!, System.IO.Path.GetFileName(full) + ".corrupt-*").Length > 0
                || File.Exists(BackupPath) && HoldsSecret(File.ReadAllBytes(BackupPath), []) is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }   // the clean-up meets it again and reports it
    }

    /// <summary>
    /// A backup might contain a revoked or superseded credential. An existing protected value always wins, and absence
    /// alone does not authorize restoring the old one.
    /// </summary>
    private static SecretOutcome RecoverFromBackup(ISecretStore secrets, string name, string value, bool mayPrompt, BackupSecretRecovery choice)
    {
        var read = secrets.Read(name, mayPrompt);
        return read.Status switch
        {
            SecretReadStatus.Found => SecretOutcome.Ok,
            SecretReadStatus.Absent when choice == BackupSecretRecovery.RestoreWhenAbsent => WriteAndVerify(secrets, name, value, mayPrompt),
            SecretReadStatus.Absent when choice == BackupSecretRecovery.DiscardWhenAbsent => SecretOutcome.Ok,
            SecretReadStatus.Unavailable => read.Outcome,
            _ => SecretOutcome.Failed,
        };
    }

    /// <summary>
    /// The settings file itself holds a value. When the store has another, either may be the newer one (see
    /// <see cref="SecretMigrationResult.Conflicts"/>), so neither is lost without a decision that was carried out.
    /// </summary>
    /// <param name="disputed">It is known to differ from an earlier call, even if the store does not answer now.</param>
    private static (SecretOutcome Outcome, bool Differs) MoveFromFile(ISecretStore secrets, string name, string value, bool mayPrompt, SecretConflictChoice choice, bool disputed)
    {
        var read = secrets.Read(name, mayPrompt);
        if (read.Status == SecretReadStatus.Unavailable) return (read.Outcome, disputed);
        if (read.Status == SecretReadStatus.Found && read.Value != value)
        {
            if (choice == SecretConflictChoice.RequireDecision) return (SecretOutcome.Failed, true);
            if (choice == SecretConflictChoice.KeepStored) return (SecretOutcome.Ok, false);
            var replaced = WriteAndVerify(secrets, name, value, mayPrompt);
            return (replaced, replaced != SecretOutcome.Ok);
        }
        return (WriteAndVerify(secrets, name, value, mayPrompt), false);
    }

    private static SecretOutcome WriteAndVerify(ISecretStore secrets, string name, string value, bool mayPrompt)
    {
        if (secrets.Read(name, mayPrompt).Value == value) return SecretOutcome.Ok;
        var written = secrets.TryWrite(name, value, mayPrompt);
        if (written != SecretOutcome.Ok) return written;
        var read = secrets.Read(name, mayPrompt);
        if (read.Status == SecretReadStatus.Unavailable) return read.Outcome;
        return read.Value == value ? SecretOutcome.Ok : SecretOutcome.Failed;
    }
}
