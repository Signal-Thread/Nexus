using System.Runtime.InteropServices;
using Nexus.Core.Secrets;

namespace Nexus.Core.Tests.Secrets;

/// <summary>
/// The real credential store of the computer the tests run on, with a made-up value under a name of its own that is
/// removed again. Skipped where there is none or it is locked, as on a build server without a desktop.
/// </summary>
public class OsSecretStoreTests
{
    private static ISecretStore Store()
    {
        ISecretStore store = OperatingSystem.IsWindows() ? new WindowsCredentialStore("Nexus.Core.Tests") : new LibSecretStore("Nexus.Core.Tests");
        if (store.Read("probe") is { Status: SecretReadStatus.Unavailable } read)
        {
            if (read.Outcome is SecretOutcome.Locked or SecretOutcome.NotAvailable)
                Assert.Skip($"No usable credential store here: {read}");
            Assert.Fail($"Unexpected credential-store probe failure: {read}");
        }
        return store;
    }

    [Fact]
    public void Saves_replaces_reads_and_deletes()
    {
        var store = Store();
        var name = $"test-{Guid.NewGuid():N}";
        var first = store.TryWrite(name, "made-up-value-1");
        if (first is SecretOutcome.Locked or SecretOutcome.NotAvailable)
            Assert.Skip($"The credential store takes nothing: {first}");
        Assert.Equal(SecretOutcome.Ok, first);
        try
        {
            Assert.Equal("made-up-value-1", store.Read(name).Value);
            Assert.Equal(SecretOutcome.Ok, store.TryWrite(name, "made-up-välue-2"));
            Assert.Equal("made-up-välue-2", store.Read(name).Value);
            // Exercise repeated search/store/free callbacks; libsecret reuses the cached native exports.
            for (var i = 0; i < 16; i++)
            {
                var value = $"made-up-repeat-{i}";
                Assert.Equal(SecretOutcome.Ok, store.TryWrite(name, value));
                Assert.Equal(value, store.Read(name).Value);
            }
        }
        finally
        {
            Assert.Equal(SecretOutcome.Ok, store.TryDelete(name));
        }
        Assert.Equal(SecretReadStatus.Absent, store.Read(name).Status);
        Assert.Equal(SecretOutcome.Ok, store.TryDelete(name));
    }

    [Fact]
    public void Embedded_NUL_is_rejected_even_without_a_credential_service()
    {
        ISecretStore store = OperatingSystem.IsWindows()
            ? new WindowsCredentialStore("Nexus.Core.Tests")
            : new LibSecretStore("Nexus.Core.Tests");
        Assert.Equal(SecretOutcome.Failed, store.TryWrite("invalid-test", "made-up\0truncated"));
    }

    [Fact]
    public void An_expired_native_deadline_is_a_failure_without_accessing_the_keyring()
    {
        var store = new LibSecretStore("Nexus.Core.Tests");
        var read = store.Read("deadline-test", mayPrompt: false, new SecretDeadline(TimeSpan.Zero));
        Assert.Equal(SecretReadStatus.Unavailable, read.Status);
        Assert.Equal(SecretOutcome.Failed, read.Outcome);
        Assert.Equal(SecretOutcome.Failed, store.TryDelete("deadline-test", false, new SecretDeadline(TimeSpan.Zero)));
    }

    [Fact]
    public void The_Windows_structure_has_the_layout_of_wincred_h()
    {
        if (IntPtr.Size != 8) Assert.Skip("Offsets of the 64-bit layout.");
        Assert.Equal(80, Marshal.SizeOf<WindowsCredentialStore.Credential>());
        Assert.Equal(32, (int)Marshal.OffsetOf<WindowsCredentialStore.Credential>("BlobSize"));
        Assert.Equal(40, (int)Marshal.OffsetOf<WindowsCredentialStore.Credential>("Blob"));
        Assert.Equal(72, (int)Marshal.OffsetOf<WindowsCredentialStore.Credential>("UserName"));
    }
}
