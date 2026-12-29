using Nexus.Core.Settings;
using Xunit;

namespace Nexus.Core.Tests.Settings;

public sealed class SettingsSaveResultTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nexus-save-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_save_that_worked_has_no_error()
    {
        var store = new SettingsFileStore<NexusSettings>(Path.Combine(_root, "settings.json"));

        var result = store.SaveWithResult(new NexusSettings { InstallId = "one" });

        Assert.Equal(new SettingsSaveResult(true, null), result);
        Assert.Equal("one", store.Peek().InstallId);
    }

    [Fact]
    public void A_failed_save_says_why_and_a_retry_works()
    {
        // A file where the folder should be: fails for every user, root included.
        var folder = Path.Combine(_root, "data");
        File.WriteAllText(folder, "in the way");
        var store = new SettingsFileStore<NexusSettings>(Path.Combine(folder, "settings.json"));

        var failed = store.SaveWithResult(new NexusSettings());

        Assert.False(failed.Saved);
        Assert.Contains("could not be saved", failed.Error);
        Assert.False(store.TrySave(new NexusSettings()));

        File.Delete(folder);
        Assert.True(store.SaveWithResult(new NexusSettings()).Saved);
    }

    [Theory]
    [InlineData("""{"InstallId":"older"}""")]
    [InlineData("""{"InstallId":"cut of""")]
    public void A_backup_in_use_does_not_stop_the_save_and_is_not_replaced(string backup)
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{"InstallId":"old"}""");
        File.WriteAllText(path + ".bak", backup);
        var store = new SettingsFileStore<NexusSettings>(path);
        var settings = store.Load();
        settings.InstallId = "new";

        // As a virus scanner or a program that syncs the folder would hold it.
        using (File.Open(path + ".bak", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(new SettingsSaveResult(true, null), store.SaveWithResult(settings));

        Assert.Equal("new", store.Peek().InstallId);
        Assert.Equal(backup, File.ReadAllText(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Settings_that_could_not_be_read_are_not_overwritten_and_the_error_says_so()
    {
        // Locked while the app starts, as by a virus scanner.
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{"InstallId":"real"}""");
        var store = new SettingsFileStore<NexusSettings>(path);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) store.Load();

        var result = store.SaveWithResult(new NexusSettings { InstallId = "default" });

        Assert.False(result.Saved);
        Assert.Contains("could not be read when the app started", result.Error);
        Assert.Contains("real", File.ReadAllText(path));
    }
}
