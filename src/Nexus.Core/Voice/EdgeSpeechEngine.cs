using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using NLayer;

namespace Nexus.Core.Voice;

/// <summary>
/// The online voices behind Microsoft Edge's Read Aloud. Free and without an account, but not a published API:
/// Microsoft can change or close it at any time, so whoever uses this needs something to fall back on. The text of
/// every callout is sent to Microsoft, so it runs only when the user has chosen it.
/// </summary>
public sealed class EdgeSpeechEngine : ISpeechEngine
{
    // What Edge itself sends. The token is the same in every copy of Edge: it names the feature, not a user.
    private const string ClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    private const string EdgeVersion = "155.0.4283.45";
    private const string Endpoint = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    private const string Origin = "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold";
    private const string OutputFormat = "audio-24khz-48kbitrate-mono-mp3";

    private const int MaxTextLength = 1000;             // a callout is one or two sentences
    private const int MaxAudioBytes = 8 * 1024 * 1024;  // over 20 minutes at 48 kbit/s

    private const string DefaultVoice = "en-US-AriaNeural";

    // Callouts are in English, so only English voices are offered: the service's list on 2026-12-28.
    private static readonly string[] EnglishVoices =
    [
        "en-AU-NatashaNeural", "en-AU-WilliamMultilingualNeural", "en-CA-ClaraNeural", "en-CA-LiamNeural",
        "en-GB-HollieNeural", "en-GB-OliverNeural", "en-HK-SamNeural", "en-HK-YanNeural", "en-IE-ConnorNeural",
        "en-IE-EmilyNeural", "en-IN-NeerjaNeural", "en-IN-NeerjaExpressiveNeural", "en-IN-PrabhatNeural",
        "en-KE-AsiliaNeural", "en-KE-ChilembaNeural", "en-NG-AbeoNeural", "en-NG-EzinneNeural", "en-NZ-MitchellNeural",
        "en-NZ-MollyNeural", "en-PH-JamesNeural", "en-PH-RosaNeural", "en-SG-LunaNeural", "en-SG-WayneNeural",
        "en-TZ-ElimuNeural", "en-TZ-ImaniNeural", "en-US-AnaNeural", "en-US-AndrewNeural", "en-US-AndrewMultilingualNeural",
        DefaultVoice, "en-US-AvaNeural", "en-US-AvaMultilingualNeural", "en-US-BrianNeural", "en-US-BrianMultilingualNeural",
        "en-US-ChristopherNeural", "en-US-EmmaNeural", "en-US-EmmaMultilingualNeural", "en-US-EricNeural", "en-US-GuyNeural",
        "en-US-JennyNeural", "en-US-MichelleNeural", "en-US-RogerNeural", "en-US-SteffanNeural", "en-ZA-LeahNeural",
        "en-ZA-LukeNeural",
    ];

    private readonly Uri _endpoint;
    private readonly TimeProvider _clock;
    private TimeSpan _clockSkew; // the service refuses a token made from a clock that is minutes off

    /// <summary>Speak through Microsoft's service.</summary>
    public EdgeSpeechEngine() : this(new Uri(Endpoint), TimeProvider.System) { }

    /// <summary>Test seam: another server and clock.</summary>
    internal EdgeSpeechEngine(Uri endpoint, TimeProvider clock)
    {
        _endpoint = endpoint;
        _clock = clock;
    }

    /// <inheritdoc />
    public bool IsReady => true;

    /// <inheritdoc />
    public IReadOnlyList<string> Voices => EnglishVoices;

    /// <inheritdoc />
    public async Task<SpeechClip> SynthesizeAsync(string text, string? voice, CancellationToken ct)
    {
        var known = EnglishVoices.FirstOrDefault(v => string.Equals(v, voice, StringComparison.OrdinalIgnoreCase)) ?? DefaultVoice;
        using var socket = await ConnectAsync(ct).ConfigureAwait(false);
        await SendAsync(socket, ConfigMessage(Now()), ct).ConfigureAwait(false);
        await SendAsync(socket, SsmlMessage(Guid.NewGuid().ToString("N"), Now(), known, text), ct).ConfigureAwait(false);
        return DecodeMp3(await ReceiveAudioAsync(socket, ct).ConfigureAwait(false));
    }

    private DateTimeOffset Now() => _clock.GetUtcNow() + _clockSkew;

