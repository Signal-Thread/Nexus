namespace Nexus.UI.Tests;

/// <summary>The consent prompt links to the app's privacy policy. Each app checks its own page, installer and settings.</summary>
public class PrivacyPolicyLinkTests
{
    [Fact]
    public void The_consent_prompt_links_to_it()
        => Assert.Contains("Click=\"OnOpenPrivacyPolicy\"",
            File.ReadAllText(Path.Combine(ArchitectureTests.RepoRoot(), "src/Nexus.UI/Views/ConsentWindow.axaml")));
}
