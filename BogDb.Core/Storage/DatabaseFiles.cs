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
    [DllImport("libSystem.B.dylib", EntryPoint = "__fcntl", SetLastError = true)]
    private static extern int GetFilePath(SafeFileHandle fd, int command, [Out] byte[] path);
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
        if (!Relative(path, out var fd, out var name) || name == ".")
            return new FileStream(path, mode, access, share, bufferSize, options);
        const int create = 0x200, exclusive = 0x800, truncate = 0x400, closeOnExec = 0x1000000;
        const int sharedLock = 0x10, exclusiveLock = 0x20, nonBlocking = 0x4;
        const FileOptions supported = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.WriteThrough |
            FileOptions.SequentialScan | FileOptions.RandomAccess;
        if ((options & ~supported) != 0)
            throw new PlatformNotSupportedException($"Unsupported macOS file options: {options & ~supported}.");
        if ((share & ~(FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable)) != 0)
            throw new ArgumentOutOfRangeException(nameof(share));
        ArgumentOutOfRangeException.ThrowIfNegative(bufferSize);
        if (access is < FileAccess.Read or > FileAccess.ReadWrite ||
            (access == FileAccess.Read && mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate or FileMode.Append) ||
            (mode == FileMode.Append && access != FileAccess.Write))
            throw new ArgumentException("Invalid access for this file mode.", nameof(access));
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
        if (!share.HasFlag(FileShare.Inheritable)) flags |= closeOnExec;
        if (options.HasFlag(FileOptions.WriteThrough)) flags |= 0x80; // O_SYNC
        SafeFileHandle? parent = null;
        try
        {
            // Keep a usable relative name even if Darwin cannot reconstruct the absolute path.
            var parentName = Path.GetDirectoryName(name);
            int directory = OpenAt(fd, string.IsNullOrEmpty(parentName) ? "." : parentName,
                closeOnExec | 0x100000, 0); // O_DIRECTORY
            if (directory < 0 && Marshal.GetLastPInvokeError() is 2 or 20)
                throw new DirectoryNotFoundException($"Cannot find the parent directory of '{path}'.");
            if (directory < 0) throw Error(path);
            parent = new SafeFileHandle(directory, ownsHandle: true);
            fd = directory;
            name = Path.GetFileName(name);
            int opened = OpenAt(fd, name, flags | nonBlocking | ((int)access - 1), 0x1b6); // 0666, filtered by umask
            if (opened < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is 2 or 20) // ENOENT or ENOTDIR
                {
                    if (error == 20)
                        throw new DirectoryNotFoundException($"Cannot find the parent directory of '{path}'.");
                    throw new FileNotFoundException($"Cannot find database file '{path}'.", path);
                }
                throw Error(path);
            }
            using var handle = new SafeFileHandle(opened, ownsHandle: true);
            // /dev/fd duplicates the pinned file. The path-based constructor configures
            // the managed I/O strategy and enforces the original append boundary.
            string descriptorPath = $"/dev/fd/{opened}";
            var streamMode = mode == FileMode.Append ? FileMode.Append : FileMode.Open;
            var streamOptions = options & (FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.SequentialScan);
            // Reopening /dev/fd/N duplicates the open file description, including its flock.
            // Publish a filesystem pathname so callers get an independent open.
            string? resolved = ResolveFileName(handle);
            string filePath = resolved ?? $"/dev/fd/{directory}/{name}";
            bool deleteOnClose = options.HasFlag(FileOptions.DeleteOnClose);
            if (resolved != null && !deleteOnClose)
            {
                parent.Dispose();
                parent = null;
            }
            return new DescriptorFileStream(descriptorPath, filePath, streamMode, access, share, bufferSize, streamOptions, parent, deleteOnClose, name);
        }
        catch
        {
            parent?.Dispose();
            throw;
        }
    }

    private static string? ResolveFileName(SafeFileHandle file)
    {
        var buffer = new byte[1024]; // Darwin MAXPATHLEN
        return GetFilePath(file, 50, buffer) < 0 ? null : // F_GETPATH
            System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
    }

    private sealed class DescriptorFileStream : FileStream
    {
        private readonly SafeFileHandle _file;
        private SafeFileHandle? _directory;
        private readonly string _name;
        private readonly bool _deleteOnClose;
        private string _filePath;

        internal DescriptorFileStream(string path, string filePath, FileMode mode, FileAccess access, FileShare share, int bufferSize,
            FileOptions options, SafeFileHandle? directory, bool deleteOnClose, string name) : base(path, mode, access, share, bufferSize, options)
        {
            _file = SafeFileHandle;
            _filePath = filePath;
            _directory = directory;
            _deleteOnClose = deleteOnClose;
            _name = name;
        }

        public override string Name
        {
            get
            {
                // Resolve again while open so a renamed directory or file still names the pinned object.
                try
                {
                    if (!_file.IsClosed && ResolveFileName(_file) is { } current) _filePath = current;
                }
                catch (ObjectDisposedException) { } // Dispose may race the SafeHandle call.
                return _filePath;
            }
        }

        protected override void Dispose(bool disposing)
        {
            var parent = Interlocked.Exchange(ref _directory, null);
            try
            {
                if (_deleteOnClose && parent != null && !_file.IsClosed)
                {
                    int fd = parent.DangerousGetHandle().ToInt32();
                    using var current = new SafeFileHandle(OpenAt(fd, _name, 0x8000 | 0x1000000, 0), true); // O_EVTONLY | O_CLOEXEC
                    if (!current.IsInvalid && DatabaseLockManager.SameFile(_file, current))
                        UnlinkAt(fd, _name, 0);
                }
            }
            finally
            {
                parent?.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    public static bool Exists(string path) => Relative(path, out var fd, out var name) && name != "."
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
