using System.Security.AccessControl;
using System.Security.Principal;
using Nexus.Core.Settings;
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
        var store = Store(withOs: false);
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, "replacement"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public void Unix_existing_fallback_with_group_or_other_read_access_is_unavailable()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes.");
            return;
        }
        Assert.Equal(SecretOutcome.Ok, Store(withOs: false).TryWrite(Name, Value));
        File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        var before = File.ReadAllBytes(FilePath);
        var store = Store();
        Assert.False(store.IsEncrypted);
        Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
        Assert.Equal(SecretOutcome.Failed, store.TryWrite(Name, "replacement"));
        Assert.Equal(SecretOutcome.Failed, store.TryDelete(Name));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void Windows_fallback_uses_an_owner_only_DACL_even_in_a_shared_directory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACLs.");
            return;
        }
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var directoryAcl = folder.GetAccessControl();
        directoryAcl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(directoryAcl);

        var store = Store(withOs: false);
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.True(PrivateFile.HasWindowsPrivateAcl(FilePath));
        Assert.Equal(Value, store.Read(Name).Value);
        Assert.Contains("user-only Windows ACL", store.Description);
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, "replacement"));
        Assert.True(PrivateFile.HasWindowsPrivateAcl(FilePath));
        Assert.Equal("replacement", store.Read(Name).Value);
    }

    [Fact]
    public void Windows_existing_fallback_with_public_ACL_is_unavailable_not_silently_replaced()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACLs.");
            return;
        }
        Assert.Equal(SecretOutcome.Ok, Store(withOs: false).TryWrite(Name, Value));
        var file = new FileInfo(FilePath);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(acl);
        var original = File.ReadAllBytes(FilePath);

        var store = Store();
        Assert.False(store.IsEncrypted);
        Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
        Assert.Equal(SecretOutcome.Failed, store.TryWrite(Name, "replacement"));
        Assert.Equal(SecretOutcome.Failed, store.TryDelete(Name));
        Assert.Equal(original, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void Embedded_NUL_does_not_reach_the_store_or_replace_a_valid_value()
    {
        var store = Store();
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.Equal(SecretOutcome.Failed, store.TryWrite(Name, "made-up\0truncated"));
        Assert.Equal(Value, store.Read(Name).Value);
        Assert.Equal(1, _os.Writes);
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
        Assert.DoesNotContain(Name, File.ReadAllText(FilePath));   // only that there was a store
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
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value, allowUnencrypted: true));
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
        Store().TryWrite(Name, Value, allowUnencrypted: true);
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
    public void A_damaged_file_is_unavailable_and_never_destroyed_by_a_single_key_operation()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        Assert.Equal(SecretOutcome.Ok, Store(withOs: false).TryWrite(Name, Value));
        var damaged = System.Text.Json.JsonSerializer.Serialize(new
        {
            Secrets = new Dictionary<string, string> { [Name] = Value, ["other"] = "made-up-value-2" },
        })[..^2];
        File.WriteAllText(FilePath, damaged);
        _os.Values[Name] = "older-protected-value";
        var reported = new List<string>();
        void Collect(Failure failure) { lock (reported) reported.Add(Failures.Describe(failure.Exception)); }
        Failures.Reported += Collect;
        try
        {
            var store = Store();
            Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
            Assert.False(store.IsEncrypted);
            Assert.Contains("could not be verified", store.Description);
            Assert.Equal(SecretOutcome.Failed, store.TryDelete("unrelated"));
            Assert.Equal(SecretOutcome.Failed, store.TryWrite(Name, "replacement"));
            Assert.Equal(SecretOutcome.Failed, store.TryDelete(Name));
        }
        finally { Failures.Reported -= Collect; }

        Assert.Equal(damaged, File.ReadAllText(FilePath));
        Assert.Equal("older-protected-value", _os.Values[Name]);
        Assert.Equal(["secrets.json"], Files);
        lock (reported)
        {
            Assert.DoesNotContain(reported, text => text.Contains(Value));
            Assert.DoesNotContain(reported, text => text.Contains("made-up-value-2"));
        }
    }

    [Fact]
    public void An_unreadable_fallback_file_never_reports_encrypted()
    {
        Store(withOs: false).TryWrite(Name, Value);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var store = Store();
            Assert.False(store.IsEncrypted);
            Assert.Contains("could not be verified", store.Description);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_no_op_delete_cleans_plaintext_left_by_an_interrupted_write(bool hasOtherSecret)
    {
        var store = Store(withOs: false);
        if (hasOtherSecret) Assert.Equal(SecretOutcome.Ok, store.TryWrite("other", "other-kept-value"));
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath + ".tmp", Value);
        Assert.Equal(SecretOutcome.Ok, store.TryDelete(Name));
        Assert.False(File.Exists(FilePath + ".tmp"));
        if (hasOtherSecret)
            Assert.Equal("other-kept-value", store.Read("other").Value);
        else Assert.Empty(Files);
    }

    [Fact]
    public void The_first_read_cleans_an_interrupted_write_without_using_its_value()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath + ".tmp", Value);
        var store = Store(withOs: false);
        Assert.Equal(SecretReadStatus.Absent, store.Read(Name).Status);
        Assert.Empty(Files);
    }

    [Fact]
    public void A_cleanup_failure_never_reports_success_or_encryption()
    {
        Directory.CreateDirectory(FilePath + ".tmp");
        var store = Store();
        Assert.Equal(SecretOutcome.Failed, store.TryDelete(Name));
        Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
        Assert.False(store.IsEncrypted);
        Assert.Contains("could not be verified", store.Description);
        Assert.True(Directory.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public async Task Two_instances_serialize_operations_on_the_same_document()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var secondStarted = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        _os.OnWrite = name =>
        {
            if (name == Name)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10), cancellation)) return SecretOutcome.Failed;
            }
            return SecretOutcome.Ok;
        };
        var first = Task.Run(() => Store().TryWrite(Name, Value), cancellation);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), cancellation));
            var second = Task.Run(() =>
            {
                secondStarted.Set();
                return Store().TryWrite("other", "second-value");
            }, cancellation);
            Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(5), cancellation));
            release.Set();
            Assert.Equal(SecretOutcome.Ok, await first);
            Assert.Equal(SecretOutcome.Ok, await second);
            Assert.Equal(Value, Store().Read(Name).Value);
            Assert.Equal("second-value", Store().Read("other").Value);
        }
        finally { release.Set(); await first; }
    }

    [Fact]
    public async Task Quiet_read_times_out_while_another_instance_is_prompting()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        _os.OnWrite = _ =>
        {
            entered.Set();
            return release.Wait(TimeSpan.FromSeconds(20), cancellation) ? SecretOutcome.Ok : SecretOutcome.Failed;
        };
        var first = Task.Run(() => Store().TryWrite(Name, Value, mayPrompt: true), cancellation);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), cancellation));
            var read = await Task.Run(() =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = Store().Read(Name, mayPrompt: false);
                return (Result: result, Elapsed: watch.Elapsed);
            }, cancellation);
            Assert.Equal(SecretReadStatus.Unavailable, read.Result.Status);
            Assert.Equal(SecretOutcome.Failed, read.Result.Outcome);
            Assert.True(read.Elapsed < TimeSpan.FromSeconds(9));
        }
        finally { release.Set(); await first; }
    }

    [Fact]
    public void A_store_that_worked_before_and_is_gone_is_not_silently_replaced_by_the_file()
    {
        Store().TryWrite(Name, "made-up-old");
        var before = File.ReadAllBytes(FilePath);
        _os.State = SecretOutcome.NotAvailable;
        var store = Store();

        Assert.Equal(SecretOutcome.WouldBeUnencrypted, store.TryWrite(Name, Value));
        Assert.Equal(SecretOutcome.WouldBeUnencrypted, store.TryWrite("other", Value));

        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
        Assert.Equal(SecretReadStatus.Absent, store.Read("other").Status);
        Assert.False(store.IsEncrypted);
        Assert.Contains("the fake store", store.Description);
        Assert.Contains("not available", store.Description);
        Assert.DoesNotContain("unencrypted", store.Description);
    }

    [Fact]
    public void Deleting_the_last_secret_does_not_forget_that_the_store_worked()
    {
        Store().TryWrite(Name, "made-up-old");
        Assert.Equal(SecretOutcome.Ok, Store().TryDelete(Name));
        Assert.DoesNotContain(Name, File.ReadAllText(FilePath));
        _os.State = SecretOutcome.NotAvailable;
        var store = Store();

        Assert.Equal(SecretReadStatus.Absent, store.Read(Name).Status);
        Assert.Contains("not available", store.Description);
        Assert.Equal(SecretOutcome.WouldBeUnencrypted, store.TryWrite(Name, Value));
        Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value, allowUnencrypted: true));

        _os.State = SecretOutcome.Ok;
        Assert.Equal(SecretOutcome.Ok, Store().TryWrite(Name, "made-up-new"));
        Assert.Equal("made-up-new", Store().Read(Name).Value);
    }

    [Fact]
    public void An_unencrypted_file_is_allowed_for_one_secret_at_a_time_and_covers_its_later_values()
    {
        Store().TryWrite("in-store", "made-up-old");
        _os.State = SecretOutcome.NotAvailable;
        var store = Store();

        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value, allowUnencrypted: true));
        Assert.Contains("unencrypted", store.Description);
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, "made-up-value-2"));
        Assert.Equal(SecretOutcome.WouldBeUnencrypted, store.TryWrite("other", Value));

        Assert.Equal("made-up-value-2", store.Read(Name).Value);
        Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_computer_that_never_had_a_credential_store_uses_the_file_and_says_so()
    {
        _os.State = SecretOutcome.NotAvailable;
        var store = Store();

        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, Value));
        Assert.Equal(SecretOutcome.Ok, store.TryWrite("other", Value));

        Assert.False(store.IsEncrypted);
        Assert.Contains("unencrypted", store.Description);
    }

    [Theory]
    [InlineData(SecretOutcome.Locked)]
    [InlineData(SecretOutcome.Failed)]
    public void Allowing_an_unencrypted_file_does_not_bypass_a_store_that_is_there(SecretOutcome state)
    {
        _os.State = state;
        Assert.Equal(state, Store().TryWrite(Name, Value, allowUnencrypted: true));
        if (File.Exists(FilePath)) Assert.DoesNotContain(Value, File.ReadAllText(FilePath));
    }

    [Fact]
    public void Only_an_explicit_reset_removes_a_damaged_file_and_the_store_works_again()
    {
        Assert.Equal(SecretOutcome.Ok, Store().TryWrite("in-store", "made-up-old"));
        File.WriteAllText(FilePath, $$"""{"Secrets":{"{{Name}}":"{{Value}}",""");
        File.WriteAllText(FilePath + ".tmp", Value);
        ISecretStore store = Store();
        Assert.Equal(SecretOutcome.Failed, store.TryWrite(Name, "replacement"));

        Assert.Equal(SecretOutcome.Ok, store.ResetDamagedFile());

        Assert.Empty(Files);
        Assert.Equal("made-up-old", store.Read("in-store").Value);
        Assert.Equal(SecretOutcome.Ok, store.TryWrite(Name, "replacement"));
        Assert.Equal("replacement", store.Read(Name).Value);
    }

    [Fact]
    public void A_reset_leaves_a_file_that_is_healthy_or_only_in_use_alone()
    {
        ISecretStore store = Store(withOs: false);
        Assert.Equal(SecretOutcome.Ok, store.ResetDamagedFile());
        store.TryWrite(Name, Value);
        Assert.Equal(SecretOutcome.Ok, store.ResetDamagedFile());

        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(SecretOutcome.Failed, store.ResetDamagedFile());

        Assert.Equal(Value, store.Read(Name).Value);
    }

    [Fact]
    public void A_folder_that_cannot_be_searched_is_unavailable_not_absent()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Unix folder permissions, which do not hold back root.");
            return;
        }
        Store(withOs: false).TryWrite(Name, Value);
        var folder = Path.GetDirectoryName(FilePath)!;
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead);
        try
        {
            var store = Store(withOs: false);
            Assert.False(File.Exists(FilePath));   // what hides the file
            Assert.Equal(SecretReadStatus.Unavailable, store.Read(Name).Status);
            Assert.Equal(SecretOutcome.Failed, store.TryDelete(Name));
            Assert.Contains("could not be verified", store.Description);
        }
        finally { File.SetUnixFileMode(folder, mode); }
        Assert.Equal(Value, Store(withOs: false).Read(Name).Value);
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
