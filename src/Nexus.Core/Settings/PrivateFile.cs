namespace Nexus.Core.Settings;

/// <summary>
/// Files only the user may read. On Unix that is the file mode (the default umask would let other accounts read them);
/// on Windows the per-user folder's ACL already does it, so nothing is set there.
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
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerFile;
        return new FileStream(path, options);
    }

    /// <summary>Creates a folder owner-only; one that exists keeps its mode, since it may be shared.</summary>
    public static void CreateDirectory(string dir)
    {
        if (Directory.Exists(dir)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, OwnerDirectory);
    }
}
