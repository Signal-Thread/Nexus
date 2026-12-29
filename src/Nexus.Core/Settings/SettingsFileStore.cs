using System.Text.Json;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Settings;

/// <summary>
/// Saves an app's settings object (a <see cref="NexusSettings"/>) as JSON: atomically, with one
/// backup, owner-only on Unix, and never throwing. The typed loading side is
/// <see cref="SettingsFileStore{TSettings}"/>; this non-generic half lets shared services (the radio
/// player's delayed save) persist the settings without knowing the app's settings type.
/// </summary>
public abstract partial class SettingsFileStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private const string LoadArea = "Settings: load";
    private const string SaveArea = "Settings: save";
    private const string QuarantineArea = "Settings: set a damaged file aside";

    private readonly string _path;

    // Several owners save the one shared settings object (the app's Apply* calls, the radio's
    // debounced volume write). Serialize them so two writes can't collide on the file.
    private readonly object _writeGate = new();

    /// <param name="path">The settings file.</param>
    protected SettingsFileStore(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
    }

    /// <summary>The settings file this store reads and writes.</summary>
    public string Path => _path;

    /// <summary>
    /// True when the load found no settings file and no backup: the app has not run here before. Lets a new
    /// default reach new users without changing the app for those who never touched that setting.
    /// </summary>
    public bool IsNewInstall { get; private set; }

    /// <summary>
    /// Loads the settings, falling back to the backup and then to defaults; never throws. When
    /// <paramref name="legacyPath"/> is given, a file found only there is first moved here (see
    /// <see cref="TryMigrateLegacyFile"/>). Assigns and persists <see cref="NexusSettings.InstallId"/>
    /// on first load.
    /// </summary>
    protected TSettings LoadCore<TSettings>(string? legacyPath) where TSettings : NexusSettings, new()
    {
        _loadedFromBackup = false;
        // Reading the file again decides nothing yet: saves stay refused until MigrateSecrets is done with it.
        lock (_writeGate) _recovery = _recovery is null ? null : _recovery with { Reloaded = true };
        if (legacyPath is not null) TryMigrateLegacyFile(_path, legacyPath);

        IsNewInstall = !File.Exists(_path) && !File.Exists(BackupPath);
        var settings = LoadExisting<TSettings>(out var safeToPersist) ?? new TSettings();

        // Assign a stable anonymous id on first load and persist it. Skipped when the existing file
        // couldn't be read at all (as opposed to being absent or corrupt): saving defaults over a file
        // we merely failed to open would destroy it.
        if (string.IsNullOrWhiteSpace(settings.InstallId))
        {
            settings.InstallId = Guid.NewGuid().ToString("N");
            // Do not turn backup credentials into an apparently authoritative primary before migration.
            if (safeToPersist && !_loadedFromBackup) Save(settings);
        }
        return settings;
    }

    /// <summary>
    /// Reads the current settings without any side effect: no InstallId assignment, no legacy
    /// migration, no quarantine, no save. Falls back to the <c>.bak</c> file, then to defaults, and
    /// never throws. For read-only tools such as the CLI harness.
    /// </summary>
    protected TSettings PeekCore<TSettings>() where TSettings : NexusSettings, new()
    {
        foreach (var candidate in new[] { _path, _path + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var parsed = JsonSerializer.Deserialize<TSettings>(File.ReadAllText(candidate));
                if (parsed is not null) return parsed;
            }
            catch (Exception ex) { Failures.Report(LoadArea, ex); }
        }
        return new TSettings();
    }

    /// <summary>The single backup of the previous good file, kept beside it.</summary>
    private string BackupPath => _path + ".bak";

    /// <summary>
    /// Set when the settings file exists but could not be read at startup (an antivirus scan, another
    /// instance mid-replace). The session then runs on the backup or defaults, so a later save would
    /// replace the real file with those; saving is refused for the session instead.
    /// </summary>
    private volatile bool _primaryUnreadable;

    // A backup is useful for preferences but cannot establish that a credential is still current. Also true when an
    // earlier session loaded a backup and saved it before the secrets were settled.
    private bool _loadedFromBackup;

    /// <summary>Secrets the user has to decide about. While it is set nothing is saved, which would destroy the copy on disk.</summary>
    private Recovery? _recovery;

    /// <param name="Names">The secrets.</param>
    /// <param name="Conflicts">Those that differ from the stored ones.</param>
    /// <param name="Reloaded">The settings were read from disk again since, so the migration can be tried again.</param>
    private sealed record Recovery(IReadOnlyCollection<string> Names, IReadOnlyCollection<string> Conflicts, bool Reloaded);

    /// <summary>One migration at a time. Taken before <see cref="_writeGate"/>, never while holding it.</summary>
    private readonly object _migrationGate = new();

    /// <summary>Counts the saves, so that a migration can tell whether its settings are still the latest. Under <see cref="_writeGate"/>.</summary>
    private int _saves;

    /// <summary>A transient lock usually clears within a fraction of a second, so try a few times before giving up.</summary>
    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 3)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// Reads the settings file, never throwing. A file that exists but cannot be parsed is moved aside
    /// to <c>settings.json.corrupt-&lt;timestamp&gt;</c> (so the next save can't overwrite it) and the last
    /// good backup, if any, is used instead. Returns null when nothing usable exists.
    /// </summary>
    /// <param name="safeToPersist">False when the file exists but could not even be opened.</param>
    private TSettings? LoadExisting<TSettings>(out bool safeToPersist) where TSettings : NexusSettings
    {
        safeToPersist = true;
        if (!File.Exists(_path)) return TryLoadBackup<TSettings>();

        try
        {
            var parsed = JsonSerializer.Deserialize<TSettings>(ReadAllTextWithRetry(_path));
            if (parsed is not null)
            {
                _loadedFromBackup = parsed.RecoveredFromBackup;
                return parsed;
            }
            // "null" is valid JSON but not a settings document: treat like any other damage.
            QuarantineDamagedFile(new JsonException("the file held JSON null"));
        }
        catch (JsonException ex)
        {
            QuarantineDamagedFile(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked or unreadable right now (e.g. mid-replace by another instance). Leave the file
            // exactly as it is, and run on the backup or defaults for this session.
            Failures.Prompt(LoadArea,
                $"Your settings could not be read, so this session runs on a backup or the defaults and changes will not be saved. Close any program using {_path}, then restart.", ex);
            safeToPersist = false;
            _primaryUnreadable = true;
        }

        return TryLoadBackup<TSettings>();
    }

    private TSettings? TryLoadBackup<TSettings>() where TSettings : NexusSettings
    {
        try
        {
            if (!File.Exists(BackupPath)) return null;
            var restored = JsonSerializer.Deserialize<TSettings>(File.ReadAllText(BackupPath));
            if (restored is not null)
            {
                _loadedFromBackup = true;
                System.Diagnostics.Trace.TraceWarning($"Settings: restored from backup {BackupPath}");
            }
            return restored;
        }
        catch (JsonException ex)
        {
            Failures.Report(LoadArea, ex);
            // The defaults are next. It may be well-formed JSON all the same, which the later clean-up of old copies
            // would replace, so set it aside now.
            try { if (!_primaryUnreadable) QuarantineBackup(); }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException) { Failures.Report(QuarantineArea, move); }
            return null;
        }
        catch (Exception ex) { Failures.Report(LoadArea, ex); return null; }
    }

    /// <summary>Renames an unparseable settings file out of the way, keeping it for recovery.</summary>
    private void QuarantineDamagedFile(JsonException damage)
    {
        Failures.Report(LoadArea, damage);
        try
        {
            var target = $"{_path}.corrupt-{DateTime.UtcNow:yyyyMMddTHHmmssfff}";
            File.Move(_path, target);
            RestrictToOwner(target);
            System.Diagnostics.Trace.TraceError($"Settings: {_path} is damaged; kept a copy at {target} and starting from the backup or defaults");
        }
        catch (Exception ex)
        {
            Failures.Report(QuarantineArea, ex);
        }
    }

    /// <summary>
    /// One-time move of the settings file from the pre-existing Documents location to
    /// <paramref name="path"/>. Runs only when the store uses the default path and no file exists
    /// there yet. The legacy file (and its folder, when left empty) is removed so the settings
    /// stop syncing to cloud storage. Best-effort: any failure leaves the legacy file in place.
    /// </summary>
    internal static void TryMigrateLegacyFile(string path, string legacyPath)
    {
        try
        {
            if (File.Exists(path) || !File.Exists(legacyPath)) return;

            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) PrivateFile.CreateDirectory(dir);

            // Copy via a temp name + rename so a crash mid-copy can't leave a truncated
            // settings.json that would shadow the still-intact legacy file on the next run.
            var tmp = path + ".migrating";
            File.Copy(legacyPath, tmp, overwrite: true);
            RestrictToOwner(tmp); // the Documents copy may have been world-readable
            File.Move(tmp, path);
            File.Delete(legacyPath);

            var legacyDir = System.IO.Path.GetDirectoryName(legacyPath);
            if (!string.IsNullOrEmpty(legacyDir) && Directory.Exists(legacyDir)
                && Directory.GetFileSystemEntries(legacyDir).Length == 0)
                Directory.Delete(legacyDir);
        }
        catch (Exception ex)
        {
            // The legacy file survives any failure here, so nothing is lost — at worst the
            // migration retries on the next launch.
            Failures.Report("Settings: move from the old folder", ex);
        }
    }

    /// <summary>Saves <paramref name="settings"/>, best-effort (see <see cref="TrySave"/>).</summary>
    public void Save(NexusSettings settings) => TrySave(settings);

    /// <summary>
    /// Like <see cref="Save"/>, but reports whether the write succeeded, so a caller that saves on a
    /// delay can try again rather than silently lose the change. Never throws.
    /// </summary>
    public bool TrySave(NexusSettings settings) => SaveWithResult(settings).Saved;

    /// <summary>
    /// Like <see cref="TrySave"/>, and says why the write failed in words for the user, so that a settings window can stay
    /// open and show it. One call is one write. Never throws.
    /// </summary>
    public SettingsSaveResult SaveWithResult(NexusSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_writeGate)
        {
            if (_primaryUnreadable)
            {
                // The file on disk is the real settings and could not be read at startup; what is in
                // memory is a backup or defaults. Writing it would replace (and then, via the next
                // save's backup, destroy) the original — and with it any keys and tokens the app
                // keeps there — so nothing is saved until the app is restarted with a readable file.
                System.Diagnostics.Trace.TraceWarning($"Settings: not saving; {_path} could not be read at startup and would be overwritten.");
                return new(false, $"Your settings were not saved: {_path} could not be read when the app started, and saving now would overwrite it. Close any program using that file, then restart.");
            }

            if (_recovery is not null)
                return new(false, "Settings recovery needs a decision about old credentials. Restart and resolve credential recovery before saving.");

            string? tmp = null;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) PrivateFile.CreateDirectory(dir);
                var backupIsFree = TrySetAsideMalformedBackup();

                // Write the whole document to a sibling temp file, then swap it in, so a crash or power
                // loss mid-write leaves the previous settings intact instead of a truncated file (which
                // would lose everything the app keeps there, keys and tokens included).
                settings.RecoveredFromBackup = _loadedFromBackup;
                tmp = _path + PrivateFile.TempSuffix;
                using (var fs = PrivateFile.CreateNew(tmp))
                {
                    // The runtime type, so the app's own sections are written alongside the shared ones.
                    JsonSerializer.Serialize(fs, settings, settings.GetType(), Options);
                    fs.Flush(flushToDisk: true);
                }

                if (backupIsFree && File.Exists(_path))
                {
                    try
                    {
                        // Keeps exactly one backup: the previous good version.
                        File.Replace(tmp, _path, BackupPath, ignoreMetadataErrors: true);
                        RestrictToOwner(BackupPath);
                    }
                    catch (IOException ex)
                    {
                        Failures.Report("Settings: back up", ex);
                        // Replace can be refused (e.g. a scanner briefly holding the file); a plain
                        // overwrite-move is still atomic enough and keeps the save from being lost.
                        File.Move(tmp, _path, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tmp, _path, overwrite: true);
                }
                tmp = null;
                _saves++;
                UserPrompts.Clear(SaveArea);
                return new(true, null);
            }
            catch (Exception ex)
            {
                // A failed save must not crash the app. The disk is the user's to fix; anything else is ours.
                var error = $"Your settings could not be saved: {ex.Message} Check that the disk has room and that {_path} is not read-only.";
                if (ex is IOException or UnauthorizedAccessException)
                    Failures.Prompt(SaveArea, error, ex);
                else
                {
                    error = "Your settings could not be saved because of an error in the app. The log has the details.";
                    Failures.Report(SaveArea, ex);
                }
                if (tmp is not null) { try { File.Delete(tmp); } catch { /* the next save replaces it */ } }
                return new(false, error);
            }
        }
    }

    // --- Owner-only permissions. Settings files hold secrets (the Elite app's Inara key and Twitch EBS token), so on
    // Unix it must not be readable by other accounts, which the default umask would otherwise allow.
    // A no-op on Windows, where the per-user LocalAppData ACL already scopes the folder.

    private static void RestrictToOwner(string file)
    {
        if (OperatingSystem.IsWindows()) return;
        try { if (File.Exists(file)) File.SetUnixFileMode(file, PrivateFile.OwnerFile); }
        catch (Exception ex) { Failures.Report("Settings: restrict access", ex); }
    }
}

