using Nexus.Core.Secrets;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Tests.Secrets;

public sealed class FallbackSecretStoreTests : IDisposable
{
    private const string Name = "api-token";
    private const string Value = "made-up-value-1";

    private readonly string _root = Directory.CreateTempSubdirectory("nexus-secrets-").FullName;
    private readonly FakeSecretStore _os = new();

    private string FilePath => Path.Combine(_root, "app", "secrets.json");

    private FallbackSecretStore Store(bool withOs = true) => new(withOs ? _os : null, FilePath);

    /// <summary>The names in the app's folder, to show that nothing is left beside the file.</summary>
    private string[] Files => Directory.Exists(Path.GetDirectoryName(FilePath)!)
        ? [.. Directory.GetFileSystemEntries(Path.GetDirectoryName(FilePath)!).Select(f => Path.GetFileName(f)!).Order()]
        : [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Without_a_credential_store_secrets_go_to_the_file_and_survive_a_restart()
    {
        Assert.Equal(SecretReadStatus.Absent, Store(withOs: false).Read(Name).Status);
        Assert.Equal(SecretOutcome.Ok, Store(withOs: false).TryWrite(Name, Value));

        Assert.Equal(Value, Store(withOs: false).Read(Name).Value);
        Assert.Equal(["secrets.json"], Files);
    }

    [Fact]
    public void The_file_says_it_is_not_encrypted_and_where_it_is()
    {
        var store = Store(withOs: false);

        Assert.False(store.IsEncrypted);
        Assert.Contains("unencrypted", store.Description);
        Assert.Contains(FilePath, store.Description);
    }

    [Fact]
    public void The_file_is_only_for_its_owner()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes.");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{}");
        File.SetUnixFileMode(FilePath, (UnixFileMode)0b110_100_100);

        Store(withOs: false).TryWrite(Name, Value);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public void Replacing_and_deleting_leave_no_copy_of_the_old_value()
    {
        var store = Store(withOs: false);
        store.TryWrite(Name, Value);
        store.TryWrite("other", "made-up-value-2");
        store.TryWrite(Name, "made-up-value-3");

        Assert.Equal(["secrets.json"], Files);
        Assert.DoesNotContain(Value, File.ReadAllText(FilePath));

        Assert.Equal(SecretOutcome.Ok, store.TryDelete(Name));
        Assert.DoesNotContain("made-up-value-3", File.ReadAllText(FilePath));
        Assert.Equal(SecretOutcome.Ok, store.TryDelete("other"));
        Assert.Empty(Files);
        Assert.Equal(SecretOutcome.Ok, store.TryDelete("other"));
    }

