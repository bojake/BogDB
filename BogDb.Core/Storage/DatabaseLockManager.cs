using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BogDb.Core.Storage
{
    /// <summary>
    /// Manages an exclusive .lock file in the database directory to enforce
    /// single-writer ownership across processes. The OS automatically releases
    /// the file handle on process crash, so the lock is crash-safe.
    ///
    /// Two files are used:
    ///   .lock      — held by the exclusive writer and contains its ownership token
    ///   .lock.info — readable metadata (PID, timestamp) written after acquiring the lock
    /// </summary>
    public sealed class DatabaseLockManager : IDisposable
    {
        private const string LockFileName = ".lock";
        private const string LockInfoFileName = ".lock.info";

        private FileStream? _lockStream;
        private readonly string _lockFilePath;
        private readonly string _lockInfoFilePath;
        private readonly string _databasePath;
        private bool _disposed;
        private readonly object _gate = new();
        private readonly byte[] _ownership = Guid.NewGuid().ToByteArray();
        private DirectoryStream? _directory;
        private SafeFileHandle? _windowsDirectory;

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);
        private UnixFileStatus _directoryIdentity;
        private UnixFileStatus _lockIdentity;
        internal string StoragePath { get; private set; }

        // FileStatus in the .NET Unix portability layer (pal_io.h). Device and
        // inode identify an open object across renames on both Darwin and Linux.
        [StructLayout(LayoutKind.Explicit, Size = 120)]
        private struct UnixFileStatus
        {
            [FieldOffset(88)] public long Device;
            [FieldOffset(104)] public long Inode;
            public readonly bool SameFile(UnixFileStatus other) => Device == other.Device && Inode == other.Inode;
        }

        [DllImport("System.Native", EntryPoint = "SystemNative_FStat", SetLastError = true)]
        private static extern int FStat(nint fd, out UnixFileStatus status);
        [DllImport("System.Native", EntryPoint = "SystemNative_Stat", SetLastError = true)]
        private static extern int Stat(string path, out UnixFileStatus status);

        internal static bool SameFile(SafeFileHandle left, SafeFileHandle right) =>
            FStat(left.DangerousGetHandle(), out var a) == 0 &&
            FStat(right.DangerousGetHandle(), out var b) == 0 && a.SameFile(b);

        internal static (long Device, long Inode) FileIdentity(SafeFileHandle file)
        {
            if (FStat(file.DangerousGetHandle(), out var status) != 0)
                throw new IOException("Cannot identify the open database file.");
            return (status.Device, status.Inode);
        }

        // POSIX renameat resolves both names relative to this open directory,
        // even if another process renames or replaces its original pathname.
        private sealed class DirectoryStream : SafeHandleZeroOrMinusOneIsInvalid
        {
            public DirectoryStream() : base(true) { }
            protected override bool ReleaseHandle() => closedir(handle) == 0;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern DirectoryStream opendir(string name);
        [DllImport("libc")]
        private static extern int closedir(IntPtr handle);
        [DllImport("libc")]
        private static extern int dirfd(DirectoryStream directory);
        [DllImport("libc", SetLastError = true)]
        private static extern int openat(int directory, string name, int flags);
        [DllImport("libc", SetLastError = true)]
        private static extern int renameat(int fromDirectory, string from, int toDirectory, string to);

        /// <summary>Whether this instance currently holds the write lock.</summary>
        public bool IsLockHeld => _lockStream != null && !_disposed;

        private DatabaseLockManager(string databasePath)
        {
            _databasePath = databasePath;
            StoragePath = databasePath;
            _lockFilePath = Path.Combine(databasePath, LockFileName);
            _lockInfoFilePath = Path.Combine(databasePath, LockInfoFileName);
        }

        /// <summary>
        /// Acquires the write lock for the database at <paramref name="databasePath"/>.
        /// Throws <see cref="DatabaseBusyException"/> if another process already holds it.
        /// Returns null (no-op) for in-memory databases.
        /// </summary>
        public static DatabaseLockManager? Acquire(string databasePath) => Acquire(databasePath, databasePath);

        internal static DatabaseLockManager? Acquire(string databasePath, string requestedPath)
        {
            if (string.Equals(databasePath, ":memory:", StringComparison.OrdinalIgnoreCase))
                return null;

            var manager = new DatabaseLockManager(Path.GetFullPath(databasePath));
            manager.AcquireInternal(requestedPath);
            return manager;
        }

        private void AcquireInternal(string requestedPath)
        {
            Directory.CreateDirectory(_databasePath);

            try
            {
                // Unix needs an exclusive flock. Windows can share reads of the token
                // while denying write and delete access to all other handles.
                _lockStream = new FileStream(
                    _lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
                    bufferSize: 4,
                    FileOptions.None);
            }
            catch (IOException ex)
            {
                // Another process holds the lock — read its metadata for diagnostics
                var (ownerPid, ownerTimestamp) = TryReadLockOwner();
                throw new DatabaseBusyException(requestedPath, ownerPid, ownerTimestamp, ex);
            }

            try
            {
                _lockStream.Write(_ownership);
                _lockStream.Flush();
                if (!OperatingSystem.IsWindows())
                {
                    PinUnixDirectory();
                    using var pinnedLock = new SafeFileHandle((IntPtr)openat(dirfd(_directory!), LockFileName, 0), true);
                    if (pinnedLock.IsInvalid || FStat(_lockStream.SafeFileHandle.DangerousGetHandle(), out _lockIdentity) != 0 ||
                        FStat(pinnedLock.DangerousGetHandle(), out var found) != 0 || !_lockIdentity.SameFile(found))
                        throw new IOException("Cannot address the directory containing the database lock.");
                }
                EnsureDirectoryOwnership();
                WriteLockInfo();
            }
            catch
            {
                _directory?.Dispose();
                _lockStream.Dispose();
                throw;
            }
        }

        internal static DatabaseLockManager PinReadDirectory(string path)
        {
            var pin = new DatabaseLockManager(path);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // FILE_FLAG_BACKUP_SEMANTICS opens the directory itself. Omit delete sharing.
                    pin._windowsDirectory = OpenDirectory(path, 0, FileShare.ReadWrite, IntPtr.Zero,
                        FileMode.Open, 0x02000000, IntPtr.Zero);
                    if (pin._windowsDirectory.IsInvalid)
                        throw new IOException("Cannot pin the database directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
                }
                else pin.PinUnixDirectory();
                return pin;
            }
            catch
            {
                pin.Dispose();
                throw;
            }
        }

        private void PinUnixDirectory()
        {
            _directory = opendir(_databasePath);
            if (_directory.IsInvalid)
                throw new IOException("Cannot pin the database directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
            int fd = dirfd(_directory);
            if (FStat(fd, out _directoryIdentity) != 0)
                throw new IOException("Cannot identify the locked database directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
            // Darwin exposes persistent file-ID paths; Linux exposes the open
            // descriptor in procfs. Both continue to address the original directory.
            StoragePath = OperatingSystem.IsMacOS()
                ? FormattableString.Invariant($"/.vol/{_directoryIdentity.Device}/{_directoryIdentity.Inode}")
                : OperatingSystem.IsLinux() ? $"/proc/self/fd/{fd}" : $"/dev/fd/{fd}";
            if (Stat(StoragePath, out var pinned) != 0 || !_directoryIdentity.SameFile(pinned))
            {
                if (!OperatingSystem.IsMacOS()) throw new IOException("Cannot address the pinned database directory.");
                StoragePath = $"/dev/fd/{fd}";
            }
        }

        private void WriteLockInfo()
        {
            try
            {
                DatabaseFiles.WriteAllText(Path.Combine(StoragePath, LockInfoFileName),
                    Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n" +
                    DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\n");
            }
            catch (IOException) { } // Owner diagnostics are best effort.
            catch (UnauthorizedAccessException) { }
        }

        internal void EnsureDirectoryOwnership()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!OwnsDirectoryPath())
                    throw new IOException("The database directory has been moved or replaced.");
            }
        }

        private bool OwnsDirectoryPath()
        {
            try
            {
                if (_directory != null)
                    return Stat(_databasePath, out var current) == 0 && _directoryIdentity.SameFile(current) &&
                        Stat(_lockFilePath, out var file) == 0 && _lockIdentity.SameFile(file);

                using var handle = File.OpenHandle(_lockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Span<byte> token = stackalloc byte[16];
                return RandomAccess.Read(handle, token, 0) == token.Length && token.SequenceEqual(_ownership);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal void PublishSequenceCheckpoint(string temp, string destination)
        {
            lock (_gate)
            {
                EnsureDirectoryOwnership();
                if (_directory == null)
                {
                    // Windows denies renaming the database while its exclusive lock file is open.
                    File.Move(temp, destination, overwrite: true);
                    return;
                }
                int fd = dirfd(_directory);
                if (renameat(fd, Path.GetFileName(temp), fd, Path.GetFileName(destination)) != 0)
                    throw new IOException("Cannot publish the sequence checkpoint in the locked database directory.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
            }
        }

        /// <summary>
        /// Attempts to read the PID and timestamp from the lock info file.
        /// Returns (-1, null) if the file can't be read.
        /// </summary>
        private (int pid, DateTimeOffset? timestamp) TryReadLockOwner()
        {
            try
            {
                if (!File.Exists(_lockInfoFilePath))
                    return (-1, null);

                var lines = File.ReadAllLines(_lockInfoFilePath);

                int pid = -1;
                DateTimeOffset? ts = null;

                if (lines.Length > 0 && int.TryParse(lines[0].Trim(), out var parsedPid))
                    pid = parsedPid;

                if (lines.Length > 1 && DateTimeOffset.TryParse(lines[1].Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var parsedTs))
                    ts = parsedTs;

                return (pid, ts);
            }
            catch
            {
                return (-1, null);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;

                bool ownsPath = _lockStream != null && OwnsDirectoryPath();
                if (ownsPath) TryDeleteFile(Path.Combine(StoragePath, LockInfoFileName));
                _lockStream?.Dispose();
                _lockStream = null;
                _directory?.Dispose();
                _windowsDirectory?.Dispose();
                // Keep the lock file: deleting it after releasing its handle could
                // unlink a new writer's lock, allowing a third writer into the database.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (DatabaseFiles.Exists(path))
                    DatabaseFiles.Delete(path);
            }
            catch
            {
                // File deletion is best-effort
            }
        }
    }
}
