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
    public void A_backup_that_cannot_be_parsed_is_replaced()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc","Theme":"dark"}""");
        File.WriteAllText(BackupPath, $$"""{"Passphrase":"{{Phrase}}",""");

        Assert.Equal(StaleCopyCleanup.Clean, Start().Result.StaleCopies);

        Assert.Equal(File.ReadAllText(SettingsPath), File.ReadAllText(BackupPath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(BackupPath));
    }

    [Fact]
    public void A_copy_in_use_is_reported_as_incomplete_and_the_others_are_still_cleaned()
    {
        File.WriteAllText(SettingsPath, """{"InstallId":"abc"}""");
        WriteOld(BackupPath, "older");
        WriteOld(SettingsPath + ".corrupt-1", "x");
        using (new FileStream(BackupPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(StaleCopyCleanup.Incomplete, Start().Result.StaleCopies);

        Assert.Equal(["settings.json.bak"], FilesWithSecrets);
        Assert.True(Start().Result.IsComplete);
        Assert.Empty(FilesWithSecrets);
    }
}
