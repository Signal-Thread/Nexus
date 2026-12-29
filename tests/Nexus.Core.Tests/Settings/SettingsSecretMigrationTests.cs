using System.Text.Json;
using Nexus.Core.Secrets;
using Nexus.Core.Settings;
using Nexus.Core.Tests.Secrets;

namespace Nexus.Core.Tests.Settings;

public sealed class SettingsSecretMigrationTests : IDisposable
{
    private sealed class AppSettings : NexusSettings
    {
        public OnlineSettings Online { get; set; } = new();
        public string? Passphrase { get; set; }
        public string? Theme { get; set; }
    }

    private sealed class OnlineSettings
    {
        public string? Token { get; set; }
    }

    private const string Token = "made-up-token";
    private const string Phrase = "made-up-phrase";

    private static readonly LegacySecret<AppSettings>[] Legacy =
    [
        new("token", "Online.Token", s => s.Online.Token, s => s.Online.Token = null),
        new("passphrase", "Passphrase", s => s.Passphrase, s => s.Passphrase = null),
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("nexus-secret-move-").FullName;
    private readonly FakeSecretStore _secrets = new();

    private string SettingsPath => Path.Combine(_root, "settings.json");
    private string BackupPath => SettingsPath + ".bak";

    public SettingsSecretMigrationTests() => WriteOld(SettingsPath, "dark");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void WriteOld(string path, string theme)
        => File.WriteAllText(path, JsonSerializer.Serialize(new AppSettings
        {
            InstallId = "abc", Theme = theme, Passphrase = Phrase, Online = { Token = Token },
        }));

    private (AppSettings Settings, SecretMigrationResult Result) Start()
    {
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();
        return (settings, store.MigrateSecrets(settings, _secrets, Legacy));
    }

    /// <summary>The files in the folder that still hold either secret.</summary>
    private string[] FilesWithSecrets => [.. Directory.GetFiles(_root)
        .Where(f => File.ReadAllText(f) is var text && (text.Contains(Token) || text.Contains(Phrase)))
        .Select(f => Path.GetFileName(f)!).Order()];

    [Fact]
    public void Moves_the_secrets_and_leaves_none_in_any_file()
    {
        WriteOld(BackupPath, "older");
        File.WriteAllText(SettingsPath + ".tmp", Token);
        File.WriteAllText(SettingsPath + ".migrating", Token);
        File.WriteAllText(SettingsPath + ".corrupt-20260101T000000000", $$"""{"Online":{"Token":"{{Token}}"},""");

        var (settings, result) = Start();

        Assert.True(result.IsComplete);
        Assert.Equal(Token, _secrets.Values["token"]);
        Assert.Equal(Phrase, _secrets.Values["passphrase"]);
        Assert.Null(settings.Online.Token);
        Assert.Equal("dark", settings.Theme);
        Assert.Empty(FilesWithSecrets);
        Assert.Equal(["settings.json", "settings.json.bak"], Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order());
        // Still a backup: the current settings, not an empty file.
        Assert.Equal("dark", JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(BackupPath))!.Theme);
    }

    [Fact]
    public void The_plaintext_is_still_on_disk_while_the_store_is_being_written()
    {
        _secrets.OnWrite = _ =>
        {
            Assert.Equal(["settings.json"], FilesWithSecrets);
            return SecretOutcome.Ok;
        };

        Assert.True(Start().Result.IsComplete);
        Assert.Equal(2, _secrets.Writes);
    }

    [Theory]
    [InlineData(SecretOutcome.Locked)]
    [InlineData(SecretOutcome.NotAvailable)]
    [InlineData(SecretOutcome.Failed)]
    public void A_store_that_cannot_take_them_changes_nothing(SecretOutcome state)
    {
        WriteOld(BackupPath, "older");
        var before = File.ReadAllBytes(SettingsPath);
        _secrets.State = state;

        var (settings, result) = Start();

        Assert.Equal(state, result.Pending["token"]);
        Assert.Equal(StaleCopyCleanup.NotMigrated, result.StaleCopies);
        Assert.Equal(Token, settings.Online.Token);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
        Assert.Equal(["settings.json", "settings.json.bak"], FilesWithSecrets);
    }