/// <summary>What came of <see cref="SettingsFileStore.SaveWithResult"/>.</summary>
/// <param name="Saved">The file now holds the settings. False: the previous file is untouched.</param>
/// <param name="Error">Why it was not saved and what to do about it, for the user; null when it was.</param>
public readonly record struct SettingsSaveResult(bool Saved, string? Error);

/// <summary>
/// A <see cref="SettingsFileStore"/> for one app's settings type: adds the typed <see cref="Load"/>
/// and <see cref="Peek"/>.
/// </summary>
/// <typeparam name="TSettings">The app's settings document.</typeparam>
public class SettingsFileStore<TSettings> : SettingsFileStore where TSettings : NexusSettings, new()
{
    private readonly string? _legacyPath;

    /// <param name="path">The settings file.</param>
    /// <param name="legacyPath">
    /// Where the file used to live, moved to <paramref name="path"/> on <see cref="Load"/> when only it
    /// exists; null for none.
    /// </param>
    public SettingsFileStore(string path, string? legacyPath = null) : base(path) => _legacyPath = legacyPath;

    /// <summary>Loads the settings (see <see cref="SettingsFileStore.LoadCore{TSettings}"/>). Never throws.</summary>
    public TSettings Load() => LoadCore<TSettings>(_legacyPath);

