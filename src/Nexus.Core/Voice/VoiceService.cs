using System.Collections.Concurrent;
using System.Threading.Channels;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Voice;

/// <summary>
/// Speaks callouts with the engine the user chose. When Phonon fails, the callout is spoken by the operating
/// system's voice instead (where there is one), so a missing file or a crash never swallows a warning.
/// </summary>
public sealed class VoiceService
{
    private const int MaxWaiting = 8;
    private static readonly TimeSpan SynthesisTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly IVoice _system;
    private readonly IReadOnlyDictionary<VoiceEngine, ISpeechEngine> _engines;
    private readonly IClipPlayer _player;
    private readonly Action<Action> _postSystem;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _speaking = new(1, 1);
    private readonly Channel<Callout> _queue = Channel.CreateBounded<Callout>(
        new BoundedChannelOptions(MaxWaiting) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    // Alerts repeat ("Shields down"), so the last few are kept: they then play at once.
    private const int MaxRemembered = 32;
    private readonly ConcurrentDictionary<(VoiceEngine Engine, string? Voice, string Text), SpeechClip> _remembered = new();

    private volatile Choice _choice = new(VoiceEngine.System, null, 100);
    private Choice? _failedChoice; // only touched by the reader, with _failedAt
    private long _failedAt;

    private sealed record Choice(VoiceEngine Engine, string? Voice, int Volume)
    {
        public static Choice From(VoiceSettings settings)
            => new(settings.Engine, settings.VoiceFor(settings.Engine), Math.Clamp(settings.Volume, 0, 100));
    }

    private readonly record struct Callout(string Text, long QueuedAt);

    /// <param name="system">The operating system's voice; also what speaks when another engine fails.</param>
    /// <param name="engines">The other engines.</param>
    /// <param name="player">Plays what they produce.</param>
    /// <param name="postSystem">Runs a call to <paramref name="system"/> on the thread that created it.</param>
    /// <param name="clock">The time; the system's by default.</param>
    public VoiceService(IVoice system, IReadOnlyDictionary<VoiceEngine, ISpeechEngine> engines, IClipPlayer player,
        Action<Action> postSystem, TimeProvider? clock = null)
    {
        _system = system;
        _engines = engines;
        _player = player;
        _postSystem = postSystem;
        _clock = clock ?? TimeProvider.System;
        Task.Run(SpeakQueuedAsync);
    }

    /// <summary>The Phonon download, or null when this app was built without it.</summary>
    public PhononPack? Phonon => (_engines.GetValueOrDefault(VoiceEngine.Phonon) as PhononSpeechEngine)?.Pack;

    /// <summary>Whether <paramref name="engine"/> can work on this PC (Phonon may still need its download).</summary>
    public bool IsSupported(VoiceEngine engine) => engine switch
    {
        VoiceEngine.System => _system.IsAvailable,
        VoiceEngine.Phonon => _player.IsAvailable && Phonon is { IsSupported: true },
        _ => _player.IsAvailable && _engines.ContainsKey(engine),
    };

    /// <summary>The voices <paramref name="engine"/> has.</summary>
    public IReadOnlyList<string> VoicesFor(VoiceEngine engine)
        => engine == VoiceEngine.System ? _system.AvailableVoices : _engines.GetValueOrDefault(engine)?.Voices ?? [];

    /// <summary>Use these settings from the next callout on.</summary>
    public void Configure(VoiceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _choice = Choice.From(settings);
    }

    /// <summary>Say <paramref name="text"/>, after whatever is already waiting. Returns at once and never throws.</summary>
    public void Speak(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_choice.Engine == VoiceEngine.System) SpeakWithSystem(text, _choice.Voice, _choice.Volume);
        else _queue.Writer.TryWrite(new Callout(text, _clock.GetTimestamp()));
    }

    /// <summary>
    /// Try <paramref name="settings"/> without keeping them. Unlike <see cref="Speak"/> it doesn't fall back to another
    /// voice: it throws what went wrong, for the settings window to show.
    /// </summary>
    public async Task TestAsync(string text, VoiceSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var choice = Choice.From(settings);
        if (choice.Engine == VoiceEngine.System) SpeakWithSystem(text, choice.Voice, choice.Volume);
        else
        {
            _remembered.TryRemove((choice.Engine, choice.Voice, text), out _); // a test is a real one
            await SpeakWithEngineAsync(text, choice, ct).ConfigureAwait(false);
        }
    }

    private async Task SpeakQueuedAsync()
    {
        await foreach (var callout in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_clock.GetElapsedTime(callout.QueuedAt) > Stale) continue; // old news by now
            var choice = _choice;

            // Don't make every callout wait for an engine that failed a moment ago.
            var down = _system.IsAvailable && choice == _failedChoice && _clock.GetElapsedTime(_failedAt) < RetryAfter;
            // Not downloaded yet is the user's choice, shown in the settings: not a failure to report on every callout.
            var ready = _engines.GetValueOrDefault(choice.Engine) is not { IsReady: false };
            if (ready && !down && choice.Engine != VoiceEngine.System)
            {
                try
                {
                    await SpeakWithEngineAsync(callout.Text, choice, CancellationToken.None).ConfigureAwait(false);
                    _failedChoice = null;
                    continue;
                }
                catch (Exception ex)
                {
                    Failures.Report($"Voice: speak with {choice.Engine}", ex);
                    _failedChoice = choice;
                    _failedAt = _clock.GetTimestamp();
                }
            }
            // The chosen name belongs to the other engine, so the system speaks in its default voice.
            SpeakWithSystem(callout.Text, choice.Engine == VoiceEngine.System ? choice.Voice : null, choice.Volume);
        }
    }

    private async Task SpeakWithEngineAsync(string text, Choice choice, CancellationToken ct)
    {
        if (!_engines.TryGetValue(choice.Engine, out var engine))
            throw new PlatformNotSupportedException($"No {choice.Engine} voice in this app.");

        var key = (choice.Engine, choice.Voice, text);
        if (!_remembered.TryGetValue(key, out var clip))
        {
            clip = await SynthesizeAsync(engine, text, choice.Voice, ct).ConfigureAwait(false);
            if (_remembered.Count >= MaxRemembered) _remembered.Clear();
            _remembered[key] = clip;
        }

        await _speaking.WaitAsync(ct).ConfigureAwait(false); // a test and a callout take turns
        try { await _player.PlayAsync(clip.AtVolume(choice.Volume), ct).ConfigureAwait(false); }
        finally { _speaking.Release(); }
    }

    private static async Task<SpeechClip> SynthesizeAsync(ISpeechEngine engine, string text, string? voice, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SynthesisTimeout);
        try
        {
            return await engine.SynthesizeAsync(text, voice, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The voice took too long to answer.");
        }
    }

    private void SpeakWithSystem(string text, string? voice, int volume)
    {
        if (!_system.IsAvailable) return;
        _postSystem(() =>
        {
            _system.SetVoice(voice);
            _system.SetVolume(volume);
            _system.Speak(text);
        });
    }
}