    [Fact]
    public void A_store_that_loses_what_it_was_given_is_caught_by_reading_back()
    {
        _secrets.LosesWrites = true;

        var (settings, result) = Start();

        Assert.Equal(SecretOutcome.Failed, result.Pending["token"]);
        Assert.Equal(Phrase, settings.Passphrase);
        Assert.Equal(["settings.json"], FilesWithSecrets);
    }

    [Fact]
    public void One_secret_that_fails_keeps_its_plaintext_until_the_next_start_moves_it()
    {
        _secrets.OnWrite = name => name == "token" ? SecretOutcome.Failed : SecretOutcome.Ok;
        var (settings, result) = Start();
        Assert.Equal(["token"], result.Pending.Keys);
        Assert.Equal(Token, settings.Online.Token);
        Assert.Null(settings.Passphrase);

        _secrets.OnWrite = null;
        Assert.True(Start().Result.IsComplete);
        Assert.Empty(FilesWithSecrets);
    }

    [Fact]
    public void A_crash_after_the_save_is_cleaned_up_at_the_next_start()
    {
        // What that crash leaves: clean settings, and the previous version with the secrets as the backup.
        File.WriteAllText(SettingsPath, """{"InstallId":"abc","Theme":"dark"}""");
        WriteOld(BackupPath, "older");

        Assert.True(Start().Result.IsComplete);

        Assert.Empty(FilesWithSecrets);
        Assert.Equal(0, _secrets.Writes);
    }

    [Fact]
    public void A_settings_file_that_cannot_be_saved_is_pending_and_the_store_has_the_secrets()
    {
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();
        Directory.CreateDirectory(SettingsPath + ".tmp");   // in the way of the temporary file

        var result = store.MigrateSecrets(settings, _secrets, Legacy);

        Assert.Equal(SecretOutcome.Ok, result.Pending["token"]);
        Assert.False(result.IsComplete);
        Assert.Equal(Token, _secrets.Values["token"]);
        Assert.Equal(["settings.json"], FilesWithSecrets);
    }

