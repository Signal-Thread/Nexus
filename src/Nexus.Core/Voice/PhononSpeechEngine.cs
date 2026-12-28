using System.Diagnostics;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Voice;

/// <summary>
/// Speaks with the Phonon model on this PC, through the <c>ptts</c> command line that <see cref="PhononPack"/>
/// downloads. A process per callout keeps a crash in the native code out of the app, and the memory free in between.
/// </summary>
public sealed class PhononSpeechEngine(PhononPack pack) : ISpeechEngine
{
    // More threads don't make one short sentence noticeably faster, and the game wants the cores.
    private const int Threads = 4;

    /// <summary>The files it runs from.</summary>
    public PhononPack Pack { get; } = pack;

    /// <inheritdoc />
    public bool IsReady => Pack.IsInstalled;

    /// <inheritdoc />
    public IReadOnlyList<string> Voices => Pack.Voices;

    /// <inheritdoc />
    public async Task<SpeechClip> SynthesizeAsync(string text, string? voice, CancellationToken ct)
    {
        if (!IsReady) throw new FileNotFoundException("The Phonon voices are not installed.");

        var id = Guid.NewGuid().ToString("N");
        var textFile = Path.Combine(Pack.WorkDirectory, id + ".txt");
        var wavFile = Path.Combine(Pack.WorkDirectory, id + ".wav");
        Directory.CreateDirectory(Pack.WorkDirectory);
        DeleteLeftovers();
        try
        {
            // Through a file: text that starts with '-' would be read as an option.
            await File.WriteAllTextAsync(textFile, text, ct).ConfigureAwait(false);
            await RunAsync(textFile, wavFile, Pack.VoiceFile(voice), ct).ConfigureAwait(false);
            // Its voices differ a lot in loudness, and most are far quieter than the Windows ones.
            return SpeechClip.FromWav(await File.ReadAllBytesAsync(wavFile, ct).ConfigureAwait(false)).Leveled();
        }
        finally
        {
            TryDelete(textFile);
            TryDelete(wavFile);
        }
    }

    // What an app that closed mid-callout, or a locked file, left behind. Anything this old is no longer in use.
    private void DeleteLeftovers()
    {
        foreach (var file in Directory.EnumerateFiles(Pack.WorkDirectory))
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - TimeSpan.FromMinutes(2)) TryDelete(file);
    }

    // The speech is what matters: a scanner holding its file open must not cost the callout.
    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failures.Report("Voice: delete work file", ex); }
    }

    private async Task RunAsync(string textFile, string wavFile, string? voiceFile, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Pack.ProgramPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Pack.WorkDirectory,
        };
        foreach (var arg in (string[])["--model", Pack.ModelDirectory, "--lang", "en", "--quant", "q8", "--device", "cpu",
                     "--threads", Threads.ToString(System.Globalization.CultureInfo.InvariantCulture), "--file", textFile, "--output", wavFile])
            start.ArgumentList.Add(arg);
        if (voiceFile is not null)
        {
            start.ArgumentList.Add("--voice");
            start.ArgumentList.Add(voiceFile);
        }
        start.Environment["HF_HUB_OFFLINE"] = "1"; // everything is on disk; it must never go online by itself
        start.Environment["RUST_LOG"] = "error";   // its normal log repeats the text

        using var process = Process.Start(start) ?? throw new IOException("ptts did not start.");
        try
        {
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            // Its error output can quote the text, so only the code goes in the message.
            if (process.ExitCode != 0) throw new IOException($"ptts exited with code {process.ExitCode}.");
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
