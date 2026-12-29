using System.Text.RegularExpressions;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Secrets;

/// <summary>Picks the <see cref="ISecretStore"/> for this computer.</summary>
public static partial class SecretStores
{
    /// <summary>The fallback file's name, in the app's data folder.</summary>
    public const string FileName = "secrets.json";

    /// <summary>
    /// Windows Credential Manager on Windows, the Secret Service keyring on Linux, and an owner-only file where
    /// neither ever worked (see <see cref="SecretOutcome.WouldBeUnencrypted"/> for when one did). Cheap: nothing
    /// is contacted before the first call on the store. Create one per app.
    /// </summary>
    /// <param name="app">The app; its name keeps the two apps' secrets apart.</param>
    /// <param name="directory">Folder for the fallback file; the app's data folder when null.</param>
    /// <remarks>
    /// The credential store is the user's real one whatever <paramref name="directory"/> is, so tests use their own
    /// <see cref="ISecretStore"/> instead of this.
    /// </remarks>
    public static ISecretStore Create(AppIdentity app, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ISecretStore? os = OperatingSystem.IsWindows() ? new WindowsCredentialStore(app.Name)
            : OperatingSystem.IsLinux() ? new LibSecretStore(app.Name)
            : null;
        return new FallbackSecretStore(os, Path.Combine(directory ?? app.DataDirectory() ?? AppContext.BaseDirectory, FileName));
    }

    /// <summary>Guards against a secret being passed where the name goes, so the message must not repeat it.</summary>
    internal static void CheckName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!SafeName().IsMatch(name))
            throw new ArgumentException("A secret's name may only contain letters, digits, '.', '_' and '-'.", nameof(name));
    }

    /// <summary>All stores accept text, not binary values; reject embedded NULs before native calls.</summary>
    internal static bool CanStoreValue(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        if (!value.Contains('\0')) return true;
        Failures.Report("Secrets: invalid value", new InvalidDataException("The credential contains an unsupported character."));
        return false;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeName();
}