    private async Task<ClientWebSocket> ConnectAsync(CancellationToken ct)
    {
        for (var retried = false; ; retried = true)
        {
            var socket = new ClientWebSocket();
            try
            {
                var major = EdgeVersion[..EdgeVersion.IndexOf('.')];
                socket.Options.CollectHttpResponseDetails = true;
                socket.Options.SetRequestHeader("Origin", Origin);
                socket.Options.SetRequestHeader("User-Agent",
                    $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36 Edg/{major}.0.0.0");
                var url = $"{_endpoint}?TrustedClientToken={ClientToken}&ConnectionId={Guid.NewGuid():N}"
                    + $"&Sec-MS-GEC={AccessToken(Now())}&Sec-MS-GEC-Version=1-{EdgeVersion}";
                await socket.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);
                return socket;
            }
            catch (WebSocketException) when (!retried && socket.HttpStatusCode == HttpStatusCode.Forbidden && TryReadSkew(socket))
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>Learn how far this PC's clock is off from the refusal's Date header.</summary>
    private bool TryReadSkew(ClientWebSocket socket)
    {
        var date = socket.HttpResponseHeaders?
            .FirstOrDefault(h => string.Equals(h.Key, "Date", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
        if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var server)) return false;
        _clockSkew = server - _clock.GetUtcNow();
        return true;
    }

    /// <summary>The Sec-MS-GEC value: the time in 100 ns ticks since 1601, down to five minutes, hashed with the client token.</summary>
    internal static string AccessToken(DateTimeOffset now)
    {
        var ticks = now.ToFileTime();
        ticks -= ticks % TimeSpan.FromMinutes(5).Ticks;
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticks.ToString(CultureInfo.InvariantCulture) + ClientToken)));
    }

    private static string Timestamp(DateTimeOffset now)
        => now.UtcDateTime.ToString("ddd MMM dd yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " GMT+0000 (Coordinated Universal Time)";

    private static string ConfigMessage(DateTimeOffset now)
        => $"X-Timestamp:{Timestamp(now)}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n"
            + """{"context":{"synthesis":{"audio":{"metadataoptions":{"sentenceBoundaryEnabled":"false","wordBoundaryEnabled":"false"},"outputFormat":"""
            + $"\"{OutputFormat}\"}}}}}}}}\r\n";

    internal static string SsmlMessage(string requestId, DateTimeOffset now, string voice, string text)
        => $"X-RequestId:{requestId}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{Timestamp(now)}Z\r\nPath:ssml\r\n\r\n"
            + "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>"
            + $"<voice name='{voice}'><prosody pitch='+0Hz' rate='+0%' volume='+0%'>{EscapeText(text)}</prosody></voice></speak>";

    // Names from the game end up in here: nothing in them may become markup or an invalid XML character.
    private static string EscapeText(string text)
    {
        if (text.Length > MaxTextLength) text = text[..MaxTextLength];
        var clean = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) // a lone surrogate comes out as U+FFFD
            clean.Append(Rune.IsControl(rune) || rune.Value is 0xFFFE or 0xFFFF ? " " : rune.ToString());
        return SecurityElement.Escape(clean.ToString());
    }

    private static Task SendAsync(WebSocket socket, string message, CancellationToken ct)
        => socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct);

    private static async Task<byte[]> ReceiveAudioAsync(WebSocket socket, CancellationToken ct)
    {
        using var audio = new MemoryStream();
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException("The speech service closed the connection before it finished.");
                message.Write(buffer, 0, part.Count);
                if (message.Length + audio.Length > MaxAudioBytes) throw new WebSocketException("The speech service sent too much audio.");
            } while (!part.EndOfMessage);

            var bytes = message.GetBuffer().AsMemory(0, (int)message.Length);
            if (part.MessageType == WebSocketMessageType.Binary)
            {
                audio.Write(AudioPayload(bytes.Span));
            }
            else if (Encoding.UTF8.GetString(bytes.Span).Contains("Path:turn.end", StringComparison.OrdinalIgnoreCase))
            {
                return audio.Length > 0 ? audio.ToArray() : throw new WebSocketException("The speech service sent no audio.");
            }
        }
    }

    /// <summary>The MP3 bytes in a binary message: a two-byte header length, the header, then the audio.</summary>
    internal static ReadOnlySpan<byte> AudioPayload(ReadOnlySpan<byte> message)
    {
        if (message.Length < 2) return [];
        var header = BinaryPrimitives.ReadUInt16BigEndian(message);
        if (message.Length < 2 + header) return [];
        return Encoding.UTF8.GetString(message.Slice(2, header)).Contains("Path:audio", StringComparison.OrdinalIgnoreCase)
            ? message[(2 + header)..]
            : [];
    }

    private static SpeechClip DecodeMp3(byte[] mp3)
    {
        using var file = new MpegFile(new MemoryStream(mp3));
        if (file.Channels != 1) throw new InvalidDataException($"Expected mono speech, got {file.Channels} channels.");
        var samples = new List<float>();
        var buffer = new float[4096];
        int read;
        while ((read = file.ReadSamples(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.AsSpan(0, read));
        return SpeechClip.FromFloats(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples), file.SampleRate);
    }
}
