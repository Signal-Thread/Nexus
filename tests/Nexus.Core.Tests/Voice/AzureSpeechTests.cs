using System.Net;
using System.Xml.Linq;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;
using Nexus.Core.Voice;

namespace Nexus.Core.Tests.Voice;

public class AzureSpeechTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    private readonly FakeAzure _azure = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AzureAccount Account(string place = "eastus") => AzureAccount.From(Key, place)!;

    [Theory]
    [InlineData("eastus", "https://eastus.tts.speech.microsoft.com/cognitiveservices/")]
    [InlineData(" East US 2 ", "https://eastus2.tts.speech.microsoft.com/cognitiveservices/")]
    [InlineData("https://eastus.api.cognitive.microsoft.com/", "https://eastus.tts.speech.microsoft.com/cognitiveservices/")]
    [InlineData("https://my-speech.cognitiveservices.azure.com/", "https://my-speech.cognitiveservices.azure.com/tts/cognitiveservices/")]
    [InlineData("My-Speech.cognitiveservices.azure.com", "https://my-speech.cognitiveservices.azure.com/tts/cognitiveservices/")]
    public void The_region_or_the_endpoint_gives_the_address(string place, string address)
        => Assert.Equal(address, Account(place).Address.AbsoluteUri);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("eastus/evil")]
    [InlineData("evil.example/x")]
    [InlineData("https://evil.example/?a=.cognitiveservices.azure.com")]
    [InlineData("https://my.cognitiveservices.azure.com.evil.example/")]
    [InlineData("https://my.cognitiveservices.azure.com@evil.example/")]
    [InlineData("http://my.cognitiveservices.azure.com/")]
    public void The_key_is_only_sent_to_Microsoft_over_https(string? place)
        => Assert.Null(AzureAccount.From(Key, place));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    public void Something_that_is_no_key_is_no_account(string? key) => Assert.Null(AzureAccount.From(key, "eastus"));

    [Fact]
    public void An_account_does_not_show_its_key() => Assert.DoesNotContain(Key, $"{Account()}");

    [Fact]
    public async Task Speech_is_asked_for_with_the_key_and_the_voice()
    {
        _azure.Body = [0, 0, 0, 64, 0, 192]; // 0, 16384, -16384

        var clip = await _azure.Speech.SynthesizeAsync(Account(), "Hull < 50% & \"falling\"\u0001", "en-GB-RyanNeural", Ct);

        Assert.Equal(24000, clip.SampleRate);
        Assert.Equal(3, clip.Samples.Length);
        Assert.Equal(-clip.Samples[1], clip.Samples[2]);
        Assert.Equal("https://eastus.tts.speech.microsoft.com/cognitiveservices/v1", _azure.Url);
        Assert.Equal(Key, _azure.SentKey);
        Assert.Equal("application/ssml+xml", _azure.ContentType);
        var voice = Assert.Single(XElement.Parse(_azure.Sent!).Elements());
        Assert.Equal("en-GB-RyanNeural", voice.Attribute("name")!.Value);
        Assert.Equal("Hull < 50% & \"falling\"", voice.Value);
    }

    [Fact]
    public async Task An_empty_answer_is_a_failure()
        => await Assert.ThrowsAsync<InvalidDataException>(() => _azure.Speech.SynthesizeAsync(Account(), "Fuel low", null, Ct));

    [Fact]
    public async Task Only_the_English_voices_at_the_normal_price_are_listed()
    {
        _azure.Body = """
            [{"ShortName":"en-US-JennyNeural","Locale":"en-US","Status":"GA"},
             {"ShortName":"en-US-Ava:DragonHDLatestNeural","Locale":"en-US","Status":"GA"},
             {"ShortName":"de-DE-KatjaNeural","Locale":"de-DE","Status":"GA"},
             {"ShortName":"en-US-OldNeural","Locale":"en-US","Status":"Deprecated"},
             {"ShortName":"en-GB-AbbiNeural","Locale":"en-GB","Status":"GA"}]
            """u8.ToArray();
        Assert.Empty(_azure.Speech.VoicesFor(Account()));

        var voices = await _azure.Speech.LoadVoicesAsync(Account(), Ct);

        Assert.Equal(["en-GB-AbbiNeural", "en-US-JennyNeural"], voices);
        Assert.Equal("https://eastus.tts.speech.microsoft.com/cognitiveservices/voices/list", _azure.Url);
        Assert.Equal(voices, _azure.Speech.VoicesFor(Account()));
        Assert.Empty(_azure.Speech.VoicesFor(Account("westus")));
    }

    [Theory]
    [InlineData("en-GB-RyanNeural", "Ryan (en-GB)")]
    [InlineData("en-US-AvaMultilingualNeural", "Ava Multilingual (en-US)")]
    [InlineData("something else", "something else")]
    [InlineData("-Neural", "-Neural")]
    public void Voices_are_shown_by_their_name(string voice, string shown) => Assert.Equal(shown, AzureSpeech.DisplayName(voice));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, FailureKind.UserAction)]
    [InlineData(HttpStatusCode.Forbidden, FailureKind.UserAction)]
    [InlineData(HttpStatusCode.TooManyRequests, FailureKind.Environmental)]
    [InlineData(HttpStatusCode.ServiceUnavailable, FailureKind.Environmental)]
    [InlineData(HttpStatusCode.Redirect, FailureKind.Fault)]
    public async Task A_refusal_says_why_without_the_key_or_the_text(HttpStatusCode status, FailureKind kind)
    {
        _azure.Status = status;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _azure.Speech.SynthesizeAsync(Account(), "Fuel low", null, Ct));

        Assert.Equal(kind, FailureClassifier.Classify(ex));
        Assert.DoesNotContain(Key, ex.ToString());
        Assert.DoesNotContain("Fuel low", ex.ToString());
    }

    [Fact]
    public void Copying_the_voice_takes_the_Azure_choices_along()
    {
        var copy = new VoiceSettings();
        copy.CopyVoiceFrom(new VoiceSettings { Engine = VoiceEngine.Azure, AzureKey = Key, AzureRegion = "eastus", AzureVoice = "en-GB-RyanNeural" });

        Assert.Equal(Account(), copy.AzureAccount());
        Assert.Equal("en-GB-RyanNeural", copy.VoiceFor(VoiceEngine.Azure));
    }
}

/// <summary>Azure Speech without the network.</summary>
internal sealed class FakeAzure : HttpMessageHandler
{
    public FakeAzure() => Speech = new AzureSpeech(new HttpClient(this));

    public AzureSpeech Speech { get; }
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public byte[] Body { get; set; } = [];
    public int Requests { get; private set; }
    public string? Url { get; private set; }
    public string? SentKey { get; private set; }
    public string? ContentType { get; private set; }
    public string? Sent { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        Url = request.RequestUri!.AbsoluteUri;
        SentKey = request.Headers.GetValues("Ocp-Apim-Subscription-Key").Single();
        ContentType = request.Content?.Headers.ContentType?.MediaType;
        Sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(Status) { Content = new ByteArrayContent(Body) };
    }
}
