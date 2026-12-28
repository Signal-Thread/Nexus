using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class EdgeSpeechEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 4, 7, 30, TimeSpan.Zero);

    [Fact]
    public void The_token_holds_for_five_minutes()
    {
        var token = EdgeSpeechEngine.AccessToken(Now);

        Assert.Matches("^[0-9A-F]{64}$", token);
        Assert.Equal(token, EdgeSpeechEngine.AccessToken(new DateTimeOffset(2026, 12, 28, 4, 5, 0, TimeSpan.Zero)));
        Assert.Equal(token, EdgeSpeechEngine.AccessToken(new DateTimeOffset(2026, 12, 28, 4, 9, 59, TimeSpan.Zero)));
        Assert.NotEqual(token, EdgeSpeechEngine.AccessToken(new DateTimeOffset(2026, 12, 28, 4, 10, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData("Killed by <break time='9s'/> & \"friends\"")]
    [InlineData("Bell\a and \ud800 half a pair \uffff")]
    public void Names_from_the_game_cannot_become_markup(string text)
    {
        var message = EdgeSpeechEngine.SsmlMessage("id", Now, "en-US-AriaNeural", text);

        var speak = XElement.Parse(message[(message.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        var prosody = Assert.Single(Assert.Single(speak.Elements()).Elements());
        Assert.Empty(prosody.Elements());
        Assert.StartsWith(text[..4], prosody.Value);
    }

    [Fact]
    public void Audio_comes_after_the_header_of_audio_messages_only()
    {
        Assert.Equal([1, 2, 3], EdgeSpeechEngine.AudioPayload(Message("X-RequestId:1\r\nPath:audio\r\n", 1, 2, 3)).ToArray());
        Assert.True(EdgeSpeechEngine.AudioPayload(Message("Path:other\r\n", 1, 2, 3)).IsEmpty);
        Assert.True(EdgeSpeechEngine.AudioPayload([0xFF, 0xFF, 1]).IsEmpty);
        Assert.True(EdgeSpeechEngine.AudioPayload([]).IsEmpty);
    }

    private static byte[] Message(string header, params byte[] audio)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)header.Length);
        return [.. length, .. Encoding.ASCII.GetBytes(header), .. audio];
    }
}
