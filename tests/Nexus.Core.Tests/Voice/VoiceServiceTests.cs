using System.Collections.Concurrent;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class VoiceServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FakeSystemVoice _system = new();
    private readonly FakeEngine _phonon = new();
    private readonly FakePlayer _player = new();

    private static VoiceSettings Settings(VoiceEngine engine = VoiceEngine.Phonon, bool enabled = true)
        => new() { Enabled = enabled, Engine = engine, VoiceName = "Zira", PhononVoice = "Easton", Volume = 50 };

    private VoiceService Service(VoiceEngine engine = VoiceEngine.Phonon, Action<Action>? postSystem = null)
    {
        var service = new VoiceService(_system, new Dictionary<VoiceEngine, ISpeechEngine> { [VoiceEngine.Phonon] = _phonon }, _player, postSystem ?? (a => a()));
        service.Configure(Settings(engine));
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

    [Fact]
    public void Turning_callouts_off_while_one_is_made_stops_it_and_everything_waiting()
    {
        _phonon.Gate = new TaskCompletionSource();
        AssertStopsQuietly(() => Assert.True(SpinWait.SpinUntil(() => _phonon.Asked.Count == 1, Patience)));
        Assert.Equal(["one", "after"], _phonon.Asked.Select(a => a.Text));
    }

    [Fact]
    public void Turning_callouts_off_while_one_plays_stops_it_and_everything_waiting()
    {
        _player.Gate = new TaskCompletionSource();
        AssertStopsQuietly(() => Take(_player.Played));
        Assert.Equal(["one", "after"], _phonon.Asked.Select(a => a.Text));
    }

    // Three callouts, off once the first is under way, on again, one more: only that one may be heard.
    private void AssertStopsQuietly(Action untilUnderWay)
    {
        var reported = new ConcurrentQueue<string>();
        void Record(Failure failure) => reported.Enqueue(failure.Area);
        Failures.Reported += Record;
        try
        {
            var service = Service();
            service.Speak("one");
            service.Speak("two");
            service.Speak("three");
            untilUnderWay();

            service.Configure(Settings(enabled: false));
            _phonon.Gate = _player.Gate = null;
            service.Configure(Settings());
            service.Speak("after");

            AssertOnlyHeard("after");
            Assert.DoesNotContain("Voice: speak with Phonon", reported);
        }
        finally { Failures.Reported -= Record; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_engine_that_ignores_being_stopped_is_not_heard(bool fails)
    {
        var gate = _phonon.Gate = new TaskCompletionSource();
        _phonon.IgnoresCancellation = true;
        var service = Service();
        service.Speak("one");
        Assert.True(SpinWait.SpinUntil(() => _phonon.Asked.Count == 1, Patience));

        service.Configure(Settings(enabled: false));
        service.Configure(Settings());
        _phonon.Gate = null;
        if (fails) gate.SetException(new IOException("late")); else gate.SetResult();

        // The next one is answered by the engine too: a stopped callout doesn't send it to rest.
        service.Speak("after");
        AssertOnlyHeard("after");
    }

    [Fact]
    public async Task Callouts_are_silent_while_they_are_off_but_a_test_is_heard()
    {
        var service = Service();
        service.Configure(Settings(enabled: false));

        service.Speak("dropped");
        await service.TestAsync("test", Settings(enabled: false), TestContext.Current.CancellationToken);
        Take(_player.Played);
        await service.TestAsync("test", Settings(VoiceEngine.System, enabled: false), TestContext.Current.CancellationToken);

        Assert.Equal("test", Take(_system.Spoken).Text);
        Assert.Equal("test", Assert.Single(_phonon.Asked).Text);
    }

    [Fact]
    public void Turning_callouts_off_stops_the_system_voice_and_what_was_on_its_way_to_it()
    {
        var posted = new Queue<Action>();
        var service = Service(VoiceEngine.System, posted.Enqueue);
        service.Speak("one");

        service.Configure(Settings(VoiceEngine.System, enabled: false));
        service.Configure(Settings(VoiceEngine.System));
        while (posted.TryDequeue(out var action)) action();

        Assert.Empty(_system.Spoken);
        Assert.Equal(1, _system.Stops);
    }

    [Fact]
    public void Starting_with_callouts_off_leaves_the_system_voice_alone()
    {
        // The app applies the settings before its dispatcher exists.
        var service = new VoiceService(_system, new Dictionary<VoiceEngine, ISpeechEngine>(), _player, _ => Assert.Fail("posted"));

        service.Configure(Settings(VoiceEngine.System, enabled: false));

        Assert.Equal(0, _system.Stops);
    }

    [Fact]
    public void Changing_the_volume_keeps_what_is_waiting()
    {
        var gate = _player.Gate = new TaskCompletionSource();
        var service = Service();
        service.Speak("one");
        service.Speak("two");
        Take(_player.Played);

        var louder = Settings();
        louder.Volume = 100;
        service.Configure(louder);
        _player.Gate = null;
        gate.SetResult();

        Assert.Equal([1000], Take(_player.Played).Samples);
    }

    // The rate tells the clips apart.
    private static SpeechClip Clip(string text) => new([1000], 24000 + text.Length);

    private void AssertOnlyHeard(string text)
    {
        Assert.Equal(Clip(text).SampleRate, Take(_player.Played).SampleRate);
        Assert.Empty(_player.Played);
        Assert.Empty(_system.Spoken);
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
        public int Stops { get; private set; }
        public void Stop() => Stops++;
        public void Speak(string text) => Spoken.Add((text, SelectedVoice, _volume));
    }

    private sealed class FakeEngine : ISpeechEngine
    {
        public ConcurrentQueue<(string Text, string? Voice)> Asked { get; } = [];
        public Exception? Failure { get; set; }
        public volatile TaskCompletionSource? Gate;
        public bool IgnoresCancellation { get; set; }
        public bool IsReady { get; set; } = true;
        public IReadOnlyList<string> Voices => ["Easton"];

        public async Task<SpeechClip> SynthesizeAsync(string text, string? voice, CancellationToken ct)
        {
            var gate = Gate; // before Asked: the test opens it once it sees the question
            Asked.Enqueue((text, voice));
            if (gate is not null) await gate.Task.WaitAsync(IgnoresCancellation ? CancellationToken.None : ct);
            return Failure is null ? Clip(text) : throw Failure;
        }
    }

    private sealed class FakePlayer : IClipPlayer
    {
        public BlockingCollection<SpeechClip> Played { get; } = [];
        public bool IsAvailable => true;

        public volatile TaskCompletionSource? Gate;

        public async Task PlayAsync(SpeechClip clip, CancellationToken ct)
        {
            var gate = Gate;
            Played.Add(clip, ct);
            if (gate is not null) await gate.Task.WaitAsync(ct);
        }
    }
}
