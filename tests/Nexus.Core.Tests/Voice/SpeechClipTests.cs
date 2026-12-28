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

    [Theory]
    [InlineData(8000, 26213)]                     // a quiet voice comes up to 80%
    [InlineData(short.MinValue, -26213)]          // a loud one comes down to it
    [InlineData(100, 400)]                        // near silence is not blown up
    [InlineData(0, 0)]
    public void Leveling_makes_voices_equally_loud(short peak, short expected)
        => Assert.Equal(expected, new SpeechClip([0, peak], 24000).Leveled().Samples[1]);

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
