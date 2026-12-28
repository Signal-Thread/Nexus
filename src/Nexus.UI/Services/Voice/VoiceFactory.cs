using Avalonia.Threading;
using Nexus.Core;
using Nexus.Core.Voice;

namespace Nexus.UI.Services.Voice;

/// <summary>Builds the <see cref="VoiceService"/> for the current OS.</summary>
public static class VoiceFactory
{
    /// <summary>
    /// Windows gets its own voices (SAPI), Phonon and Microsoft Edge; Linux the last two. Nothing is downloaded or sent
    /// until the user picks one of those in the settings. Call it on the UI thread.
    /// </summary>
    public static VoiceService Create(AppIdentity identity)
    {
        IVoice system = OperatingSystem.IsWindows() ? new SapiVoice() : new NullVoice();
        IClipPlayer player = OperatingSystem.IsWindows() ? new WaveOutPlayer() : new CommandLinePlayer();
        var engines = new Dictionary<VoiceEngine, ISpeechEngine>
        {
            [VoiceEngine.Phonon] = new PhononSpeechEngine(new PhononPack(identity)),
            [VoiceEngine.Edge] = new EdgeSpeechEngine(),
        };
        // SAPI is a COM object of the thread that made it. Dispatcher.UIThread is looked up only when something is said:
        // touching it earlier would set the dispatcher up before the app has.
        return new VoiceService(system, engines, player, action => Dispatcher.UIThread.Post(action));
    }
}
