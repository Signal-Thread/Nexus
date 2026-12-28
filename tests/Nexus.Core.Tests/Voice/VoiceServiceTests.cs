using System.Collections.Concurrent;
using Nexus.Core.Settings;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class VoiceServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FakeSystemVoice _system = new();
    private readonly FakeEngine _phonon = new();
    private readonly FakePlayer _player = new();

    private VoiceService Service(VoiceEngine engine = VoiceEngine.Phonon)
    {
        var service = new VoiceService(_system, new Dictionary<VoiceEngine, ISpeechEngine> { [VoiceEngine.Phonon] = _phonon }, _player, a => a());
        service.Configure(new VoiceSettings { Engine = engine, VoiceName = "Zira", PhononVoice = "Easton", Volume = 50 });
        return service;
    }

    [Fact]
    public void The_system_voice_speaks_by_default()
    {
        Assert.Equal(VoiceEngine.System, new VoiceSettings().Engine);
        Service(new VoiceSettings().Engine).Speak("Fuel low");

        Assert.Equal(("Fuel low", "Zira", 50), Take(_system.Spoken));
        Assert.Empty(_phonon.Asked);
    }

    [Fact]
    public void The_chosen_engine_speaks_with_its_own_voice_and_volume()
    {
        Service().Speak("Fuel low");

        Assert.Equal([500], Take(_player.Played).Samples);
        Assert.Equal(("Fuel low", "Easton"), Assert.Single(_phonon.Asked));
        Assert.Empty(_system.Spoken);
    }

    [Fact]
    public void A_repeated_callout_is_not_synthesized_again()
    {
        var service = Service();

        service.Speak("Shields down");
        service.Speak("Shields down");

        Take(_player.Played);
        Take(_player.Played);
        Assert.Single(_phonon.Asked);
    }

    [Fact]
    public void A_failed_engine_hands_the_callout_to_the_system_voice_and_rests()
    {
        _phonon.Failure = new InvalidOperationException("down");
        var service = Service();

        service.Speak("Fuel low");
        service.Speak("Shields down");

        // In the Windows voice the user had picked: "Easton" is not one of its names.
        Assert.Equal(("Fuel low", "Zira", 50), Take(_system.Spoken));
        Assert.Equal(("Shields down", "Zira", 50), Take(_system.Spoken));
        Assert.Single(_phonon.Asked);
    }

    [Fact]
    public void An_engine_that_is_not_installed_is_not_asked()
    {
        _phonon.IsReady = false;

        Service().Speak("Fuel low");

        Assert.Equal(("Fuel low", "Zira", 50), Take(_system.Spoken));
        Assert.Empty(_phonon.Asked);
    }

    [Fact]
    public void Without_a_system_voice_the_engine_is_tried_every_time()
    {
        _system.IsAvailable = false;
        _phonon.Failure = new InvalidOperationException("down");
        var service = Service();

        service.Speak("one");
        service.Speak("two");

        Assert.True(SpinWait.SpinUntil(() => _phonon.Asked.Count == 2, Patience));
        Assert.Empty(_system.Spoken);
    }

    [Fact]
    public async Task A_test_reports_the_failure_instead_of_falling_back()
    {
        _phonon.Failure = new InvalidOperationException("down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(VoiceEngine.System).TestAsync("hello",
            new VoiceSettings { Engine = VoiceEngine.Phonon }, TestContext.Current.CancellationToken));

        Assert.Empty(_system.Spoken);
    }

    [Fact]
    public void An_engine_number_from_a_newer_version_falls_back_to_the_system_voice()
    {
        Service((VoiceEngine)99).Speak("Fuel low");

        Assert.Equal("Fuel low", Take(_system.Spoken).Text);
    }

    private static T Take<T>(BlockingCollection<T> from)
    {
        Assert.True(from.TryTake(out var item, Patience));
        return item;
    }

    private sealed class FakeSystemVoice : IVoice
    {
        private int _volume;

        public BlockingCollection<(string Text, string? Voice, int Volume)> Spoken { get; } = [];
        public bool IsAvailable { get; set; } = true;
        public IReadOnlyList<string> AvailableVoices => ["Zira"];
        public string? SelectedVoice { get; private set; }
        public void SetVoice(string? name) => SelectedVoice = name;
        public void SetVolume(int percent) => _volume = percent;
        public void Speak(string text) => Spoken.Add((text, SelectedVoice, _volume));
    }

    private sealed class FakeEngine : ISpeechEngine
    {
        public ConcurrentQueue<(string Text, string? Voice)> Asked { get; } = [];
        public Exception? Failure { get; set; }
        public bool IsReady { get; set; } = true;
        public IReadOnlyList<string> Voices => ["Easton"];

        public Task<SpeechClip> SynthesizeAsync(string text, string? voice, CancellationToken ct)
        {
            Asked.Enqueue((text, voice));
            return Failure is null ? Task.FromResult(new SpeechClip([1000], 24000)) : Task.FromException<SpeechClip>(Failure);
        }
    }

    private sealed class FakePlayer : IClipPlayer
    {
        public BlockingCollection<SpeechClip> Played { get; } = [];
        public bool IsAvailable => true;

        public Task PlayAsync(SpeechClip clip, CancellationToken ct)
        {
            Played.Add(clip, ct);
            return Task.CompletedTask;
        }
    }
}
