using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Nexus.Core.Settings;

/// <summary>
/// Files only the user may read. On Unix use an owner-only mode; on Windows set an explicit protected DACL
/// when creating the file, even if the caller chose a shared or broadly accessible parent directory.
/// </summary>
internal static class PrivateFile
{
    /// <summary>What <see cref="Replace"/> appends for the file it writes before the swap.</summary>
    public const string TempSuffix = ".tmp";

    /// <summary>Read and write for the owner, nothing for anyone else.</summary>
    public const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerDirectory = OwnerFile | UnixFileMode.UserExecute;

    /// <summary>
    /// Writes <paramref name="path"/> in full or not at all, with no backup. A failure is thrown and leaves neither a
    /// changed file nor the temporary one.
    /// </summary>
    public static void Replace(string path, Action<Stream> write)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) CreateDirectory(dir);
        var tmp = path + TempSuffix;
        try
        {
            using (var stream = CreateNew(tmp))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the original failure is the one to report */ }
            throw;
        }
    }

    /// <summary>Creates <paramref name="path"/> owner-only, replacing one left by a crash.</summary>
    public static FileStream CreateNew(string path)
    {
        File.Delete(path);   // CreateNew, so the mode is ours and not that of a file already there
        if (OperatingSystem.IsWindows()) return CreateWindowsPrivateFile(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = OwnerFile,
        });
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsPrivateFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("The current Windows user could not be identified.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        // Set the DACL as part of creation, not after any credential bytes become visible.
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
            FileShare.None, 4096, FileOptions.None, security);
    }

    /// <summary>Verify an existing Windows fallback file before trusting it or describing it as private.</summary>
    [SupportedOSPlatform("windows")]
    public static bool HasWindowsPrivateAcl(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("The current Windows user could not be identified.");
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        return security.AreAccessRulesProtected && user.Equals(security.GetOwner(typeof(SecurityIdentifier)))
            && security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType != AccessControlType.Allow || user.Equals(rule.IdentityReference));
    }

    /// <summary>Verify that an existing Unix file has no group or other permissions before reading it.</summary>
    public static bool HasUnixPrivateMode(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        const UnixFileMode otherAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & otherAccess) == 0;
    }

    /// <summary>Creates a folder owner-only; one that exists keeps its mode, since it may be shared.</summary>
    public static void CreateDirectory(string dir)
    {
        if (Directory.Exists(dir)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, OwnerDirectory);
    }
}
