using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BogDb.Core.Storage;

/// <summary>File operations beneath an open database's StoragePath. On macOS filesystems
/// without volfs lookup, the /dev/fd root identifies the retained directory descriptor.</summary>
public static class DatabaseFiles
{
    private static bool Relative(string path, out int fd, out string name)
    {
        fd = -1;
        name = "";
        const string prefix = "/dev/fd/";
        if (!OperatingSystem.IsMacOS() || !path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int end = path.IndexOf('/', prefix.Length);
        if (!int.TryParse(path.AsSpan(prefix.Length, (end < 0 ? path.Length : end) - prefix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out fd)) return false;
        name = end < 0 ? "." : path[(end + 1)..];
        return true;
    }

    // Darwin's fixed-signature syscall entry avoids passing a variadic mode_t across
    // the arm64 ABI. openat(2) interprets mode only when O_CREAT is present.
    [DllImport("libSystem.B.dylib", EntryPoint = "__openat", SetLastError = true)]
    private static extern int OpenAt(int fd, string path, int flags, int mode);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(int fd, string path, int mode);
    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int RenameAt(int from, string source, int to, string destination);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int fd, string path, int flags);
    [DllImport("libc", EntryPoint = "faccessat", SetLastError = true)]
    private static extern int AccessAt(int fd, string path, int mode, int flags);

    private static IOException Error(string path) =>
        new($"Cannot access database file '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));

    public static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share,
        int bufferSize = 4096, FileOptions options = FileOptions.None)
    {
        if (!Relative(path, out var fd, out var name))
            return new FileStream(path, mode, access, share, bufferSize, options);
        const int create = 0x200, exclusive = 0x800, truncate = 0x400, closeOnExec = 0x1000000;
        const int sharedLock = 0x10, exclusiveLock = 0x20, nonBlocking = 0x4;
        var flags = mode switch
        {
            FileMode.Open => 0,
            FileMode.Append => create | 8,
            FileMode.Create => create | truncate,
            FileMode.CreateNew => create | exclusive,
            FileMode.OpenOrCreate => create,
            FileMode.Truncate => truncate,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        // Darwin supports atomic flock acquisition during open. Match the sharing
        // convention used by .NET's Unix FileStream.
        flags |= share == FileShare.None ? exclusiveLock : sharedLock;
        int opened = OpenAt(fd, name, flags | closeOnExec | nonBlocking | ((int)access - 1), 0x1b6); // 0666, filtered by umask
        if (opened < 0) throw Error(path);
        var handle = new SafeFileHandle((IntPtr)opened, ownsHandle: true);
        try { return new FileStream(handle, access, bufferSize); }
        catch { handle.Dispose(); throw; }
    }

    public static bool Exists(string path) => Relative(path, out var fd, out var name)
        ? AccessAt(fd, name, 0, 0) == 0 && AccessAt(fd, name + "/.", 0, 0) != 0 : File.Exists(path);

    internal static long Length(string path)
    {
        if (!Relative(path, out _, out _)) return new FileInfo(path).Length;
        using var file = Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return file.Length;
    }

    public static void CreateDirectory(string path)
    {
        if (!Relative(path, out var fd, out var name)) { Directory.CreateDirectory(path); return; }
        if (name == ".") return;
        CreateDirectory(Path.GetDirectoryName(path)!);
        if (MkdirAt(fd, name, 0x1ff) != 0 &&
            (Marshal.GetLastPInvokeError() != 17 || AccessAt(fd, name + "/.", 0, 0) != 0))
            throw Error(path);
    }

    public static void Replace(string source, string destination)
    {
        if (!Relative(source, out var from, out var name)) { File.Move(source, destination, true); return; }
        if (!Relative(destination, out var to, out var target) || RenameAt(from, name, to, target) != 0)
            throw Error(destination);
    }

    public static void Delete(string path)
    {
        if (!Relative(path, out var fd, out var name)) { File.Delete(path); return; }
        if (UnlinkAt(fd, name, 0) != 0 && Marshal.GetLastPInvokeError() != 2) throw Error(path);
    }

    public static void WriteAllText(string path, string contents)
    {
        using var stream = Open(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream);
        writer.Write(contents);
    }

    public static string ReadAllText(string path)
    {
        using var stream = Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
