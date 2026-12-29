using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Xml.Linq;

namespace Nexus.Core.Voice;

/// <summary>
/// Microsoft's Azure Speech, over its documented REST API and with the user's own key. The text of a callout goes to
/// Microsoft, so nothing is sent until the user has picked this engine and entered a key.
/// </summary>
public sealed class AzureSpeech
{
    /// <summary>Where the user creates the Speech resource whose key this needs.</summary>
    public const string CreateResourcePage = "https://portal.azure.com/#create/Microsoft.CognitiveServicesSpeechServices";

    /// <summary>What speaks when the user chose no voice.</summary>
    internal const string DefaultVoice = "en-US-AvaMultilingualNeural";

    private const string KeyHeader = "Ocp-Apim-Subscription-Key";
    private const string Neural = "Neural";
    private const int SampleRate = 24000;
    private const string OutputFormat = "raw-24khz-16bit-mono-pcm"; // SampleRate, without a header to trust
    private static readonly XNamespace Ssml = "http://www.w3.org/2001/10/synthesis";

    private readonly HttpClient _http;
    private volatile VoiceList? _voices;

    private sealed record VoiceList(AzureAccount Account, IReadOnlyList<string> Names);

    private sealed record VoiceEntry(string? ShortName, string? Locale, string? Status);

    /// <summary>The service, for one app.</summary>
    public AzureSpeech(AppIdentity identity) : this(ClientFor(identity))
    {
    }

    /// <summary>Test seam: another client.</summary>
    internal AzureSpeech(HttpClient http) => _http = http;

    // No redirects: they would carry the key to another host. The time limit is the caller's.
    private static HttpClient ClientFor(AppIdentity identity)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 32 * 1024 * 1024, // ten minutes of speech, the most Azure makes at once
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(identity.UserAgent("Voices"));
        return http;
    }

    /// <summary>The voices <see cref="LoadVoicesAsync"/> last found for <paramref name="account"/>; empty before that.</summary>
    public IReadOnlyList<string> VoicesFor(AzureAccount? account)
        => _voices is { } known && known.Account == account ? known.Names : [];

    /// <summary>
    /// Ask for the English voices, which also checks the key. The "HD" ones are left out: they are billed at a higher price.
    /// </summary>
    /// <exception cref="HttpRequestException">Azure refused or could not be reached; the message is fit for the user.</exception>
    public async Task<IReadOnlyList<string>> LoadVoicesAsync(AzureAccount account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(account.Address, "voices/list"));
        using var response = await SendAsync(request, account, ct).ConfigureAwait(false);
        var all = await response.Content.ReadFromJsonAsync<VoiceEntry[]>(ct).ConfigureAwait(false) ?? [];
        var names = all
            .Where(v => v.Locale?.StartsWith("en-", StringComparison.Ordinal) == true && v.Status != "Deprecated")
            .Select(v => v.ShortName)
            .OfType<string>()
            .Where(n => n.EndsWith(Neural, StringComparison.Ordinal) && !n.Contains(':')) // "en-US-Ava:DragonHDLatestNeural"
            .OrderBy(DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _voices = new VoiceList(account, names);
        return names;
    }

    /// <summary>A voice as people would say it: "Ryan (en-GB)" for <c>en-GB-RyanNeural</c>.</summary>
    public static string DisplayName(string voice)
    {
        ArgumentNullException.ThrowIfNull(voice);
        var name = voice.LastIndexOf('-') + 1;
        if (name < 2 || !voice.EndsWith(Neural, StringComparison.Ordinal)) return voice;
        return $"{voice[name..^Neural.Length].Replace("Multilingual", " Multilingual", StringComparison.Ordinal)} ({voice[..(name - 1)]})";
    }

    /// <summary>Speak <paramref name="text"/> into a clip.</summary>
    /// <param name="account">Whose key to use.</param>
    /// <param name="text">What to say.</param>
    /// <param name="voice">A name from <see cref="LoadVoicesAsync"/>, or null for the default.</param>
    /// <param name="ct">Gives up.</param>
    /// <exception cref="HttpRequestException">Azure refused or could not be reached; the message is fit for the user.</exception>
    public async Task<SpeechClip> SynthesizeAsync(AzureAccount account, string text, string? voice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(text);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(account.Address, "v1"));
        request.Headers.Add("X-Microsoft-OutputFormat", OutputFormat);
        request.Content = new StringContent(ToSsml(text, voice ?? DefaultVoice), Encoding.UTF8, "application/ssml+xml");
        using var response = await SendAsync(request, account, ct).ConfigureAwait(false);

        var pcm = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (pcm.Length < sizeof(short)) throw new InvalidDataException("Azure Speech answered without any speech.");
        var samples = new short[pcm.Length / sizeof(short)];
        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * sizeof(short)));
        return new SpeechClip(samples, SampleRate).Leveled();
    }

    private static string ToSsml(string text, string voice)
    {
        // XML can't hold these at all, not even escaped.
        var clean = string.Concat(text.EnumerateRunes().Where(r => !Rune.IsControl(r) && r.Value is not (0xFFFE or 0xFFFF)));
        return new XElement(Ssml + "speak",
            new XAttribute("version", "1.0"),
            new XAttribute(XNamespace.Xml + "lang", "en-US"),
            new XElement(Ssml + "voice", new XAttribute("name", voice), clean)).ToString(SaveOptions.DisableFormatting);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, AzureAccount account, CancellationToken ct)
    {
        request.Headers.Add(KeyHeader, account.Key);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException(ex.HttpRequestError, $"{account} could not be reached. Check the region and your internet connection.", ex);
        }
        if (response.IsSuccessStatusCode) return response;

        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException(status switch
        {
            HttpStatusCode.Unauthorized => "Azure refused the key. Check that the key and the region belong to the same Speech resource.",
            HttpStatusCode.Forbidden => "Azure refused the request: this month's free characters may be used up, or the resource doesn't allow this PC.",
            HttpStatusCode.TooManyRequests => "Azure is limiting this key: too many callouts in a minute, or this month's free characters are used up.",
            _ => $"Azure Speech answered with error {(int)status}.",
        }, null, status);
    }
}
