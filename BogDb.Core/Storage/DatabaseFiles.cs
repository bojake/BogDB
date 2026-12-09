using System.ComponentModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BogDb.Core.Storage;

/// <summary>File operations beneath an open database's StoragePath. On macOS filesystems
/// without volfs lookup, the /dev/fd root identifies the retained directory descriptor.
/// A published name for a file beyond Darwin's path limit is process-local and belongs
/// to the lifetime of the stream that supplied it.</summary>
public static class DatabaseFiles
{
    // Darwin can duplicate a bare /dev/fd/N through System.IO. For BogDB reopens
    // retain the directory too, so each caller acquires its own description and flock.
    private static readonly ConcurrentDictionary<string, WeakReference<DescriptorFileStream>> PublishedHandles = new();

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
        if (PublishedHandles.TryGetValue(path, out var weak) && weak.TryGetTarget(out var published))
            return published.Reopen(mode, access, share, bufferSize, options);
        if (!Relative(path, out var fd, out var name) || name == ".")
            return new FileStream(path, mode, access, share, bufferSize, options);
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
        private string? _alias;

        internal DescriptorFileStream(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize,
            FileOptions options, SafeFileHandle? directory, bool deleteOnClose, string name) : base(path, mode, access, share, bufferSize, options)
        {
            _file = SafeFileHandle;
            _filePath = ResolveFileName(_file) ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "file");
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
                                PublishName();
                            }
                            return _filePath = _alias!;
                        }
                    }
                }
                catch (ObjectDisposedException) { } // Dispose may race the SafeHandle call.
                return _filePath;
            }
        }

        private void PublishName()
        {
            // Only the live process can interpret /dev/fd/N. Give System.IO a
            // unique link and unlink it before releasing that descriptor.
            var directory = Directory.CreateTempSubdirectory("bogdb-stream-");
            var alias = Path.Combine(directory.FullName, "file");
            SafeFileHandle? handle = null;
            try
            {
                handle = OpenNameHandle();
                File.CreateSymbolicLink(alias, $"/dev/fd/{handle.DangerousGetHandle()}");
                PublishedHandles[alias] = new(this);
                _publishedHandle = handle;
                _alias = alias;
            }
            catch
            {
                File.Delete(alias);
                handle?.Dispose();
                directory.Delete();
                throw;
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
                using var location = FindLocation();
                return OpenRelative(_filePath, location.Fd, location.Name, mode, access, share, bufferSize, options, _file);
            }
        }

        internal FileLocation Locate()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_directory == null, this);
                return FindLocation();
            }
        }

        private FileLocation FindLocation()
        {
            string leaf = GetLeafName(_file);
            var directory = OpenDirectoryAt(_directory!.DangerousGetHandle().ToInt32(), ".");
            var volume = DatabaseLockManager.FileIdentity(_file).Device;
            var visited = new HashSet<(long, long)>();
            try
            {
                while (!directory.IsInvalid)
                {
                    var identity = DatabaseLockManager.FileIdentity(directory);
                    if (identity.Device != volume || visited.Contains(identity)) break;
                    var parent = FindParent(directory, leaf, _file, volume, visited);
                    if (parent != null) return new(parent, leaf);
                    var ancestor = OpenDirectoryAt(directory.DangerousGetHandle().ToInt32(), "..");
                    directory.Dispose();
                    directory = ancestor;
                }
                throw new FileNotFoundException("The published database file has no accessible directory entry.", leaf);
            }
            finally { directory.Dispose(); }
        }

        protected override void Dispose(bool disposing)
        {
            SafeFileHandle? parent;
            lock (_gate)
            {
                if (_publishedHandle != null)
                {
                    if (_alias != null)
                    {
                        try { File.Delete(_alias); }
                        catch (DirectoryNotFoundException) { }
                        PublishedHandles.TryRemove(_alias, out _);
                        try { Directory.Delete(Path.GetDirectoryName(_alias)!); }
                        catch (DirectoryNotFoundException) { }
                        catch (IOException) { } // The link is gone even if the directory is no longer empty.
                        _alias = null;
                    }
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

    private sealed class FileLocation(SafeFileHandle? directory, string name, int fd = -2) : IDisposable
    {
        public int Fd => directory?.DangerousGetHandle().ToInt32() ?? fd; // AT_FDCWD on Darwin
        public string Name => name;
        public void Dispose() => directory?.Dispose();
    }

    private static FileLocation Location(string path)
    {
        if (PublishedHandles.TryGetValue(path, out var weak) && weak.TryGetTarget(out var stream))
            return stream.Locate();
        return Relative(path, out var fd, out var name) ? new(null, name, fd) : new(null, path);
    }

    private static SafeFileHandle OpenDirectoryAt(int fd, string name) =>
        new(OpenAt(fd, name, 0x1000000 | 0x100000 | 0x100, 0), true); // O_CLOEXEC | O_DIRECTORY | O_NOFOLLOW

    private static bool ContainsFile(SafeFileHandle directory, string name, SafeFileHandle file)
    {
        using var entry = new SafeFileHandle(OpenAt(directory.DangerousGetHandle().ToInt32(), name, 0x1000000 | 0x8000 | 0x100, 0), true);
        return !entry.IsInvalid && DatabaseLockManager.SameFile(file, entry);
    }

    [DllImport("libc", EntryPoint = "fdopendir")]
    private static extern nint OpenDirectoryStream(int fd);
    [DllImport("libc", EntryPoint = "readdir")]
    private static extern nint ReadDirectoryArm64(nint dir);
    [DllImport("libc", EntryPoint = "readdir$INODE64")]
    private static extern nint ReadDirectoryIntel(nint dir);
    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDirectoryStream(nint dir);

    // Darwin cannot return an absolute path longer than MAXPATHLEN. After an
    // external cross-directory rename, find the current leaf using descriptor-
    // relative directory reads. Stay on its volume and never follow symlinks.
    private static SafeFileHandle? FindParent(SafeFileHandle directory, string leaf, SafeFileHandle file,
        long volume, HashSet<(long, long)> visited)
    {
        var identity = DatabaseLockManager.FileIdentity(directory);
        if (identity.Device != volume || !visited.Add(identity)) return null;
        int fd = directory.DangerousGetHandle().ToInt32();
        if (ContainsFile(directory, leaf, file)) return OpenDirectoryAt(fd, ".");
        using var owned = OpenDirectoryAt(fd, ".");
        if (owned.IsInvalid) return null;
        var iterator = OpenDirectoryStream(owned.DangerousGetHandle().ToInt32());
        if (iterator == 0) return null;
        owned.SetHandleAsInvalid(); // closedir takes ownership
        try
        {
            while (true)
            {
                var entry = RuntimeInformation.ProcessArchitecture == Architecture.X64 ?
                    ReadDirectoryIntel(iterator) : ReadDirectoryArm64(iterator);
                if (entry == 0) return null;
                // Darwin 64-bit dirent offsets for d_type and the UTF-8 d_name.
                if (Marshal.ReadByte(entry, 20) is not (0 or 4)) continue;
                var childName = Marshal.PtrToStringUTF8(entry + 21)!;
                if (childName is "." or "..") continue;
                using var child = OpenDirectoryAt(fd, childName);
                if (!child.IsInvalid && FindParent(child, leaf, file, volume, visited) is { } found)
                    return found;
            }
        }
        finally { CloseDirectoryStream(iterator); }
    }

    public static bool Exists(string path) => Relative(path, out var fd, out var name) && name != "."
        ? AccessAt(fd, name, 0, 0) == 0 && AccessAt(fd, name + "/.", 0, 0) != 0 : File.Exists(path);

    internal static long Length(string path)
    {
        if (PublishedHandles.TryGetValue(path, out var weak) && weak.TryGetTarget(out var stream))
            return stream.Length;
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
        if (!Relative(source, out _, out _) && !Relative(destination, out _, out _) &&
            !PublishedHandles.ContainsKey(source) && !PublishedHandles.ContainsKey(destination))
        {
            File.Move(source, destination, true);
            return;
        }
        using var from = Location(source);
        using var to = Location(destination);
        if (RenameAt(from.Fd, from.Name, to.Fd, to.Name) != 0) throw Error(destination);
    }

    public static void Delete(string path)
    {
        if (!Relative(path, out _, out _) && !PublishedHandles.ContainsKey(path)) { File.Delete(path); return; }
        using var location = Location(path);
        if (UnlinkAt(location.Fd, location.Name, 0) != 0 && Marshal.GetLastPInvokeError() != 2) throw Error(path);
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
