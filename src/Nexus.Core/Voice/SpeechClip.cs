using System.Buffers.Binary;

namespace Nexus.Core.Voice;

/// <summary>Finished speech: mono 16-bit samples.</summary>
/// <param name="Samples">The samples.</param>
/// <param name="SampleRate">Samples per second.</param>
public sealed record SpeechClip(short[] Samples, int SampleRate)
{
    private const int WavHeaderBytes = 44;

    /// <summary>How long the clip plays.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Samples.Length / SampleRate);

    /// <summary>The same speech at <paramref name="percent"/> of its loudness (0-100).</summary>
    public SpeechClip AtVolume(int percent)
    {
        var volume = Math.Clamp(percent, 0, 100);
        return volume == 100 ? this : this with { Samples = Array.ConvertAll(Samples, s => (short)(s * volume / 100)) };
    }

    /// <summary>
    /// The same speech with its loudest sample at 80% of full scale, about as loud as the Windows voices. Near silence is
    /// raised four times at most, so noise stays noise.
    /// </summary>
    public SpeechClip Leveled()
    {
        const double target = 0.8 * short.MaxValue, maxGain = 4;
        var peak = 0;
        foreach (var s in Samples) peak = Math.Max(peak, Math.Abs((int)s));
        if (peak == 0) return this;
        var gain = Math.Min(target / peak, maxGain);
        return this with { Samples = Array.ConvertAll(Samples, s => (short)(s * gain)) };
    }

    /// <summary>The clip from floating-point samples in [-1, 1]; anything outside is clipped.</summary>
    public static SpeechClip FromFloats(ReadOnlySpan<float> samples, int sampleRate)
    {
        var pcm = new short[samples.Length];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
        return new SpeechClip(pcm, sampleRate);
    }

    /// <summary>The clip as a WAV file.</summary>
    public byte[] ToWav()
    {
        var data = Samples.Length * sizeof(short);
        var wav = new byte[WavHeaderBytes + data];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], wav.Length - 8);
        "WAVEfmt "u8.CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], SampleRate * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], data);
        for (var i = 0; i < Samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(span[(WavHeaderBytes + i * sizeof(short))..], Samples[i]);
        return wav;
    }

    /// <summary>Reads a mono WAV file of 16-bit integer or 32-bit float samples.</summary>
    /// <exception cref="InvalidDataException">It is not one.</exception>
    public static SpeechClip FromWav(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Not a WAV file.");

        int format = 0, channels = 0, rate = 0, bits = 0;
        for (var at = 12; at + 8 <= wav.Length;)
        {
            var id = wav.Slice(at, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wav[(at + 4)..]);
            var body = wav[(at + 8)..];
            if (size < body.Length) body = body[..(int)size];

            if (id.SequenceEqual("fmt "u8) && body.Length >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                // WAVE_FORMAT_EXTENSIBLE: the real format opens the sub-format GUID.
                if (format == 0xFFFE && body.Length >= 26) format = BinaryPrimitives.ReadUInt16LittleEndian(body[24..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (channels != 1 || rate <= 0) break;
                if (format == 1 && bits == 16)
                {
                    var pcm = new short[body.Length / 2];
                    for (var i = 0; i < pcm.Length; i++) pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(i * 2)..]);
                    return new SpeechClip(pcm, rate);
                }
                if (format == 3 && bits == 32)
                {
                    var floats = new float[body.Length / 4];
                    for (var i = 0; i < floats.Length; i++) floats[i] = BinaryPrimitives.ReadSingleLittleEndian(body[(i * 4)..]);
                    return FromFloats(floats, rate);
                }
                break;
            }
            // Chunks are padded to an even length.
            var next = at + 8 + (long)size + (size & 1);
            if (next > wav.Length) break;
            at = (int)next;
        }
        throw new InvalidDataException($"Unsupported WAV file (format {format}, {channels} channels, {bits} bits).");
    }
}
