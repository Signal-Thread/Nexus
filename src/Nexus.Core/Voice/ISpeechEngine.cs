namespace Nexus.Core.Voice;

/// <summary>Turns text into audio, for <see cref="VoiceService"/> to play.</summary>
public interface ISpeechEngine
{
    /// <summary>Whether it can speak now (everything it needs is installed).</summary>
    bool IsReady { get; }

    /// <summary>The voices to choose from. Empty until <see cref="IsReady"/>.</summary>
    IReadOnlyList<string> Voices { get; }

    /// <summary>Speak <paramref name="text"/> into a clip.</summary>
    /// <param name="text">What to say.</param>
    /// <param name="voice">One of <see cref="Voices"/>; null or an unknown name means the engine's default.</param>
    /// <param name="ct">Gives up.</param>
    Task<SpeechClip> SynthesizeAsync(string text, string? voice, CancellationToken ct);
}

/// <summary>Plays finished speech on the default audio device.</summary>
public interface IClipPlayer
{
    /// <summary>Whether this platform has a way to play audio.</summary>
    bool IsAvailable { get; }

    /// <summary>Play the clip; completes when it has been heard.</summary>
    Task PlayAsync(SpeechClip clip, CancellationToken ct);
}
