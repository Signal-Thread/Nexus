using System.Text.RegularExpressions;

namespace Nexus.Core.Voice;

/// <summary>The user's own Azure Speech resource: its key and the address that key is sent to.</summary>
public sealed partial record AzureAccount
{
    private const string ResourceHosts = ".cognitiveservices.azure.com";

    private AzureAccount(string key, Uri address)
    {
        Key = key;
        Address = address;
    }

    /// <summary>The resource key. A secret: never log it.</summary>
    internal string Key { get; }

    /// <summary>What the API paths are relative to. Always a Microsoft host over HTTPS.</summary>
    internal Uri Address { get; }

    /// <summary>The address, without the key.</summary>
    public override string ToString() => Address.Host;

    /// <summary>
    /// The account from what the user copied out of the Azure portal ("Keys and Endpoint"), or null when that can't be one.
    /// </summary>
    /// <param name="key">Either of the resource's two keys.</param>
    /// <param name="regionOrEndpoint">The region ("eastus", "East US") or the endpoint ("https://name.cognitiveservices.azure.com/").</param>
    public static AzureAccount? From(string? key, string? regionOrEndpoint)
    {
        key = key?.Trim();
        if (string.IsNullOrEmpty(key) || !key.All(char.IsAsciiLetterOrDigit)) return null;
        return AddressOf(regionOrEndpoint?.Trim() ?? "") is { } address ? new AzureAccount(key, address) : null;
    }

    // Only Microsoft's own hosts are accepted: the key goes to whatever this returns.
    private static Uri? AddressOf(string place)
    {
        if (!place.Contains('.')) return Regional(place.Replace(" ", "", StringComparison.Ordinal));

        if (!Uri.TryCreate(place.Contains("://", StringComparison.Ordinal) ? place : "https://" + place, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps) return null;

        var name = uri.Host.Split('.')[0];
        if (uri.Host == name + ResourceHosts) return new Uri($"https://{uri.Host}/tts/cognitiveservices/");
        // What the portal shows for a resource without a name of its own: https://eastus.api.cognitive.microsoft.com/
        return uri.Host == name + ".api.cognitive.microsoft.com" || uri.Host == name + ".tts.speech.microsoft.com" ? Regional(name) : null;
    }

    private static Uri? Regional(string region)
        => RegionName().IsMatch(region) ? new Uri($"https://{region.ToLowerInvariant()}.tts.speech.microsoft.com/cognitiveservices/") : null;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{2,29}$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionName();
}
