using System.Runtime.InteropServices;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Secrets;

/// <summary>
/// The desktop keyring (GNOME Keyring, KWallet, KeePassXC) over the freedesktop Secret Service, through libsecret if the
/// system has it. In Flatpak, libsecret instead keeps an encrypted file in the app's own data, with its key from the
/// Secret portal, which needs no permission in the manifest.
/// </summary>
/// <remarks>
/// libsecret's calls can wait on another process, so each runs on its own thread with a time limit. Items are searched for
/// rather than looked up, because a lookup answers "nothing" both for no item and for a locked one. All signatures are
/// from the libsecret 0.21 and GLib headers.
/// </remarks>
internal sealed class LibSecretStore(string app) : ISecretStore
{
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(1);

    // Hold exactly one process-lifetime reference to each library and cache the function pointers
    // GLib needs as callbacks. Partial initialization frees all acquired references.
    private static readonly Lazy<NativeExports?> Native = new(LoadNative);

    private sealed record NativeExports(IntPtr[] Handles, IntPtr StringHash, IntPtr StringEqual, IntPtr ObjectUnref);

    private static NativeExports? LoadNative()
    {
        var handles = new List<IntPtr>(4);
        var success = false;
        try
        {
            foreach (var library in new[] { Secret, Gio, GObject, GLib })
            {
                if (!NativeLibrary.TryLoad(library, out var handle)) return null;
                handles.Add(handle);
            }
            var exports = new NativeExports([.. handles],
                NativeLibrary.GetExport(handles[3], "g_str_hash"),
                NativeLibrary.GetExport(handles[3], "g_str_equal"),
                NativeLibrary.GetExport(handles[2], "g_object_unref"));
            success = true;
            return exports;
        }
        catch (EntryPointNotFoundException) { return null; }
        finally
        {
            if (!success)
                foreach (var handle in handles.AsEnumerable().Reverse()) NativeLibrary.Free(handle);
        }
    }

    // In a sandbox libsecret picks its own backend, and the keyring service itself is out of reach.
    private static readonly bool Sandboxed = File.Exists("/.flatpak-info") || Environment.GetEnvironmentVariable("SNAP_NAME") is { Length: > 0 };

    private readonly object _gate = new();
    private Thread? _running;

    /// <inheritdoc/>
    public string Description => Sandboxed
        ? "an encrypted keyring that your desktop unlocks for this app"
        : "your desktop's keyring (Secret Service), protected by your login";

    /// <inheritdoc/>
    public bool IsEncrypted => true;

    /// <inheritdoc/>
    public SecretReadResult Read(string name, bool mayPrompt = false)
        => Read(name, mayPrompt, SecretDeadline.Start(mayPrompt));

    internal SecretReadResult Read(string name, bool mayPrompt, SecretDeadline deadline)
    {
        string? value = null;
        var outcome = Run("Secrets: read from the keyring", deadline, call =>
        {
            value = call.Find(app, name, mayPrompt);
            // Some keyrings (KeePassXC) list nothing while locked, so "nothing found" only counts when unlocked.
            if (value is null && call.Unlock(mayPrompt, missingIsLocked: false)) value = call.Find(app, name, mayPrompt);
        });
        return outcome != SecretOutcome.Ok ? SecretReadResult.Unavailable(outcome)
            : value is null ? SecretReadResult.Absent
            : SecretReadResult.Found(value);
    }

    /// <inheritdoc/>
    public SecretOutcome TryWrite(string name, string value, bool mayPrompt = false, bool allowUnencrypted = false)
        => TryWrite(name, value, mayPrompt, SecretDeadline.Start(mayPrompt));

    internal SecretOutcome TryWrite(string name, string value, bool mayPrompt, SecretDeadline deadline)
    {
        if (!SecretStores.CanStoreValue(value)) return SecretOutcome.Failed;
        return Run("Secrets: save to the keyring", deadline, call =>
        {
            call.Unlock(mayPrompt, missingIsLocked: true);
            call.Store(app, name, value);
        });
    }

