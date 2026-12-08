using System.ComponentModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BogDb.Core.Storage;

/// <summary>File operations beneath an open database's StoragePath. On macOS filesystems
/// without volfs lookup, the /dev/fd root identifies the retained directory descriptor.</summary>
public static class DatabaseFiles
{
    // Darwin can duplicate a bare /dev/fd/N through System.IO. For BogDB reopens
    // retain the directory too, so each caller acquires its own description and flock.
    private static readonly ConcurrentDictionary<int, WeakReference<DescriptorFileStream>> PublishedHandles = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeList
    {
        public ushort Count, Reserved;
        public uint Common, Volume, Directory, File, Fork;
    }

    [DllImport("libc", EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetAttributes(SafeFileHandle file, ref AttributeList attributes, [Out] byte[] result, nuint size, uint options);

    private static string GetLeafName(SafeFileHandle file)
    {
        var attributes = new AttributeList { Count = 5, Common = 1 }; // ATTR_CMN_NAME
        var result = new byte[1036];
        if (GetAttributes(file, ref attributes, result, (nuint)result.Length, 0) != 0) throw Error("open file name");
        int start = 4 + BitConverter.ToInt32(result, 4); // attrreference_t offset from its own address
        int length = BitConverter.ToInt32(result, 8);
        return System.Text.Encoding.UTF8.GetString(result, start, length - 1);
    }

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
    [DllImport("libSystem.B.dylib", EntryPoint = "__fcntl", SetLastError = true)]
    private static extern int DuplicateCloseOnExec(SafeFileHandle fd, int command, int minimum);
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
        if (name == ".")
        {
            if (PublishedHandles.TryGetValue(fd, out var weak) && weak.TryGetTarget(out var published))
                return published.Reopen(mode, access, share, bufferSize, options);
            return new FileStream(path, mode, access, share, bufferSize, options);
        }
        return OpenRelative(path, fd, name, mode, access, share, bufferSize, options);
    }

    private static FileStream OpenRelative(string path, int fd, string name, FileMode mode, FileAccess access,
        FileShare share, int bufferSize, FileOptions options, SafeFileHandle? expected = null)
    {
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
            // Verify the object before a destructive reopen if the leaf was renamed again.
            if (expected != null) flags &= ~(create | truncate);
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
            if (expected != null)
            {
                if (!DatabaseLockManager.SameFile(expected, handle)) throw new IOException("The open file has moved.");
                if (mode == FileMode.CreateNew) throw new IOException("The file already exists.");
                if (mode is FileMode.Create or FileMode.Truncate) RandomAccess.SetLength(handle, 0);
            }
            // /dev/fd duplicates the pinned file. The path-based constructor configures
            // the managed I/O strategy and enforces the original append boundary.
            string descriptorPath = $"/dev/fd/{opened}";
            var streamMode = mode == FileMode.Append ? FileMode.Append : FileMode.Open;
            var streamOptions = options & (FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.SequentialScan);
            return new DescriptorFileStream(descriptorPath, streamMode, access, share, bufferSize, streamOptions,
                parent, options.HasFlag(FileOptions.DeleteOnClose), name);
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
        private readonly object _gate = new();
        private SafeFileHandle? _publishedHandle;

        internal DescriptorFileStream(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize,
            FileOptions options, SafeFileHandle? directory, bool deleteOnClose, string name) : base(path, mode, access, share, bufferSize, options)
        {
            _file = SafeFileHandle;
            _filePath = ResolveFileName(_file) ?? $"/dev/fd/{_file.DangerousGetHandle()}";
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
                    if (!_file.IsClosed)
                    {
                        if (ResolveFileName(_file) is { } current) return _filePath = current;
                        lock (_gate)
                        {
                            if (_directory == null) return _filePath;
                            if (_publishedHandle == null)
                            {
                                _publishedHandle = OpenNameHandle();
                                int fd = _publishedHandle.DangerousGetHandle().ToInt32();
                                PublishedHandles[fd] = new(this);
                            }
                            return _filePath = $"/dev/fd/{_publishedHandle.DangerousGetHandle()}";
                        }
                    }
                }
                catch (ObjectDisposedException) { } // Dispose may race the SafeHandle call.
                return _filePath;
            }
        }

        // A standard FileStream opening /dev/fd/N duplicates N's open description.
        // Publish a separate description so its flock and position cannot change the
        // original stream's. Match the current filesystem permissions for ordinary I/O.
        private SafeFileHandle OpenNameHandle()
        {
            int parent = _directory!.DangerousGetHandle().ToInt32();
            string leaf = GetLeafName(_file);
            foreach (int access in new[] { 2, 0, 1 }) // O_RDWR, O_RDONLY, O_WRONLY
            {
                int fd = OpenAt(parent, leaf, access | 0x1000000 | 4, 0);
                if (fd < 0) continue;
                var handle = new SafeFileHandle(fd, true);
                if (DatabaseLockManager.SameFile(_file, handle)) return handle;
                handle.Dispose();
                break;
            }
            // Still expose the pinned object if it was unlinked or moved out of its parent.
            int duplicate = DuplicateCloseOnExec(_file, 67, 0); // F_DUPFD_CLOEXEC
            if (duplicate < 0) throw Error(leaf);
            return new SafeFileHandle(duplicate, true);
        }

        internal FileStream Reopen(FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_directory == null, this);
                return OpenRelative(_filePath, _directory.DangerousGetHandle().ToInt32(), GetLeafName(_file),
                    mode, access, share, bufferSize, options, _file);
            }
        }

        protected override void Dispose(bool disposing)
        {
            SafeFileHandle? parent;
            lock (_gate)
            {
                if (_publishedHandle != null)
                {
                    PublishedHandles.TryRemove(_publishedHandle.DangerousGetHandle().ToInt32(), out _);
                    _publishedHandle.Dispose();
                    _publishedHandle = null;
                }
                parent = Interlocked.Exchange(ref _directory, null);
            }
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
