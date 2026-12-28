namespace Nexus.Core.Voice;

/// <summary>What turns callouts into speech. Saved in the settings file as its number: don't renumber.</summary>
public enum VoiceEngine
{
    /// <summary>The operating system's own voices (SAPI on Windows; nothing elsewhere).</summary>
    System = 0,

    /// <summary>Gradium's Phonon model, run on this PC from files downloaded once (<see cref="PhononPack"/>).</summary>
    Phonon = 1,

    /// <summary>Microsoft Edge's online read-aloud voices. Every callout's text is sent to Microsoft.</summary>
    Edge = 2,
}