    /// <inheritdoc/>
    public SecretOutcome TryDelete(string name, bool mayPrompt = false)
        => TryDelete(name, mayPrompt, SecretDeadline.Start(mayPrompt));

    internal SecretOutcome TryDelete(string name, bool mayPrompt, SecretDeadline deadline)
        => Run("Secrets: delete from the keyring", deadline, call =>
        {
            call.Unlock(mayPrompt, missingIsLocked: false);
            call.Clear(app, name);
        });

    private SecretOutcome Run(string area, SecretDeadline deadline, Action<Call> action)
    {
        SecretOutcome TimedOut()
        {
            Failures.Report(area, new TimeoutException("The keyring did not answer in time."));
            return SecretOutcome.Failed;
        }

        if (deadline.Remaining == TimeSpan.Zero) return TimedOut();
        if (Native.Value is null || !HasSessionBus()) return SecretOutcome.NotAvailable;
        if (!Monitor.TryEnter(_gate, deadline.Remaining)) return TimedOut();
        try
        {
            if (deadline.Remaining == TimeSpan.Zero) return TimedOut();
            if (_running is { IsAlive: true }) return SecretOutcome.Failed;   // an earlier call never came back; reported then

            var outcome = SecretOutcome.Failed;
            Exception? fault = null;
            var cancellable = g_cancellable_new();
            g_object_ref(cancellable);   // one for the thread, which can outlive this method
            _running = new Thread(() =>
            {
                try
                {
                    using var call = new Call(cancellable);
                    action(call);
                    outcome = SecretOutcome.Ok;
                }
                catch (KeyringException ex) { outcome = ex.Outcome; fault = ex; }
                catch (Exception ex) { fault = ex; }
                finally { g_object_unref(cancellable); }
            }) { IsBackground = true, Name = "Keyring" };
            _running.Start();

            // The time spent waiting on the fallback mutex and this gate is part of the same
            // deadline. Reserve cancellation grace within the remaining budget, not on top of it.
            var remaining = deadline.Remaining;
            var grace = remaining > CancelGrace ? CancelGrace : TimeSpan.Zero;
            var finished = _running.Join(remaining - grace);
            if (!finished)
            {
                g_cancellable_cancel(cancellable);   // also takes down an unlock prompt
                finished = _running.Join(deadline.Remaining);
            }
            g_object_unref(cancellable);

            // Not the thread's variables while it still runs: it could change them under us.
            var (result, problem) = finished
                ? (outcome, fault)
                : (SecretOutcome.Failed, new TimeoutException("The keyring did not answer in time."));
            if (result == SecretOutcome.Failed && problem is not null)
                Failures.Report(area, problem, problem is KeyringException ? FailureKind.Environmental : null);
            return result;
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>Without this check GLib would try to start a session bus itself, which can take long or leave a process behind.</summary>
    private static bool HasSessionBus()
        => Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 }
           || Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } run && File.Exists(Path.Combine(run, "bus"));

    /// <summary>A libsecret error. Holds its domain and code only: the text comes from another process.</summary>
    private sealed class KeyringException(SecretOutcome outcome, string message) : Exception(message)
    {
        public SecretOutcome Outcome { get; } = outcome;
    }

    /// <summary>The native calls of one operation, all on its thread, and what they allocated.</summary>
    private sealed class Call : IDisposable
    {
        private readonly IntPtr _cancellable;
        private readonly List<IntPtr> _strings = [];
        private readonly IntPtr _schema;

        public Call(IntPtr cancellable)
        {
            _cancellable = cancellable;
            var attributes = NewTable();
            g_hash_table_insert(attributes, Text("application"), AttributeString);
            g_hash_table_insert(attributes, Text("name"), AttributeString);
            _schema = secret_schema_newv(Text("io.github.signal_thread.Secret"), SchemaNone, attributes);
            g_hash_table_unref(attributes);
        }

