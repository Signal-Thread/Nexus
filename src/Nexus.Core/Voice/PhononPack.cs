using System.Formats.Tar;
using System.IO.Compression;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Voice;

/// <summary>One file of the Phonon download, pinned by its hash.</summary>
/// <param name="Url">Where it comes from.</param>
/// <param name="Path">Where it goes in the pack, with '/' separators.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Sha256">Its SHA-256, in hex.</param>
public sealed record PackFile(Uri Url, string Path, long Bytes, string Sha256);

/// <summary>
/// The files Phonon speaks from: Gradium's <c>ptts</c> program (MIT or Apache-2.0) and the English 31M model with its
/// voices (Apache-2.0). They are downloaded once, when the user asks, and each must match a hash fixed in this build.
/// </summary>
public sealed class PhononPack
{
    /// <summary>The page about Phonon, its voices and its licence.</summary>
    public const string HomePage = "https://huggingface.co/gradium/phonon-31m-en";

    private const string ModelFolder = "model";
    private const string VoicesFolder = "voices";
    private const string VoiceExtension = ".safetensors";
    private const string ArchiveName = "runtime.archive";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private readonly string _root;
    private readonly HttpClient _http;
    private readonly PackFile? _runtime;
    private readonly IReadOnlyList<PackFile> _model;
    private readonly SemaphoreSlim _installing = new(1, 1);
    private volatile CancellationTokenSource? _download;

    /// <summary>The pack in an app's data folder.</summary>
    public PhononPack(AppIdentity identity)
        : this(identity.LocalDataPath("voices"), ClientFor(identity.UserAgent("Voices")), PhononFiles.Runtime(), PhononFiles.Model)
    {
    }

    /// <summary>Test seam: another folder and other files.</summary>
    internal PhononPack(string folder, HttpClient http, PackFile? runtime, IReadOnlyList<PackFile> model)
    {
        // The version is in the name, so an app update that moves to newer files asks for them instead of mixing the two.
        _root = Path.Combine(folder, "phonon-" + PhononFiles.Version);
        WorkDirectory = Path.Combine(folder, "speaking");
        WorkFiles = new PhononWorkFiles(WorkDirectory);
        _http = http;
        _runtime = runtime;
        _model = model;
    }

