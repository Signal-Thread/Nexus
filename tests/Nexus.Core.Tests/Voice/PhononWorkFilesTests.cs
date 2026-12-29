using Nexus.Core.Settings;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

/// <summary>The text and audio of callouts must not outlive them (Nexus#4).</summary>
public sealed class PhononWorkFilesTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly string _folder = Directory.CreateTempSubdirectory("nexus-voice-").FullName;
    private readonly PhononPack _pack;

    public PhononWorkFilesTests()
    {
        _pack = new PhononPack(_folder, new HttpClient(), new PackFile(new Uri("https://files.test/runtime"), "runtime", 1, ""), []);
        Directory.CreateDirectory(_pack.WorkDirectory);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Starting_the_app_deletes_what_a_crash_left_even_with_callouts_off()
    {
        var left = Abandon();
        var service = Service();

        service.Configure(new VoiceSettings { Enabled = false });

        await AssertCleanedAsync(service, left);
    }

    [Fact]
    public async Task Turning_callouts_off_deletes_what_was_left()
    {
        var service = Service();
        service.Configure(new VoiceSettings { Enabled = true });
        await service.Cleanup.WaitAsync(Patience, TestContext.Current.CancellationToken); // the one at start-up
        var left = Abandon();

        service.Configure(new VoiceSettings { Enabled = false });

        await AssertCleanedAsync(service, left);
    }

    [Fact]
    public async Task Turning_callouts_off_during_the_start_up_clean_up_still_deletes_everything()
    {
        for (var i = 0; i < 50; i++)
        {
            Abandon();
            var service = Service();
            service.Configure(new VoiceSettings { Enabled = true });
            var left = Abandon();

            service.Configure(new VoiceSettings { Enabled = false });

            await AssertCleanedAsync(service, left);
        }
    }

    [Fact]
    public void Removing_the_voices_deletes_what_was_left()
    {
        var left = Abandon();

        _pack.Remove();

        Assert.All(left, f => Assert.False(File.Exists(f)));
    }

    [Fact]
    public void Files_that_are_not_ours_stay()
    {
        string[] others = ["notes.txt", "song.wav", Guid.NewGuid().ToString("N") + ".json", Guid.NewGuid() + ".txt"];
        foreach (var name in others) File.WriteAllText(Path.Combine(_pack.WorkDirectory, name), "mine");
        var left = Abandon();

        _pack.WorkFiles.Purge();

        Assert.All(left, f => Assert.False(File.Exists(f)));
        Assert.All(others, name => Assert.True(File.Exists(Path.Combine(_pack.WorkDirectory, name))));
    }

    [Fact]
    public async Task A_callout_being_made_keeps_its_files_and_a_stopped_one_leaves_none()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The stand-in for ptts is a shell script.");
        // Says it is running by writing its WAV file, the argument after --output, then hangs.
        InstallProgram("while [ \"$1\" != --output ]; do shift; done\necho started > \"$2\"\nexec sleep 60");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var speaking = new PhononSpeechEngine(_pack).SynthesizeAsync("Fuel low", null, stop.Token);
        Assert.True(SpinWait.SpinUntil(() => WorkFiles("*.wav").Length == 1, Patience));

        // Another copy of the app, on the same folder, starts now.
        new PhononPack(_folder, new HttpClient(), null, []).WorkFiles.Purge();
        Assert.Single(WorkFiles("*.txt"));
        Assert.Single(WorkFiles("*.wav"));
        var left = Abandon();

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => speaking);

        Assert.Empty(WorkFiles("*.txt"));
        Assert.Empty(WorkFiles("*.wav"));
        Assert.All(left, f => Assert.False(File.Exists(f)));
    }

    // What a process killed in the middle of a callout leaves, however short ago.
    private string[] Abandon()
    {
        var id = Guid.NewGuid().ToString("N");
        string[] files = [Path.Combine(_pack.WorkDirectory, id + ".txt"), Path.Combine(_pack.WorkDirectory, id + ".wav")];
        foreach (var file in files) File.WriteAllText(file, "x");
        return files;
    }

    private string[] WorkFiles(string pattern) => Directory.GetFiles(_pack.WorkDirectory, pattern);

    // Waits for the clean-up itself, not for the files to go: it still holds its lock file then, which Windows won't delete.
    private static async Task AssertCleanedAsync(VoiceService service, string[] files)
    {
        await service.Cleanup.WaitAsync(Patience, TestContext.Current.CancellationToken);
        Assert.All(files, f => Assert.False(File.Exists(f)));
    }

    private void InstallProgram(string script)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pack.ProgramPath)!);
        File.WriteAllText(_pack.ProgramPath, "#!/bin/sh\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_pack.ProgramPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private VoiceService Service()
        => new(new NullVoice(), new Dictionary<VoiceEngine, ISpeechEngine> { [VoiceEngine.Phonon] = new PhononSpeechEngine(_pack) },
            new SilentPlayer(), a => a());

    private sealed class SilentPlayer : IClipPlayer
    {
        public bool IsAvailable => true;
        public Task PlayAsync(SpeechClip clip, CancellationToken ct) => Task.CompletedTask;
    }
}
