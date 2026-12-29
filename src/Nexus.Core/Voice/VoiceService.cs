using System.Collections.Concurrent;
using System.Threading.Channels;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Voice;

/// <summary>
/// Speaks callouts with the engine the user chose. When Phonon or Azure fails, the callout is spoken by the operating
/// system's voice instead (where there is one), so a missing file, a crash or a lost connection never swallows a warning.
/// </summary>
public sealed class VoiceService
{
    private const int MaxWaiting = 8;
    private const string AzureArea = "Voice: Azure key";
    private static readonly TimeSpan SynthesisTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly IVoice _system;
    private readonly IReadOnlyDictionary<VoiceEngine, ISpeechEngine> _engines;
    private readonly IClipPlayer _player;
    private readonly AzureSpeech? _azure;
    private readonly Action<Action> _postSystem;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _speaking = new(1, 1);
    private readonly Channel<Callout> _queue = Channel.CreateBounded<Callout>(
        new BoundedChannelOptions(MaxWaiting) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    // Alerts repeat ("Shields down"), so the last few are kept: they then play at once.
    private const int MaxRemembered = 32;
    private readonly ConcurrentDictionary<(VoiceEngine Engine, string? Voice, string Text), SpeechClip> _remembered = new();

    private volatile Choice _choice = new(VoiceEngine.System, null, null, null, 100);
    private Choice? _failedChoice; // only touched by the reader, with _failedAt
    private long _failedAt;

    private sealed record Choice(VoiceEngine Engine, string? Voice, AzureAccount? Azure, string? SystemVoice, int Volume)
    {
        public static Choice From(VoiceSettings settings)
            => new(settings.Engine, settings.VoiceFor(settings.Engine),
                settings.Engine == VoiceEngine.Azure ? settings.AzureAccount() : null, settings.VoiceName, Math.Clamp(settings.Volume, 0, 100));
    }

    private readonly record struct Callout(string Text, long QueuedAt);

    /// <param name="system">The operating system's voice; also what speaks when another engine fails.</param>
    /// <param name="engines">The other engines.</param>
    /// <param name="player">Plays what they produce.</param>
    /// <param name="postSystem">Runs a call to <paramref name="system"/> on the thread that created it.</param>
    /// <param name="azure">Azure Speech, which needs an account and so isn't one of <paramref name="engines"/>; null leaves it out.</param>
    /// <param name="clock">The time; the system's by default.</param>
    public VoiceService(IVoice system, IReadOnlyDictionary<VoiceEngine, ISpeechEngine> engines, IClipPlayer player,
        Action<Action> postSystem, AzureSpeech? azure = null, TimeProvider? clock = null)
    {
        _system = system;
        _engines = engines;
        _player = player;
        _postSystem = postSystem;
        _azure = azure;
        _clock = clock ?? TimeProvider.System;
        Task.Run(SpeakQueuedAsync);
    }

    /// <summary>The Phonon download, or null when this app was built without it.</summary>
    public PhononPack? Phonon => (_engines.GetValueOrDefault(VoiceEngine.Phonon) as PhononSpeechEngine)?.Pack;

    /// <summary>Azure Speech, or null when this app was built without it.</summary>
    public AzureSpeech? Azure => _azure;

    /// <summary>Whether <paramref name="engine"/> can work on this PC (Phonon may still need its download, Azure its key).</summary>
    public bool IsSupported(VoiceEngine engine) => engine switch
    {
        VoiceEngine.System => _system.IsAvailable,
        VoiceEngine.Phonon => _player.IsAvailable && Phonon is { IsSupported: true },
        VoiceEngine.Azure => _player.IsAvailable && _azure is not null,
        _ => _player.IsAvailable && _engines.ContainsKey(engine),
    };

    /// <summary>The voices <paramref name="engine"/> has on this PC. Azure's are online: see <see cref="AzureSpeech.VoicesFor"/>.</summary>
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
            // Not downloaded yet, or no key yet, is the user's choice, shown in the settings: not a failure to report on every callout.
            var ready = choice.Engine == VoiceEngine.Azure ? choice.Azure is not null : _engines.GetValueOrDefault(choice.Engine) is not { IsReady: false };
            if (ready && !down && choice.Engine != VoiceEngine.System)
            {
                try
                {
                    await SpeakWithEngineAsync(callout.Text, choice, CancellationToken.None).ConfigureAwait(false);
                    _failedChoice = null;
                    if (choice.Engine == VoiceEngine.Azure) UserPrompts.Clear(AzureArea);
                    continue;
                }
                catch (Exception ex)
                {
                    // Only the user can put a refused key right, and callouts are the only thing that shows it.
                    if (choice.Engine == VoiceEngine.Azure && FailureClassifier.Classify(ex) == FailureKind.UserAction)
                        Failures.Prompt(AzureArea, $"Callouts can't use the Azure voice. {ex.Message} You can change it in Settings.", ex);
                    else
                        Failures.Report($"Voice: speak with {choice.Engine}", ex);
                    _failedChoice = choice;
                    _failedAt = _clock.GetTimestamp();
                }
            }
            SpeakWithSystem(callout.Text, choice.SystemVoice, choice.Volume);
        }
    }

    private async Task SpeakWithEngineAsync(string text, Choice choice, CancellationToken ct)
    {
        var key = (choice.Engine, choice.Voice, text);
        if (!_remembered.TryGetValue(key, out var clip))
        {
            clip = await SynthesizeAsync(text, choice, ct).ConfigureAwait(false);
            if (_remembered.Count >= MaxRemembered) _remembered.Clear();
            _remembered[key] = clip;
        }

        await _speaking.WaitAsync(ct).ConfigureAwait(false); // a test and a callout take turns
        try { await _player.PlayAsync(clip.AtVolume(choice.Volume), ct).ConfigureAwait(false); }
        finally { _speaking.Release(); }
    }

    private async Task<SpeechClip> SynthesizeAsync(string text, Choice choice, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SynthesisTimeout);
        try
        {
            if (choice.Engine == VoiceEngine.Azure && _azure is not null)
            {
                var account = choice.Azure ?? throw new InvalidOperationException("Enter your Azure Speech key and its region first.");
                return await _azure.SynthesizeAsync(account, text, choice.Voice, timeout.Token).ConfigureAwait(false);
            }
            if (!_engines.TryGetValue(choice.Engine, out var engine))
                throw new PlatformNotSupportedException($"No {choice.Engine} voice in this app.");
            return await engine.SynthesizeAsync(text, choice.Voice, timeout.Token).ConfigureAwait(false);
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
