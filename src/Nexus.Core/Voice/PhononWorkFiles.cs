using System.Text.RegularExpressions;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Voice;

/// <summary>
/// The files a callout passes through: <c>ptts</c> reads its text from one and writes its speech to another. That can't
/// be avoided, so a callout's text and audio are on this disk, in the app's own data folder, for the moment it takes
/// to make it (10 seconds at most). They are deleted as soon as it is made, stopped or failed. What a killed app, or a
/// <c>ptts</c> that outlives it, leaves behind goes when the app next starts, when a callout ends, when callouts are turned
/// off or when the voices are removed.
/// </summary>
/// <remarks>
/// Every callout being made, by any copy of the app, holds a shared lock on one file here, and <see cref="Purge"/> only
/// deletes while it holds that lock alone. The system drops a lock when its process ends, however it ends. (Process ids
/// would not do: every copy of a Flatpak app can have the same one.)
/// </remarks>
internal sealed partial class PhononWorkFiles(string folder)
{
    private const string TextExtension = ".txt";
    private const string WavExtension = ".wav";
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(20);

    private string Folder => folder;

    private readonly string _lockFile = Path.Combine(folder, "in-use.lock");

    /// <summary>The names <see cref="BeginAsync"/> makes up; nothing else is ever deleted.</summary>
    [GeneratedRegex(@"^[0-9a-f]{32}\.(txt|wav)\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnName();

    /// <summary>Names for one callout's files, which <see cref="Purge"/> leaves alone until the result is disposed.</summary>
    public async Task<Call> BeginAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        while (true)
        {
            try
            {
                return new Call(this, File.Open(_lockFile, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read));
            }
            catch (IOException ex) when (IsLocked(ex))
            {
                await Task.Delay(LockRetry, ct).ConfigureAwait(false); // a purge, which takes a moment
            }
        }
    }

    /// <summary>Delete what callouts that never finished left behind, unless one is being made now. Never throws.</summary>
    public void Purge()
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var files = Directory.EnumerateFiles(folder).Where(f => OwnName().IsMatch(Path.GetFileName(f))).ToArray();
            if (files.Length == 0) return;

            using var alone = File.Open(_lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            foreach (var file in files) TryDelete(file);
        }
        catch (IOException ex) when (IsLocked(ex))
        {
            // In use: whoever is making a callout purges when it is done.
        }
        catch (Exception ex)
        {
            Failures.Report("Voice: delete old work files", ex);
        }
    }

    // ERROR_SHARING_VIOLATION on Windows; elsewhere EWOULDBLOCK, which is 11 on Linux and 35 on macOS.
    private static bool IsLocked(IOException ex)
        => OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) == 32 : ex.HResult is 11 or 35;

    // The speech is what matters: a scanner holding its file open must not cost the callout.
    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failures.Report("Voice: delete work file", ex); }
    }

    /// <summary>The files of one callout. Disposing deletes them.</summary>
    public sealed class Call : IDisposable
    {
        private readonly PhononWorkFiles _owner;
        private readonly FileStream _inUse;

        internal Call(PhononWorkFiles owner, FileStream inUse)
        {
            _owner = owner;
            _inUse = inUse;
            var id = Guid.NewGuid().ToString("N");
            TextFile = Path.Combine(owner.Folder, id + TextExtension);
            WavFile = Path.Combine(owner.Folder, id + WavExtension);
        }

        /// <summary>For what to say.</summary>
        public string TextFile { get; }

        /// <summary>For the speech.</summary>
        public string WavFile { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            TryDelete(TextFile);
            TryDelete(WavFile);
            _inUse.Dispose();
            _owner.Purge();
        }
    }
}