    /// <summary>Reads the settings without side effects (see <see cref="SettingsFileStore.PeekCore{TSettings}"/>). Never throws.</summary>
    public TSettings Peek() => PeekCore<TSettings>();

    /// <summary>
    /// Moves secrets an older version kept in the settings file into <paramref name="secrets"/>, and cleans the old copies
    /// beside the file (see <see cref="SettingsFileStore.ScrubStaleCopies"/>). Call it on every start after
    /// <see cref="Load"/>, off the UI thread: with nothing to move it only finishes a clean-up that was interrupted. A
    /// secret the store does not take stays in <paramref name="settings"/> and in the file, except untrusted recovery
    /// data from a backup, which is cleared in memory and requires an explicit decision before saving.
    /// </summary>
    /// <param name="settings">The loaded settings; the moved secrets are emptied in it.</param>
    /// <param name="secrets">Where they go.</param>
    /// <param name="legacy">Every secret the settings file ever held.</param>
    /// <param name="mayPrompt">See the remarks on <see cref="Secrets.ISecretStore"/>.</param>
    /// <param name="backupRecovery">Use the default unless the user explicitly chose to restore or discard backup
    /// credentials. Reload settings from disk before retrying an unresolved recovery; never use recovered legacy values
    /// listed in <see cref="SecretMigrationResult.RecoveryRequired"/>.</param>
    /// <param name="conflicts">The user's answer to <see cref="SecretMigrationResult.Conflicts"/>, given in the same way.</param>
    public SecretMigrationResult MigrateSecrets(TSettings settings, Secrets.ISecretStore secrets,
        IReadOnlyCollection<LegacySecret<TSettings>> legacy, bool mayPrompt = false,
        BackupSecretRecovery backupRecovery = BackupSecretRecovery.RequireDecision,
        SecretConflictChoice conflicts = SecretConflictChoice.RequireDecision)
        => MigrateSecretsCore(settings, secrets, legacy, mayPrompt, backupRecovery, conflicts);
}
