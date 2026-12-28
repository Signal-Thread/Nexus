using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class SpeechClipTests
{
    [Fact]
    public void A_clip_survives_a_round_trip_through_wav()
    {
        var clip = new SpeechClip([0, 1000, -1000, short.MaxValue, short.MinValue], 24000);

        var read = SpeechClip.FromWav(clip.ToWav());

        Assert.Equal(clip.Samples, read.Samples);
        Assert.Equal(24000, read.SampleRate);
    }

    [Fact]
    public void Volume_scales_the_samples()
    {
        var clip = new SpeechClip([1000, -1000], 24000);

        Assert.Equal([500, -500], clip.AtVolume(50).Samples);
        Assert.Equal([0, 0], clip.AtVolume(0).Samples);
        Assert.Same(clip, clip.AtVolume(150));
    }

    [Fact]
    public void Loud_floats_are_clipped_not_wrapped()
        => Assert.Equal([short.MaxValue, -short.MaxValue], SpeechClip.FromFloats([1.5f, -1.5f], 24000).Samples);

    [Fact]
    public void Broken_files_are_refused()
    {
        var wav = new SpeechClip([1, 2, 3], 24000).ToWav();
        for (var length = 0; length < 44; length++)
            Assert.Throws<InvalidDataException>(() => SpeechClip.FromWav(wav.AsSpan(0, length)));

        wav[22] = 2; // stereo
        Assert.Throws<InvalidDataException>(() => SpeechClip.FromWav(wav));
    }
}
