using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public sealed class PhononPackTests : IDisposable
{
    private static readonly string Program = OperatingSystem.IsWindows() ? "ptts.exe" : "ptts";
    private readonly string _folder = Directory.CreateTempSubdirectory("nexus-voice-").FullName;
    private readonly Dictionary<string, byte[]> _served = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Installing_puts_the_program_and_voices_in_place()
    {
        var pack = Pack(out _);
        Assert.False(pack.IsInstalled);
        Assert.Empty(pack.Voices);
        double done = 0;

        await pack.InstallAsync(new Immediate(d => done = d), TestContext.Current.CancellationToken);

        Assert.True(pack.IsInstalled);
        Assert.Equal(1, done);
        Assert.Equal(["Abby", "Zoey"], pack.Voices);
        Assert.Equal("zoey's voice", File.ReadAllText(pack.VoiceFile("zoey")!));
        Assert.Null(pack.VoiceFile("../../config"));
        Assert.Null(pack.VoiceFile(null));

        pack.Remove();
        Assert.False(pack.IsInstalled);
    }

    [Fact]
    public async Task A_changed_file_is_not_installed()
    {
        var pack = Pack(out var zoey);
        _served[zoey.Url.AbsoluteUri] = "zoey's VOICE"u8.ToArray();

        await Assert.ThrowsAsync<InvalidDataException>(() => pack.InstallAsync(null, TestContext.Current.CancellationToken));

        Assert.False(pack.IsInstalled);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task A_longer_file_is_cut_off_and_not_installed()
    {
        var pack = Pack(out var zoey);
        _served[zoey.Url.AbsoluteUri] = new byte[1_000_000];

        await Assert.ThrowsAsync<InvalidDataException>(() => pack.InstallAsync(null, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task A_failed_download_can_be_tried_again()
    {
        var pack = Pack(out var zoey);
        var good = _served[zoey.Url.AbsoluteUri];
        _served.Remove(zoey.Url.AbsoluteUri);
        await Assert.ThrowsAsync<HttpRequestException>(() => pack.InstallAsync(null, TestContext.Current.CancellationToken));

        _served[zoey.Url.AbsoluteUri] = good;
        await pack.InstallAsync(null, TestContext.Current.CancellationToken);

        Assert.True(pack.IsInstalled);
    }

    [Fact]
    public async Task Removing_while_the_program_runs_leaves_everything_in_place()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to move a file that is in use.");
        var pack = Pack(out _);
        await pack.InstallAsync(null, TestContext.Current.CancellationToken);

        using (File.Open(pack.ProgramPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(pack.Remove);

        Assert.True(pack.IsInstalled);
        Assert.Equal("zoey's voice", File.ReadAllText(pack.VoiceFile("zoey")!));
    }

    [Fact]
    public void The_real_files_are_all_pinned()
    {
        Assert.NotEmpty(PhononFiles.Model);
        Assert.All(PhononFiles.Model, f =>
        {
            Assert.Equal(Uri.UriSchemeHttps, f.Url.Scheme);
            Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
            Assert.InRange(f.Bytes, 1, 100_000_000);
            Assert.DoesNotContain("..", f.Path);
        });
        Assert.Contains(PhononFiles.Model, f => f.Path == "model.q8.gguf");
    }

    private PhononPack Pack(out PackFile zoey)
    {
        zoey = Serve("voices/Zoey.safetensors", Encoding.ASCII.GetBytes("zoey's voice"));
        return new PhononPack(_folder, new HttpClient(new Server(_served)), Serve("runtime", Archive()),
            [Serve("config.json", "{}"u8.ToArray()), zoey, Serve("voices/Abby.safetensors", "abby"u8.ToArray())]);
    }

    private PackFile Serve(string path, byte[] content)
    {
        var url = new Uri("https://files.test/" + path);
        _served[url.AbsoluteUri] = content;
        return new PackFile(url, path, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
    }

    private static byte[] Archive()
    {
        using var bytes = new MemoryStream();
        if (OperatingSystem.IsWindows())
        {
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("ptts-1/" + Program).Open())
                entry.Write("program"u8);
        }
        else
        {
            using var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true);
            using var tar = new TarWriter(gzip);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "ptts-1/" + Program) { DataStream = new MemoryStream("program"u8.ToArray()) });
        }
        return bytes.ToArray();
    }

    private sealed class Server(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(files.TryGetValue(request.RequestUri!.AbsoluteUri, out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Immediate(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