        /// <summary>The secret, or null when no item was found. A locked item is an error, not "none".</summary>
        public string? Find(string app, string name, bool unlock)
        {
            var attributes = Attributes(app, name);
            var items = secret_password_searchv_sync(_schema, attributes, SearchAll | (unlock ? SearchUnlock : 0), _cancellable, out var error);
            g_hash_table_unref(attributes);
            Check(error);
            if (items == IntPtr.Zero) return null;
            try
            {
                var item = Marshal.ReadIntPtr(items);   // GList.data, its first field
                if (g_type_check_instance_is_a(item, secret_item_get_type()) != 0 && secret_item_get_locked(item) != 0) throw IsLocked();
                var secret = secret_retrievable_retrieve_secret_sync(item, _cancellable, out error);
                Check(error);
                if (secret == IntPtr.Zero) throw IsLocked();
                try
                {
                    return Marshal.PtrToStringUTF8(secret_value_get_text(secret))
                           ?? throw new KeyringException(SecretOutcome.Failed, "The keyring item is not text.");
                }
                finally { secret_value_unref(secret); }
            }
            finally { g_list_free_full(items, Native.Value!.ObjectUnref); }
        }

        /// <summary>
        /// Makes sure the default keyring is unlocked, asking the user only when allowed. Returns whether it had to be
        /// unlocked. Without a default keyring a write would ask the user to make one, so that can count as locked.
        /// </summary>
        public bool Unlock(bool mayPrompt, bool missingIsLocked)
        {
            if (Sandboxed) return false;
            var service = secret_service_get_sync(ServiceNone, _cancellable, out var error);
            Check(error);
            var collection = IntPtr.Zero;
            try
            {
                collection = secret_collection_for_alias_sync(service, Text("default"), CollectionNone, _cancellable, out error);
                Check(error);
                if (collection == IntPtr.Zero) return missingIsLocked && !mayPrompt ? throw IsLocked() : false;
                if (secret_collection_get_locked(collection) == 0) return false;
                if (!mayPrompt) throw IsLocked();
                var list = g_list_append(IntPtr.Zero, collection);
                var unlocked = secret_service_unlock_sync(service, list, _cancellable, IntPtr.Zero, out error);
                g_list_free(list);
                Check(error);
                return unlocked > 0 ? true : throw IsLocked();
            }
            finally
            {
                if (collection != IntPtr.Zero) g_object_unref(collection);
                g_object_unref(service);
            }
        }

        public void Store(string app, string name, string value)
        {
            var attributes = Attributes(app, name);
            var secret = Marshal.StringToCoTaskMemUTF8(value);
            var stored = secret_password_storev_sync(_schema, attributes, IntPtr.Zero, Text($"{app}: {name}"), secret, _cancellable, out var error);
            Marshal.ZeroFreeCoTaskMemUTF8(secret);
            g_hash_table_unref(attributes);
            Check(error);
            if (stored == 0) throw IsLocked();   // no error: the user closed the prompt
        }

        public void Clear(string app, string name)
        {
            var attributes = Attributes(app, name);
            secret_password_clearv_sync(_schema, attributes, _cancellable, out var error);
            g_hash_table_unref(attributes);
            Check(error);
            // It answers false both for "there was none" and for "could not", so look.
            if (Find(app, name, unlock: false) is not null) throw new KeyringException(SecretOutcome.Failed, "The keyring kept the item.");
        }

        public void Dispose()
        {
            secret_schema_unref(_schema);
            foreach (var text in _strings) Marshal.FreeCoTaskMem(text);
        }

        private static KeyringException IsLocked() => new(SecretOutcome.Locked, "The keyring is locked.");

        private static void Check(IntPtr error)
        {
            if (error == IntPtr.Zero) return;
            var domain = (uint)Marshal.ReadInt32(error);   // GError: GQuark domain; gint code; gchar *message
            var code = Marshal.ReadInt32(error, sizeof(uint));
            g_error_free(error);
            var outcome = domain == secret_error_get_quark() && code == SecretErrorIsLocked ? SecretOutcome.Locked
                : domain == g_dbus_error_quark() && code is DBusServiceUnknown or DBusNameHasNoOwner ? SecretOutcome.NotAvailable
                : SecretOutcome.Failed;
            throw new KeyringException(outcome, $"libsecret failed: {Marshal.PtrToStringUTF8(g_quark_to_string(domain))} {code}");
        }