    [Fact]
    public void A_credential_store_that_works_gets_the_secret_and_the_file_only_the_name()
    {
        var store = Store();

        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));

        Assert.Equal(Value, _os.Values[Name]);
        Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
        Assert.Equal(Value, store.Read(Name).Value);
        Assert.True(store.IsEncrypted);
        Assert.Equal("the fake store", store.Description);

        Assert.Equal(SecretOutcome.Ok, store.TryDelete(Name));
        Assert.Empty(_os.Values);
        Assert.Empty(Files);
    }

    [Theory]
    [InlineData(SecretOutcome.Locked)]
    [InlineData(SecretOutcome.Failed)]
    public void A_locked_or_failing_store_is_unavailable_and_never_downgrades_to_the_file(SecretOutcome state)
    {
        _os.State = state;
        var store = Store();

        Assert.Equal(state, store.TryWrite(Name, Value));

        var read = store.Read(Name);
        Assert.Equal(SecretReadStatus.Unavailable, read.Status);
        Assert.Equal(state, read.Outcome);
        Assert.Null(read.Value);
        Assert.True(store.IsEncrypted);
        if (File.Exists(FilePath)) Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_store_that_is_away_is_unavailable_for_what_it_holds_and_absent_for_what_it_never_got()
    {
        Store().TryWrite(Name, Value);
        _os.State = SecretOutcome.NotAvailable;
        var later = Store();

        Assert.Equal(SecretReadStatus.Unavailable, later.Read(Name).Status);
        Assert.Equal(SecretReadStatus.Absent, later.Read("never-saved").Status);
        Assert.Equal(SecretOutcome.NotAvailable, later.TryDelete(Name));
        Assert.Equal(SecretReadStatus.Unavailable, later.Read(Name).Status);
    }

    [Fact]
    public void A_value_saved_while_the_store_was_away_wins_until_it_is_saved_there()
    {
        Store().TryWrite(Name, "made-up-old");
        _os.State = SecretOutcome.NotAvailable;
        var store = Store();
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.False(store.IsEncrypted);

        _os.State = SecretOutcome.Ok;
        store = Store();
        Assert.Equal(Value, store.Read(Name).Value);
        Assert.Contains("unencrypted", store.Description);

        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.Equal(Value, _os.Values[Name]);
        Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
        Assert.True(store.IsEncrypted);
    }

    [Fact]
    public void A_delete_the_store_refuses_does_not_bring_an_older_value_back()
    {
        Store().TryWrite(Name, "made-up-old");
        _os.State = SecretOutcome.NotAvailable;
        Store().TryWrite(Name, Value);
        _os.State = SecretOutcome.Locked;

        Assert.Equal(SecretOutcome.Locked, Store().TryDelete(Name));

        _os.State = SecretOutcome.Ok;
        Assert.Equal(Value, Store().Read(Name).Value);
        Assert.Equal(SecretOutcome.Ok, Store().TryDelete(Name));
        Assert.Equal(SecretReadStatus.Absent, Store().Read(Name).Status);
    }

    [Fact]
    public void A_file_that_cannot_be_opened_is_unavailable_and_left_alone()
    {
        Store(withOs: false).TryWrite(Name, Value);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(SecretReadStatus.Unavailable, Store(withOs: false).Read(Name).Status);
            Assert.Equal(SecretOutcome.Failed, Store(withOs: false).TryWrite("other", "made-up-value-2"));
            Assert.Equal(SecretOutcome.Failed, Store(withOs: false).TryDelete(Name));
        }
        Assert.Equal(Value, Store(withOs: false).Read(Name).Value);
    }

    [Fact]
    public void A_failed_write_says_so_and_leaves_nothing()
    {
        File.WriteAllText(Path.Combine(_root, "app"), "a file where the folder should be");

        Assert.Equal(SecretOutcome.Failed, Store(withOs: false).TryWrite(Name, Value));

        Assert.Equal(["app"], Directory.GetFileSystemEntries(_root).Select(f => Path.GetFileName(f)!));
    }

    [Fact]
    public void A_damaged_file_is_unavailable_is_reported_without_its_text_and_is_replaced_without_a_copy()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, $$"""{"Secrets":{"{{Name}}":"{{Value}}" {{Value}}""");
        var reported = new List<string>();
        void Collect(Failure failure) { lock (reported) reported.Add(Failures.Describe(failure.Exception)); }
        Failures.Reported += Collect;
        try
        {
            Assert.Equal(SecretReadStatus.Unavailable, Store(withOs: false).Read(Name).Status);
            Assert.Equal(SecretOutcome.Ok, Store(withOs: false).TryDelete(Name));
        }
        finally { Failures.Reported -= Collect; }

        Assert.Empty(Files);
        lock (reported) Assert.DoesNotContain(reported, text => text.Contains(Value));
    }

    [Fact]
    public void Neither_results_nor_argument_errors_repeat_the_secret()
    {
        Assert.Equal("Found", SecretReadResult.Found(Value).ToString());
        Assert.Equal("Unavailable (Locked)", SecretReadResult.Unavailable(SecretOutcome.Locked).ToString());

        // Name and value swapped by mistake.
        var error = Assert.Throws<ArgumentException>(() => Store().TryWrite("made up value", Name));
        Assert.DoesNotContain("made up value", error.ToString());
    }
}
