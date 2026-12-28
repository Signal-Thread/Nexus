using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Nexus.Core.Voice;

namespace Nexus.UI.Services.Voice;

/// <summary>
/// Plays speech through winmm's <c>waveOut</c>. Unlike <c>PlaySound</c>, which cuts off whatever else the app plays that
/// way (EDNexus's mining chime), this mixes with other sounds.
/// </summary>
public sealed class WaveOutPlayer : IClipPlayer
{
    private const uint WaveMapper = uint.MaxValue; // the default device
    private const uint StillPlaying = 33;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public bool IsAvailable => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public async Task PlayAsync(SpeechClip clip, CancellationToken ct)
    {
        if (clip.Samples.Length == 0) return;
        var format = new WaveFormat
        {
            FormatTag = 1,
            Channels = 1,
            SamplesPerSec = (uint)clip.SampleRate,
            AvgBytesPerSec = (uint)clip.SampleRate * sizeof(short),
            BlockAlign = sizeof(short),
            BitsPerSample = 16,
        };
        Check(waveOutOpen(out var device, WaveMapper, ref format, 0, 0, 0));

        // The driver reads both until the clip has played, so neither may move.
        var bytes = clip.Samples.Length * sizeof(short);
        var data = Marshal.AllocHGlobal(bytes);
        var headerSize = Marshal.SizeOf<WaveHeader>();
        var header = Marshal.AllocHGlobal(headerSize);
        try
        {
            Marshal.Copy(clip.Samples, 0, data, clip.Samples.Length);
            Marshal.StructureToPtr(new WaveHeader { Data = data, BufferLength = (uint)bytes }, header, false);
            Check(waveOutPrepareHeader(device, header, (uint)headerSize));
            try
            {
                Check(waveOutWrite(device, header, (uint)headerSize));
                await WaitUntilPlayedAsync(device, header, headerSize, clip.Duration + Overrun, ct).ConfigureAwait(false);
            }
            finally
            {
                waveOutReset(device); // hands the buffer back if it is still playing
                waveOutUnprepareHeader(device, header, (uint)headerSize);
            }
        }
        finally
        {
            waveOutClose(device);
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }
    }

    private static async Task WaitUntilPlayedAsync(nint device, nint header, int headerSize, TimeSpan limit, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var result = waveOutUnprepareHeader(device, header, (uint)headerSize);
            if (result != StillPlaying)
            {
                Check(result);
                return;
            }
            if (Stopwatch.GetElapsedTime(started) > limit) throw new TimeoutException("The audio device stopped playing.");
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new ExternalException($"The audio device refused the speech (waveOut error {result}).");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public nint Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public nint User;
        public uint Flags;
        public uint Loops;
        public nint Next;
        public nint Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out nint device, uint deviceId, ref WaveFormat format, nint callback, nint instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(nint device);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(nint device);
}

/// <summary>Plays speech on Linux through PulseAudio's or ALSA's own player, whichever is installed.</summary>
public sealed class CommandLinePlayer : IClipPlayer
{
    private readonly string[] _players;
    private readonly TimeSpan _overrun;

    /// <summary>Plays with whichever of the two is installed.</summary>
    public CommandLinePlayer() : this(["paplay", "aplay"], TimeSpan.FromSeconds(5)) { }

    /// <summary>Test seam: other programs, and how much longer than the clip one may take.</summary>
    internal CommandLinePlayer(string[] players, TimeSpan overrun)
    {
        _players = players;
        _overrun = overrun;
    }

    /// <inheritdoc />
    public bool IsAvailable => OperatingSystem.IsLinux();

    /// <inheritdoc />
    public async Task PlayAsync(SpeechClip clip, CancellationToken ct)
    {
        using var process = Start(clip.SampleRate);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(clip.Duration + _overrun);
        // Killing it also ends a write that waits for a player that has stopped reading.
        await using (limit.Token.Register(process.Kill).ConfigureAwait(false))
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(MemoryMarshal.AsBytes(clip.Samples.AsSpan()).ToArray(), limit.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                ct.ThrowIfCancellationRequested();
                if (limit.IsCancellationRequested) throw new TimeoutException("The audio player stopped playing.", ex);
                throw;
            }
        }
        if (process.ExitCode != 0) throw new IOException($"The audio player exited with code {process.ExitCode}.");
    }

    private Process Start(int sampleRate)
    {
        foreach (var player in _players)
        {
            string[] args = Path.GetFileName(player) != "aplay"
                ? ["--raw", "--format=s16le", "--channels=1", $"--rate={sampleRate}"]
                : ["-q", "-t", "raw", "-f", "S16_LE", "-c", "1", "-r", $"{sampleRate}"];
            try
            {
                if (Process.Start(new ProcessStartInfo(player, args) { UseShellExecute = false, RedirectStandardInput = true }) is { } started)
                    return started;
            }
            catch (Win32Exception)
            {
                // Not installed: try the next one.
            }
        }
        throw new PlatformNotSupportedException("No audio player found. Install paplay (PulseAudio) or aplay (ALSA).");
    }
}
