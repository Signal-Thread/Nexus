using Nexus.Core.Voice;

namespace Nexus.Core.Settings;

/// <summary>
/// Settings for spoken callouts (fuel low, scan complete, shopping-list item acquired). Spoken by
/// <see cref="VoiceService"/> with the engine chosen here.
/// </summary>
public sealed class VoiceSettings
{
    /// <summary>When true, callouts are spoken. Default off.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// What speaks. The operating system's voices unless the user picks another.
    /// </summary>
    public VoiceEngine Engine { get; set; }

    /// <summary>Chosen voice of the operating system (as reported by <c>IVoice.AvailableVoices</c>), or null for its default.</summary>
    public string? VoiceName { get; set; }

    /// <summary>Chosen Phonon voice, or null for the default.</summary>
    public string? PhononVoice { get; set; }

    /// <summary>Chosen Azure voice (its short name, "en-GB-RyanNeural"), or null for the default.</summary>
    public string? AzureVoice { get; set; }

    /// <summary>The user's own Azure Speech key. A secret, kept in the settings file like the apps' other keys.</summary>
    public string? AzureKey { get; set; }

    /// <summary>The region or the endpoint of the resource <see cref="AzureKey"/> belongs to.</summary>
    public string? AzureRegion { get; set; }

    /// <summary>The Azure Speech resource entered here, or null while the key or the region is missing or can't be right.</summary>
    public AzureAccount? AzureAccount() => Nexus.Core.Voice.AzureAccount.From(AzureKey, AzureRegion);

    /// <summary>The voice chosen for <paramref name="engine"/>, or null for its default.</summary>
    public string? VoiceFor(VoiceEngine engine) => engine switch
    {
        VoiceEngine.Phonon => PhononVoice,
        VoiceEngine.Azure => AzureVoice,
        _ => VoiceName,
    };

    /// <summary>Choose <paramref name="name"/> (null for the default) as the voice of <paramref name="engine"/>.</summary>
    public void SetVoiceFor(VoiceEngine engine, string? name)
    {
        switch (engine)
        {
            case VoiceEngine.Phonon: PhononVoice = name; break;
            case VoiceEngine.Azure: AzureVoice = name; break;
            default: VoiceName = name; break;
        }
    }

    /// <summary>Take over who speaks and how loud (the engine, each engine's voice, the Azure key, the volume), but not what is spoken.</summary>
    public void CopyVoiceFrom(VoiceSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Engine = other.Engine;
        VoiceName = other.VoiceName;
        PhononVoice = other.PhononVoice;
        AzureVoice = other.AzureVoice;
        AzureKey = other.AzureKey;
        AzureRegion = other.AzureRegion;
        Volume = Math.Clamp(other.Volume, 0, 100);
    }

    /// <summary>Playback volume, 0-100.</summary>
    public int Volume { get; set; } = 100;

    /// <summary>
    /// Names of <c>VoiceCalloutKind</c> members that are turned off. Empty (the default) means every
    /// callout kind is enabled; a name present here is silenced.
    /// </summary>
    public HashSet<string> DisabledCallouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
