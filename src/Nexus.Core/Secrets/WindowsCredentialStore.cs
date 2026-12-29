using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Nexus.Core.Telemetry;

namespace Nexus.Core.Secrets;

/// <summary>
/// Windows Credential Manager, as generic credentials named <c>App/name</c>. Chosen over DPAPI because Windows then keeps
/// the data: there is no encrypted file for us to write, back up or leave behind, a delete is a real delete, and the user
/// can see and remove the entries in Control Panel. Kept on this computer only, never roamed.
/// </summary>
internal sealed class WindowsCredentialStore(string app) : ISecretStore
{
    private const uint TypeGeneric = 1;
    private const uint PersistLocalMachine = 2;
    private const int MaxBlobBytes = 5 * 512;
    private const int ErrorNotFound = 1168;
    private const int ErrorNoSuchLogonSession = 1312;   // no credential set here: a service, or stored credentials disabled by policy

    /// <inheritdoc/>
    public string Description => "Windows Credential Manager, protected by your Windows sign-in";

    /// <inheritdoc/>
    public bool IsEncrypted => true;

    /// <inheritdoc/>
    public SecretReadResult Read(string name, bool mayPrompt = false)
    {
        if (!CredRead(Target(name), TypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorNotFound ? SecretReadResult.Absent : SecretReadResult.Unavailable(Failure("Secrets: read from Windows", error));
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            var blob = new byte[credential.BlobSize];
            if (blob.Length > 0) Marshal.Copy(credential.Blob, blob, 0, blob.Length);
            var value = Encoding.UTF8.GetString(blob);
            Array.Clear(blob);
            return value.Length > 0 ? SecretReadResult.Found(value) : SecretReadResult.Absent;
        }
        finally { CredFree(handle); }
    }

    /// <inheritdoc/>
    public SecretOutcome TryWrite(string name, string value, bool mayPrompt = false, bool allowUnencrypted = false)
    {
        if (!SecretStores.CanStoreValue(value)) return SecretOutcome.Failed;
        var blob = Encoding.UTF8.GetBytes(value);
        if (blob.Length > MaxBlobBytes)
        {
            Array.Clear(blob);
            Failures.Report("Secrets: save to Windows", new InvalidDataException($"The secret is longer than {MaxBlobBytes} bytes."));
            return SecretOutcome.Failed;
        }

        var target = Marshal.StringToCoTaskMemUni(Target(name));
        var user = Marshal.StringToCoTaskMemUni(Environment.UserName);   // ignored for generic credentials; shown in Control Panel
        var pinned = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = TypeGeneric,
                TargetName = target,
                UserName = user,
                Blob = pinned.AddrOfPinnedObject(),
                BlobSize = (uint)blob.Length,
                Persist = PersistLocalMachine,
            };
            return CredWrite(in credential, 0) ? SecretOutcome.Ok : Failure("Secrets: save to Windows", Marshal.GetLastPInvokeError());
        }
        finally
        {
            Array.Clear(blob);
            pinned.Free();
            Marshal.FreeCoTaskMem(target);
            Marshal.FreeCoTaskMem(user);
        }
    }

    /// <inheritdoc/>
    public SecretOutcome TryDelete(string name, bool mayPrompt = false)
    {
        if (CredDelete(Target(name), TypeGeneric, 0)) return SecretOutcome.Ok;
        var error = Marshal.GetLastPInvokeError();
        return error == ErrorNotFound ? SecretOutcome.Ok : Failure("Secrets: delete from Windows", error);
    }

    private string Target(string name) => $"{app}/{name}";

    private static SecretOutcome Failure(string area, int error)
    {
        if (error == ErrorNoSuchLogonSession) return SecretOutcome.NotAvailable;
        Failures.Report(area, new Win32Exception(error));
        return SecretOutcome.Failed;
    }

    /// <summary><c>CREDENTIALW</c> of wincred.h.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(in Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