    [Fact]
    public void Settings_that_could_not_be_opened_are_not_moved_from_their_backup()
    {
        WriteOld(BackupPath, "older");
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (_, result) = Start();
            Assert.Equal(SecretOutcome.Failed, result.Pending["token"]);
            Assert.Equal(StaleCopyCleanup.NotMigrated, result.StaleCopies);
        }
        Assert.Empty(_secrets.Values);
        Assert.Equal(["settings.json", "settings.json.bak"], FilesWithSecrets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_from_a_missing_or_corrupt_primary_never_overwrites_newer_protected_values(bool corrupt)
    {
        WriteOld(BackupPath, "older");
        if (corrupt) File.WriteAllText(SettingsPath, "not json");
        else File.Delete(SettingsPath);
        _secrets.Values["token"] = "newer-token";
        _secrets.Values["passphrase"] = "newer-phrase";

        var (settings, result) = Start();

        Assert.True(result.IsComplete);
        Assert.Equal("newer-token", _secrets.Values["token"]);
        Assert.Equal("newer-phrase", _secrets.Values["passphrase"]);
        Assert.Equal(0, _secrets.Writes);
        Assert.Null(settings.Online.Token);
        Assert.Null(settings.Passphrase);
        Assert.Empty(FilesWithSecrets);
        Assert.Equal("older", settings.Theme);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_backup_cannot_resurrect_an_absent_credential_without_a_decision(bool corrupt)
    {
        WriteOld(BackupPath, "older");
        if (corrupt) File.WriteAllText(SettingsPath, "not json");
        else File.Delete(SettingsPath);
        var backupBefore = File.ReadAllBytes(BackupPath);
        _secrets.Values["passphrase"] = "newer-phrase";
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();

        var result = store.MigrateSecrets(settings, _secrets, Legacy);

        Assert.False(result.IsComplete);
        Assert.Equal(["token"], result.RecoveryRequired);
        Assert.Null(settings.Online.Token);
        Assert.Null(settings.Passphrase);
        Assert.False(store.TrySave(settings));
        Assert.False(store.MigrateSecrets(settings, _secrets, Legacy).IsComplete);
        Assert.Equal(0, _secrets.Writes);
        Assert.False(_secrets.Values.ContainsKey("token"));
        Assert.Equal("newer-phrase", _secrets.Values["passphrase"]);
        Assert.Equal(backupBefore, File.ReadAllBytes(BackupPath));
        Assert.False(File.Exists(SettingsPath));
    }

    [Theory]
    [InlineData(BackupSecretRecovery.RestoreWhenAbsent)]
    [InlineData(BackupSecretRecovery.DiscardWhenAbsent)]
    public void Explicit_backup_recovery_never_replaces_an_existing_protected_value(BackupSecretRecovery choice)
    {
        WriteOld(BackupPath, "older");
        File.Delete(SettingsPath);
        _secrets.Values["passphrase"] = "newer-phrase";
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();

        var result = store.MigrateSecrets(settings, _secrets, Legacy, backupRecovery: choice);

        Assert.True(result.IsComplete);
        Assert.Equal("newer-phrase", _secrets.Values["passphrase"]);
        if (choice == BackupSecretRecovery.RestoreWhenAbsent)
            Assert.Equal(Token, _secrets.Values["token"]);
        else Assert.False(_secrets.Values.ContainsKey("token"));
        Assert.Null(settings.Online.Token);
        Assert.Empty(FilesWithSecrets);
    }

    [Fact]
    public void A_locked_store_does_not_make_old_backup_values_live_even_with_explicit_restore()
    {
        WriteOld(BackupPath, "older");
        File.Delete(SettingsPath);
        _secrets.State = SecretOutcome.Locked;
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();

        var result = store.MigrateSecrets(settings, _secrets, Legacy, backupRecovery: BackupSecretRecovery.RestoreWhenAbsent);

        Assert.Equal(SecretOutcome.Locked, result.Pending["token"]);
        Assert.Contains("token", result.RecoveryRequired);
        Assert.Null(settings.Online.Token);
        Assert.Equal(0, _secrets.Writes);
        Assert.False(store.TrySave(settings));
        Assert.Equal(["settings.json.bak"], FilesWithSecrets);
    }

    [Fact]
    public void A_backup_missing_install_id_is_not_promoted_to_authoritative_plaintext()
    {
        File.WriteAllText(BackupPath, JsonSerializer.Serialize(new { Online = new { Token } }));
        File.Delete(SettingsPath);

        var (settings, result) = Start();

        Assert.False(result.IsComplete);
        Assert.Contains("token", result.RecoveryRequired);
        Assert.False(File.Exists(SettingsPath));
        Assert.Null(settings.Online.Token);
        Assert.Equal(0, _secrets.Writes);
    }

    [Fact]
    public void Copies_without_a_secret_are_kept()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc","Theme":"dark"}""");
        const string backup = """{"InstallId":"abc","Theme":"older","Online":{"Token":null},"Passphrase":""}""";
        File.WriteAllText(BackupPath, backup);
        var emptied = SettingsPath + ".corrupt-1";
        File.WriteAllText(emptied, """{"Theme":"x","Online":{"Token":null},"Passphrase":"",""");
        var unrelated = SettingsPath + ".corrupt-2";
        File.WriteAllText(unrelated, """{"Theme":"x",""");

        Assert.Equal(StaleCopyCleanup.Clean, Start().Result.StaleCopies);

        Assert.Equal(backup, File.ReadAllText(BackupPath));
        Assert.True(File.Exists(emptied));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void A_malformed_backup_is_quarantined_and_not_destroyed_until_its_credential_is_secured()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc","Theme":"dark"}""");
        var malformed = $$"""{"Passphrase":"{{Phrase}}",""";
        File.WriteAllText(BackupPath, malformed);

        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);
        var preserved = Assert.Single(Directory.GetFiles(_root, "settings.json.corrupt-backup-*"));
        Assert.Equal(malformed, File.ReadAllText(preserved));
        Assert.Equal(File.ReadAllText(SettingsPath), File.ReadAllText(BackupPath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(BackupPath));

        _secrets.Values["passphrase"] = Phrase;
        Assert.True(Start().Result.IsComplete);
        Assert.False(File.Exists(preserved));
    }

    [Fact]
    public void When_primary_and_backup_are_corrupt_the_default_save_preserves_both_recovery_copies()
    {
        File.WriteAllText(SettingsPath, $$"""{"Online":{"Token":"{{Token}}"},""");
        var malformed = $$"""{"Passphrase":"{{Phrase}}",""";
        File.WriteAllText(BackupPath, malformed);

        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);
        var preserved = Assert.Single(Directory.GetFiles(_root, "settings.json.corrupt-backup-*"));
        Assert.Equal(malformed, File.ReadAllText(preserved));
        Assert.Equal(2, FilesWithSecrets.Length);
        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);

        _secrets.Values["token"] = Token;
        _secrets.Values["passphrase"] = Phrase;
        Assert.True(Start().Result.IsComplete);
        Assert.Empty(FilesWithSecrets);
    }

    [Fact]
    public void A_copy_in_use_is_reported_as_incomplete_and_the_others_are_still_cleaned()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc"}""");
        WriteOld(BackupPath, "older");
        WriteOld(SettingsPath + ".corrupt-1", "x");
        _secrets.Values["token"] = Token;
        _secrets.Values["passphrase"] = Phrase;
        using (new FileStream(BackupPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);

        Assert.Equal(["settings.json.bak"], FilesWithSecrets);
        Assert.True(Start().Result.IsComplete);
        Assert.Empty(FilesWithSecrets);
    }

    [Fact]
    public void Corrupt_primary_without_a_backup_keeps_its_only_credential_copy_across_restarts()
    {
        var corrupt = $$"""{"Online":{"Token":"{{Token}}"},""";
        File.WriteAllText(SettingsPath, corrupt);

        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);
        var quarantine = Assert.Single(Directory.GetFiles(_root, "settings.json.corrupt-*"));
        Assert.Equal(corrupt, File.ReadAllText(quarantine));
        Assert.Empty(_secrets.Values);

        // A clean primary now exists, but is not evidence that the old credential was secured.
        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);
        Assert.Equal(corrupt, File.ReadAllText(quarantine));

        _secrets.Values["token"] = "new-protected-token";
        Assert.True(Start().Result.IsComplete);
        Assert.False(File.Exists(quarantine));
    }

    [Fact]
    public void Unreadable_quarantine_marks_cleanup_incomplete_and_does_not_block_other_copies()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc"}""");
        var locked = SettingsPath + ".corrupt-locked";
        var another = SettingsPath + ".corrupt-other";
        WriteOld(locked, "older");
        WriteOld(another, "older");
        _secrets.Values["token"] = Token;
        _secrets.Values["passphrase"] = Phrase;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);
            Assert.True(File.Exists(locked));
            Assert.False(File.Exists(another));
        }
        Assert.True(Start().Result.IsComplete);
        Assert.Empty(FilesWithSecrets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Settings_saved_before_the_migration_are_still_known_to_come_from_a_backup_after_a_restart(bool protectedValue)
    {
        WriteOld(BackupPath, "older");
        File.WriteAllText(SettingsPath, "not json");
        if (protectedValue) _secrets.Values["token"] = _secrets.Values["passphrase"] = "newer";
        // Any other owner of the settings (a volume change) can save first, and the app can close before it migrates.
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        Assert.True(store.TrySave(store.Load()));

        var (settings, result) = Start();

        Assert.Equal(protectedValue, result.IsComplete);
        Assert.Equal(protectedValue ? [] : ["token", "passphrase"], result.RecoveryRequired);
        Assert.Equal(0, _secrets.Writes);
        Assert.Null(settings.Online.Token);
    }

    [Fact]
    public void Secrets_that_would_become_an_unencrypted_file_stay_put_until_the_user_agrees()
    {
        var store = new FallbackSecretStore(_secrets, Path.Combine(_root, "store", "secrets.json"));
        Assert.Equal(SecretOutcome.Ok, store.TryWrite("another", "made-up-other"));
        _secrets.State = SecretOutcome.NotAvailable;
        SecretMigrationResult Migrate()
        {
            var file = new SettingsFileStore<AppSettings>(SettingsPath);
            return file.MigrateSecrets(file.Load(), store, Legacy);
        }

        Assert.Equal(SecretOutcome.WouldBeUnencrypted, Migrate().Pending["token"]);
        Assert.Equal(["settings.json"], FilesWithSecrets);

        Assert.Equal(SecretOutcome.Ok, store.TryWrite("token", Token, allowUnencrypted: true));
        Assert.Equal(SecretOutcome.Ok, store.TryWrite("passphrase", Phrase, allowUnencrypted: true));
        Assert.True(Migrate().IsComplete);
        Assert.Equal(Token, store.Read("token").Value);
        Assert.Empty(FilesWithSecrets);
    }

    [Fact]
    public void Once_a_recovery_is_resolved_the_settings_file_is_authoritative_again()
    {
        WriteOld(BackupPath, "older");
        File.Delete(SettingsPath);
        _secrets.Values["token"] = _secrets.Values["passphrase"] = "newer";
        Assert.True(Start().Result.IsComplete);

        // An older version of the app puts a value back.
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();
        settings.Online.Token = Token;
        Assert.True(store.TrySave(settings));

        // From a backup the stored value would win without a question.
        Assert.Equal(["token"], Start().Result.Conflicts);
    }

    [Theory]
    [InlineData(SecretConflictChoice.UseFile, Token)]
    [InlineData(SecretConflictChoice.KeepStored, "stored-token")]
    public void A_file_and_a_store_that_differ_need_a_decision(SecretConflictChoice choice, string kept)
    {
        _secrets.Values["token"] = "stored-token";
        var before = File.ReadAllBytes(SettingsPath);
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var settings = store.Load();

        var result = store.MigrateSecrets(settings, _secrets, Legacy);

        Assert.Equal(["token"], result.Conflicts);
        Assert.Equal(["token"], result.RecoveryRequired);
        Assert.Equal("stored-token", _secrets.Values["token"]);
        Assert.Null(settings.Online.Token);
        Assert.False(store.TrySave(settings));
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));

        Assert.True(store.MigrateSecrets(store.Load(), _secrets, Legacy, conflicts: choice).IsComplete);
        Assert.Equal(kept, _secrets.Values["token"]);
        Assert.Empty(FilesWithSecrets);
        Assert.True(store.TrySave(settings));
    }

    [Theory]
    [InlineData(SecretConflictChoice.UseFile, true)]
    [InlineData(SecretConflictChoice.UseFile, false)]
    [InlineData(SecretConflictChoice.KeepStored, true)]
    public void A_decision_that_could_not_be_carried_out_is_still_open(SecretConflictChoice choice, bool locked)
    {
        _secrets.Values["token"] = "stored-token";
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        store.MigrateSecrets(store.Load(), _secrets, Legacy);
        if (locked) _secrets.State = SecretOutcome.Locked;
        else _secrets.OnWrite = _ => SecretOutcome.Failed;

        var settings = store.Load();
        var result = store.MigrateSecrets(settings, _secrets, Legacy, conflicts: choice);

        Assert.Equal(["token"], result.Conflicts);
        Assert.False(store.TrySave(settings));
        Assert.Equal(["settings.json"], FilesWithSecrets);

        (_secrets.State, _secrets.OnWrite) = (SecretOutcome.Ok, null);
        Assert.True(store.MigrateSecrets(store.Load(), _secrets, Legacy, conflicts: choice).IsComplete);
        Assert.Equal(choice == SecretConflictChoice.UseFile ? Token : "stored-token", _secrets.Values["token"]);
    }

    [Fact]
    public void Reading_the_file_again_does_not_let_a_save_destroy_the_backup_before_the_decision_is_carried_out()
    {
        WriteOld(BackupPath, "older");
        File.Delete(SettingsPath);
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var live = store.Load();
        Assert.NotEmpty(store.MigrateSecrets(live, _secrets, Legacy).RecoveryRequired);

        var again = store.Load();
        Assert.False(store.TrySave(live));
        _secrets.OnWrite = _ =>
        {
            Assert.False(SaveElsewhere(store, live));
            return SecretOutcome.Ok;
        };

        Assert.True(store.MigrateSecrets(again, _secrets, Legacy, backupRecovery: BackupSecretRecovery.RestoreWhenAbsent).IsComplete);
        Assert.Equal((Token, Phrase), (_secrets.Values["token"], _secrets.Values["passphrase"]));
        Assert.True(store.TrySave(live));
    }

    [Fact]
    public void Settings_saved_while_the_store_is_busy_are_neither_held_up_nor_overwritten()
    {
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        var (live, copy) = (store.Load(), store.Load());
        live.Theme = "changed meanwhile";
        _secrets.OnWrite = _ =>
        {
            Assert.True(SaveElsewhere(store, live));
            return SecretOutcome.Ok;
        };

        var result = store.MigrateSecrets(copy, _secrets, Legacy);

        Assert.Equal(SecretOutcome.Ok, result.Pending["token"]);
        Assert.False(result.IsComplete);
        Assert.Equal("changed meanwhile", store.Peek().Theme);
        _secrets.OnWrite = null;
        Assert.True(Start().Result.IsComplete);
        Assert.Equal("changed meanwhile", store.Peek().Theme);
        Assert.Empty(FilesWithSecrets);
    }

    /// <summary>Saves as another thread would, which must not have to wait for the store.</summary>
    private static bool SaveElsewhere(SettingsFileStore store, NexusSettings settings)
    {
        var save = Task.Run(() => store.TrySave(settings));
        Assert.True(save.Wait(TimeSpan.FromSeconds(10)), "The save waited for the credential store.");
        return save.Result;
    }

    [Fact]
    public void Discarding_the_old_credentials_discards_the_damaged_copy_too()
    {
        WriteOld(BackupPath, "older");
        File.WriteAllText(SettingsPath, $$"""{"Online":{"Token":"{{Token}}"},"Passphrase":"{{Phrase}}",""");
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        store.MigrateSecrets(store.Load(), _secrets, Legacy);
        Assert.Contains(FilesWithSecrets, f => f.Contains(".corrupt-"));

        Assert.True(store.MigrateSecrets(store.Load(), _secrets, Legacy, backupRecovery: BackupSecretRecovery.DiscardWhenAbsent).IsComplete);

        Assert.Empty(FilesWithSecrets);
        Assert.Empty(_secrets.Values);
    }

    [Fact]
    public void A_damaged_copy_goes_once_every_credential_it_names_is_settled()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc"}""");
        var damaged = SettingsPath + ".corrupt-1";
        File.WriteAllText(damaged, $$"""{"Online":{"Token":"{{Token}}"},"Passphrase":"{{Phrase}}",""");
        var store = new SettingsFileStore<AppSettings>(SettingsPath);
        store.Load();
        string[] paths = ["Online.Token", "Passphrase"];

        Assert.Equal(StaleCopyCleanup.Incomplete, store.ScrubStaleCopies(paths));
        Assert.Equal(StaleCopyCleanup.Incomplete, store.ScrubStaleCopies(paths, ["Online.Token"]));
        Assert.True(File.Exists(damaged));

        Assert.Equal(StaleCopyCleanup.Clean, store.ScrubStaleCopies(paths, paths));
        Assert.False(File.Exists(damaged));
    }

    [Fact]
    public void A_backup_without_secrets_completes_the_recovery()
    {
        File.WriteAllText(BackupPath, """{"InstallId":"abc","Theme":"older"}""");
        File.Delete(SettingsPath);

        Assert.True(Start().Result.IsComplete);
        Assert.Equal("older", new SettingsFileStore<AppSettings>(SettingsPath).Load().Theme);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_backup_that_is_JSON_but_cannot_be_loaded_keeps_its_only_credential_copy(bool corrupt)
    {
        var unusable = $$"""{"InstallId":"abc","Theme":5,"Passphrase":"{{Phrase}}"}""";
        File.WriteAllText(BackupPath, unusable);
        if (corrupt) File.WriteAllText(SettingsPath, "not json");
        else File.Delete(SettingsPath);

        Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);

        var preserved = Assert.Single(Directory.GetFiles(_root, "settings.json.corrupt-backup-*"));
        Assert.Equal(unusable, File.ReadAllText(preserved));
    }
}
