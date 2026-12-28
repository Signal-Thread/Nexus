using System.Collections.Concurrent;
using Nexus.Core.Settings;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class VoiceServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FakeSystemVoice _system = new();
    private readonly FakeEngine _edge = new();
    private readonly FakePlayer _player = new();

    private VoiceService Service(VoiceEngine engine = VoiceEngine.Edge)
    {
        var service = new VoiceService(_system, new Dictionary<VoiceEngine, ISpeechEngine> { [VoiceEngine.Edge] = _edge }, _player, a => a());
        service.Configure(new VoiceSettings { Engine = engine, VoiceName = "Zira", EdgeVoice = "Aria", Volume = 50 });
        return service;
    }

    [Fact]
    public void Nobody_sends_callouts_to_Microsoft_by_default()
    {
        Assert.Equal(VoiceEngine.System, new VoiceSettings().Engine);
        Service(new VoiceSettings().Engine).Speak("Fuel low");

        Assert.Equal(("Fuel low", "Zira", 50), Take(_system.Spoken));
        Assert.Empty(_edge.Asked);
    }

    [Fact]
    public void The_chosen_engine_speaks_with_its_own_voice_and_volume()
    {
        Service().Speak("Fuel low");

        Assert.Equal([500], Take(_player.Played).Samples);
        Assert.Equal(("Fuel low", "Aria"), Assert.Single(_edge.Asked));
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
        Assert.Single(_edge.Asked);
    }

    [Fact]
    public void A_failed_engine_hands_the_callout_to_the_system_voice_and_rests()
    {
        _edge.Failure = new HttpRequestException("down");
        var service = Service();

        service.Speak("Fuel low");
        service.Speak("Shields down");

        // In the system's default voice: "Aria" is not one of its names.
        Assert.Equal(("Fuel low", null, 50), Take(_system.Spoken));
        Assert.Equal(("Shields down", null, 50), Take(_system.Spoken));
        Assert.Single(_edge.Asked);
    }

    [Fact]
    public void Without_a_system_voice_the_engine_is_tried_every_time()
    {
        _system.IsAvailable = false;
        _edge.Failure = new HttpRequestException("down");
        var service = Service();

        service.Speak("one");
        service.Speak("two");

        Assert.True(SpinWait.SpinUntil(() => _edge.Asked.Count == 2, Patience));
        Assert.Empty(_system.Spoken);
    }

    [Fact]
    public async Task A_test_reports_the_failure_instead_of_falling_back()
    {
        _edge.Failure = new HttpRequestException("down");

        await Assert.ThrowsAsync<HttpRequestException>(() => Service(VoiceEngine.System).TestAsync("hello",
            new VoiceSettings { Engine = VoiceEngine.Edge }, TestContext.Current.CancellationToken));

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
        public bool IsReady => true;
        public IReadOnlyList<string> Voices => ["Aria"];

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