    private static HttpClient ClientFor(string userAgent)
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // StallTimeout watches the transfer instead
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return http;
    }

    /// <summary>Whether there is a program for this PC: 64-bit Windows or Linux and a processor with AVX2 (about 2013 on).</summary>
    public bool IsSupported => _runtime is not null;

    /// <summary>Whether everything is on disk. The folder gets its name only once it is complete.</summary>
    public bool IsInstalled => IsSupported && File.Exists(ProgramPath);

    /// <summary>How much <see cref="InstallAsync"/> downloads.</summary>
    public long DownloadBytes => _model.Sum(f => f.Bytes) + (_runtime?.Bytes ?? 0);

    internal string ProgramPath => Path.Combine(_root, ProgramName);

    internal string ModelDirectory => Path.Combine(_root, ModelFolder);

    /// <summary>Where the text and audio of the callout being spoken are, for as long as that takes.</summary>
    internal string WorkDirectory { get; }

    /// <summary>What is in <see cref="WorkDirectory"/>.</summary>
    internal PhononWorkFiles WorkFiles { get; }

    private static string ProgramName => OperatingSystem.IsWindows() ? "ptts.exe" : "ptts";

    /// <summary>The installed voices, by name.</summary>
    public IReadOnlyList<string> Voices
    {
        get
        {
            if (!IsInstalled) return [];
            return _model.Select(f => f.Path)
                .Where(p => p.StartsWith(VoicesFolder + "/", StringComparison.Ordinal) && p.EndsWith(VoiceExtension, StringComparison.Ordinal))
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>The file of the voice called <paramref name="name"/>; null (the model's default) when there is none.</summary>
    internal string? VoiceFile(string? name)
        => Voices.FirstOrDefault(v => string.Equals(v, name, StringComparison.OrdinalIgnoreCase)) is { } known
            ? Path.Combine(ModelDirectory, VoicesFolder, known + VoiceExtension)
            : null;

    /// <summary>Download and check everything. On failure nothing is left behind.</summary>
    /// <param name="progress">Told how much is done, from 0 to 1.</param>
    /// <param name="ct">Stops the download.</param>
    /// <exception cref="InvalidDataException">A file is not the one this build expects.</exception>
    public async Task InstallAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (_runtime is null) throw new PlatformNotSupportedException("Phonon does not run on this PC.");

        await _installing.WaitAsync(ct).ConfigureAwait(false);
        var staging = _root + ".partial";
        try
        {
            if (IsInstalled) return;
            DeleteFolder(staging);
            Directory.CreateDirectory(staging);

            long done = 0;
            void Advance(int bytes) => progress?.Report((double)(done += bytes) / DownloadBytes);

            foreach (var file in _model)
                await DownloadAsync(file, Path.Combine(staging, ModelFolder, Path.Combine(file.Path.Split('/'))), Advance, ct).ConfigureAwait(false);

            var archive = Path.Combine(staging, ArchiveName);
            await DownloadAsync(_runtime, archive, Advance, ct).ConfigureAwait(false);
            ExtractRuntime(archive, staging);
            File.Delete(archive);

            DeleteFolder(_root);
            await MoveAsync(staging, _root, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFolder(staging);
            _installing.Release();
        }
    }

    // A virus scanner can still hold one of the new files for a moment: don't throw 84 MB away over that.
    private static async Task MoveAsync(string from, string to, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 10 && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Raised, on any thread, when <see cref="IsDownloading"/>, <see cref="DownloadProgress"/> or <see cref="DownloadError"/> changes.</summary>
    public event Action? DownloadChanged;

    /// <summary>Whether a download started by <see cref="StartDownload"/> is running.</summary>
    public bool IsDownloading => _download is not null;

    /// <summary>How much of it is done, from 0 to 1.</summary>
    public double DownloadProgress { get; private set; }

    /// <summary>Why the last download failed, or null.</summary>
    public string? DownloadError { get; private set; }

    /// <summary>
    /// Run <see cref="InstallAsync"/> in the background. The pack keeps its state, not the window that asked: the settings
    /// can be closed and opened again while it runs. Does nothing while one is running.
    /// </summary>
    public void StartDownload()
    {
        var cancel = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _download, cancel, null) is not null)
        {
            cancel.Dispose();
            return;
        }
        DownloadProgress = 0;
        DownloadError = null;
        DownloadChanged?.Invoke();
        Task.Run(() => DownloadInBackgroundAsync(cancel)); // reports its own failures
    }

    /// <summary>Stop the running download, if any.</summary>
    public void CancelDownload()
    {
        try { _download?.Cancel(); }
        catch (ObjectDisposedException) { /* it finished just now */ }
    }

    private async Task DownloadInBackgroundAsync(CancellationTokenSource cancel)
    {
        try
        {
            await InstallAsync(new Reporter(this), cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The user's own Cancel.
        }
        catch (Exception ex)
        {
            Failures.Report("Voice: download", ex);
            DownloadError = ex.Message;
        }
        finally
        {
            _download = null;
            cancel.Dispose();
        }
        DownloadChanged?.Invoke();
    }

    private sealed class Reporter(PhononPack pack) : IProgress<double>
    {
        public void Report(double value)
        {
            // Whole percents: the transfer reports hundreds of times.
            if (value < 1 && value - pack.DownloadProgress < 0.01) return;
            pack.DownloadProgress = value;
            pack.DownloadChanged?.Invoke();
        }
    }

    /// <summary>
    /// Delete the downloaded files, and any callout's text and audio left behind by a crash. Fails without touching the
    /// download while a callout is being made.
    /// </summary>
    public void Remove()
    {
        WorkFiles.Purge();
        // Renamed first: Windows refuses that while the program runs, and deleting would stop halfway through.
        var removed = _root + ".removed";
        DeleteFolder(removed);
        if (Directory.Exists(_root)) Directory.Move(_root, removed);
        DeleteFolder(removed);
    }

    private async Task DownloadAsync(PackFile file, string path, Action<int> advance, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stall.CancelAfter(StallTimeout);
            using var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var target = File.Create(path);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                if (target.Length + read > file.Bytes) throw Unexpected(file);
                await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                advance(read);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The download stopped answering.");
        }
        if (!string.Equals(Hashing.ComputeSha256Hex(path), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw Unexpected(file);
    }

    private static InvalidDataException Unexpected(PackFile file)
        => new($"{Path.GetFileName(file.Path)} is not the file this version of the app expects, so it was not installed.");

    // Only the program and its licences are taken, by file name, so no path in the archive is ever used.
    private static void ExtractRuntime(string archive, string folder)
    {
        string[] wanted = [ProgramName, "LICENSE-MIT", "LICENSE-APACHE"];
        if (OperatingSystem.IsWindows())
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries.Where(e => wanted.Contains(e.Name)))
                entry.ExtractToFile(Path.Combine(folder, entry.Name));
        }
        else
        {
            using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                var name = Path.GetFileName(entry.Name);
                if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile && wanted.Contains(name))
                    entry.ExtractToFile(Path.Combine(folder, name), overwrite: false);
            }
            File.SetUnixFileMode(Path.Combine(folder, ProgramName),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (!File.Exists(Path.Combine(folder, ProgramName))) throw new InvalidDataException("The Phonon archive has no program in it.");
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static void TryDeleteFolder(string folder)
    {
        try { DeleteFolder(folder); }
        catch (Exception ex) { Failures.Report("Voice: clear download", ex); }
    }
}
