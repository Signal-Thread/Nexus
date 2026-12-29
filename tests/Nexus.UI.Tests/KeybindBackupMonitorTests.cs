using Nexus.Core;
using Nexus.Core.Backup;
using Nexus.Core.Settings;
using Nexus.UI.Services;

namespace Nexus.UI.Tests;

/// <summary>"Back up now" goes to the folder typed in Settings without touching the saved one.</summary>
public sealed class KeybindBackupMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nexus-keybinds-").FullName;
    private readonly NexusSettings _settings = new();
    private readonly ManualResetEventSlim _reading = new();
    private readonly ManualResetEventSlim _mayRead = new(initialState: true);

    public KeybindBackupMonitorTests()
    {
        File.WriteAllText(Path.Combine(_root, "game.binds"), "binds");
        _settings.KeybindBackup.Folder = Path.Combine(_root, "saved");
    }

    public void Dispose()
    {
        _mayRead.Set();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_backup_to_another_folder_leaves_the_settings_alone_even_while_it_runs()
    {
        var typed = Path.Combine(_root, "typed");
        using var monitor = Monitor();
        _mayRead.Reset();

        var once = monitor.RunToAsync(typed);
        Assert.True(_reading.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        // Meanwhile Settings saves another folder, and the periodic backup comes round.
        _settings.KeybindBackup.Folder = Path.Combine(_root, "changed");
        var periodic = monitor.RunAsync();
        _mayRead.Set();

        Assert.StartsWith(typed, Assert.Single((await once)!).SnapshotFolder);
        Assert.StartsWith(Path.Combine(_root, "changed"), Assert.Single((await periodic)!).SnapshotFolder);
        Assert.Equal(Path.Combine(_root, "changed"), _settings.KeybindBackup.Folder);
        Assert.False(Directory.Exists(Path.Combine(_root, "saved")));
    }

    [Fact]
    public async Task A_blank_folder_means_the_default_one_not_the_saved_one()
    {
        // No files, so that nothing is written to the OneDrive of whoever runs this.
        using var monitor = new KeybindBackupMonitor(_settings, new AppIdentity("Test"), [new("Game", () => [])], ex => Assert.Fail(ex.Message));

        await monitor.RunToAsync(" ");

        Assert.Equal(OneDrivePaths.BackupFolder(null, new AppIdentity("Test")), monitor.LastFolder);
    }

    private KeybindBackupMonitor Monitor() => new(_settings, new AppIdentity("Test"), [new("Game", Files)], ex => Assert.Fail(ex.Message));

    private IReadOnlyList<KeybindFile> Files()
    {
        _reading.Set();
        _mayRead.Wait();
        return [new(Path.Combine(_root, "game.binds"), "game.binds")];
    }
}