        private IntPtr Attributes(string app, string name)
        {
            var table = NewTable();
            g_hash_table_insert(table, Text("application"), Text(app));
            g_hash_table_insert(table, Text("name"), Text(name));
            return table;
        }

        private static IntPtr NewTable() => g_hash_table_new(Native.Value!.StringHash, Native.Value!.StringEqual);

        /// <summary>UTF-8 text that lives until the operation ends. Never for a secret: it is not wiped.</summary>
        private IntPtr Text(string value)
        {
            var text = Marshal.StringToCoTaskMemUTF8(value);
            _strings.Add(text);
            return text;
        }

    }

    private const string Secret = "libsecret-1.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Gio = "libgio-2.0.so.0";

    private const int SchemaNone = 0;
    private const IntPtr AttributeString = 0;
    private const int ServiceNone = 0;
    private const int CollectionNone = 0;
    private const int SearchAll = 1 << 1;
    private const int SearchUnlock = 1 << 2;
    private const int SecretErrorIsLocked = 2;
    private const int DBusServiceUnknown = 2;
    private const int DBusNameHasNoOwner = 3;

    [DllImport(Secret)] private static extern IntPtr secret_schema_newv(IntPtr name, int flags, IntPtr attributeNamesAndTypes);
    [DllImport(Secret)] private static extern void secret_schema_unref(IntPtr schema);
    [DllImport(Secret)] private static extern IntPtr secret_password_searchv_sync(IntPtr schema, IntPtr attributes, int flags, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern int secret_password_storev_sync(IntPtr schema, IntPtr attributes, IntPtr collection, IntPtr label, IntPtr password, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern IntPtr secret_retrievable_retrieve_secret_sync(IntPtr self, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern IntPtr secret_value_get_text(IntPtr value);
    [DllImport(Secret)] private static extern void secret_value_unref(IntPtr value);
    [DllImport(Secret)] private static extern nuint secret_item_get_type();
    [DllImport(Secret)] private static extern int secret_item_get_locked(IntPtr item);
    [DllImport(Secret)] private static extern IntPtr secret_service_get_sync(int flags, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern IntPtr secret_collection_for_alias_sync(IntPtr service, IntPtr alias, int flags, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern int secret_collection_get_locked(IntPtr collection);
    [DllImport(Secret)] private static extern int secret_service_unlock_sync(IntPtr service, IntPtr objects, IntPtr cancellable, IntPtr unlocked, out IntPtr error);
    [DllImport(Secret)] private static extern uint secret_error_get_quark();
    [DllImport(Gio)] private static extern uint g_dbus_error_quark();
    [DllImport(Gio)] private static extern IntPtr g_cancellable_new();
    [DllImport(Gio)] private static extern void g_cancellable_cancel(IntPtr cancellable);
    [DllImport(GObject)] private static extern IntPtr g_object_ref(IntPtr instance);
    [DllImport(GObject)] private static extern void g_object_unref(IntPtr instance);
    [DllImport(GObject)] private static extern int g_type_check_instance_is_a(IntPtr instance, nuint type);
    [DllImport(GLib)] private static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
    [DllImport(GLib)] private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [DllImport(GLib)] private static extern void g_hash_table_unref(IntPtr table);
    [DllImport(GLib)] private static extern IntPtr g_list_append(IntPtr list, IntPtr data);
    [DllImport(GLib)] private static extern void g_list_free(IntPtr list);
    [DllImport(GLib)] private static extern void g_list_free_full(IntPtr list, IntPtr free);
    [DllImport(GLib)] private static extern void g_error_free(IntPtr error);
    [DllImport(GLib)] private static extern IntPtr g_quark_to_string(uint quark);
}
