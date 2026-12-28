using Nexus.Core.Voice;
using Nexus.UI.Services.Voice;

namespace Nexus.UI.Tests;

public sealed class CommandLinePlayerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nexus-player-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(100)]      // it reads nothing, but this fits in the pipe
    [InlineData(500_000)]  // this doesn't: the write itself waits
    public async Task A_player_that_hangs_is_stopped(int samples)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only.");
        var player = new CommandLinePlayer([Script("exec sleep 60")], TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<TimeoutException>(() => player.PlayAsync(new SpeechClip(new short[samples], 1_000_000), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_player_that_fails_says_so_and_one_that_works_gets_every_sample()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only.");
        var heard = Path.Combine(_folder, "heard.raw");
        var clip = new SpeechClip([1, 2, 3], 24000);

        await new CommandLinePlayer(["/no/such/player", Script($"cat > '{heard}'")], TimeSpan.FromSeconds(10)).PlayAsync(clip, TestContext.Current.CancellationToken);
        Assert.Equal([1, 0, 2, 0, 3, 0], await File.ReadAllBytesAsync(heard, TestContext.Current.CancellationToken));

        await Assert.ThrowsAnyAsync<IOException>(() => new CommandLinePlayer([Script("cat > /dev/null; exit 3")], TimeSpan.FromSeconds(10))
            .PlayAsync(clip, TestContext.Current.CancellationToken));
    }

    private string Script(string body)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
