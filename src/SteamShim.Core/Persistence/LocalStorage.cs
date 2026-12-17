using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace SteamShim;

public sealed partial class LocalStorage
{
    public const ulong QuotaBytes = 100UL * 1024 * 1024;
    private const int MaximumOpenStreams = 64;
    public string Root { get; }

    private readonly string rootPrefix;
    private readonly ReaderWriterLockSlim gate = new();
    private readonly Dictionary<ulong, FileStream> streams = [];
    private readonly Dictionary<ulong, string> streamPaths = [];
    private readonly Dictionary<string, FileStream> writerPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
    );
    private ulong nextStream = 1;
    private int quotaScans;

    // Canonical path of the configured root as resolved through a directory
    // handle. Links at or above Root are trusted ( the user chose that root ),
    // while handles opened below it are compared against this prefix.
    private string trustedRootPrefix;
    private string trustedRootTrimmed;

    public LocalStorage(string root)
    {
        Root = Path.GetFullPath(root);
        rootPrefix = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        trustedRootPrefix = rootPrefix;
        trustedRootTrimmed = Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        TryEnsureRoot();
        RefreshTrustedRoot();
    }

    private bool TryEnsureRoot()
    {
        try
        {
            Directory.CreateDirectory(Root);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A blocked saves folder must not prevent use of independent local data.
            // A later write retries after the folder has been repaired.
            return false;
        }
    }

    private string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name) || name.Contains(':'))
        {
            throw new ArgumentException("Invalid storage path");
        }

        var input = name.AsSpan();
        foreach (var range in input.SplitAny("/\\"))
        {
            var part = input[range];
            if (part.IsEmpty || part is "." or ".." || part[^1] is '.' or ' ')
                throw new ArgumentException("Invalid path component");
        }

        // Normalize the short relative name before joining it to the full root.
        var relative = OperatingSystem.IsWindows() ? name.Replace('/', '\\') : name.Replace('\\', '/');
        var path = Path.GetFullPath(Path.Combine(Root, relative));
        // The product targets Windows ( case-insensitive paths ). On
        // case-sensitive file systems a differing case must not be accepted.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!path.StartsWith(rootPrefix, comparison))
        {
            throw new ArgumentException("Path outside the storage root");
        }

        VerifyPathComponents(path);
        return path;
    }

    private void VerifyPathComponents(string path)
    {
        // Resolve already verified the prefix. Parent paths can omit Root's trailing separator.
        var entry = path;
        while (entry.Length > rootPrefix.Length)
        {
            if (
                (File.Exists(entry) || Directory.Exists(entry))
                && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0
            )
            {
                throw new StoragePathException(
                    StoragePathFailure.ReparsePoint,
                    "Links are not allowed in the storage path"
                );
            }

            entry = Path.GetDirectoryName(entry)
                ?? throw new ArgumentException("Path outside the storage root");
        }
    }

    public bool Write(string name, ReadOnlySpan<byte> bytes)
    {
        gate.EnterWriteLock();
        try
        {
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            var path = Resolve(name);
            if ((!Directory.Exists(Root) && !TryEnsureRoot()) || !FitsQuota(bytes.Length, Size64(name)))
                return false;
            if (OperatingSystem.IsWindows())
                WriteAtomicWindows(path, bytes);
            else
                AtomicFile.Write(path, bytes);
            InvalidateOccupancy();
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    // Include externally created files and flushed stream writes. Use the same
    // link policy as Files(), and do not count the old contents twice on replacement.
    private long CurrentLength(ref FileSystemEntry entry)
    {
        // A Windows directory listing can retain a stale size for a file held
        // open in another instance. Query the actual file for its current length.
        if (!OperatingSystem.IsWindows())
            return entry.Length;
        var path = entry.ToFullPath();
        try
        {
            return writerPaths.TryGetValue(path, out var stream) ? stream.Length : new FileInfo(path).Length;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    private FileSystemEnumerable<long> FileLengths() =>
        BeginScan(
            new FileSystemEnumerable<long>(
                Root,
                CurrentLength,
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false,
                }
            )
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            }
        );

    internal int QuotaScanCount => Volatile.Read(ref quotaScans);

    // Deterministic test seam for the directory-creation race. The hook runs
    // immediately before a missing component is created through its path.
    internal static Action<string>? BeforeDirectoryCreateForTests;

    private FileSystemEnumerable<long> BeginScan(FileSystemEnumerable<long> scan)
    {
        Interlocked.Increment(ref quotaScans);
        return scan;
    }

    private bool FitsQuota(int added, long replaced = 0)
    {
        if (added <= replaced)
            return true;
        var remaining = (long)QuotaBytes - added + replaced;
        if (remaining < 0)
            return false;
        return SumLengths() <= remaining;
    }

    private long SumLengths()
    {
        var total = 0L;
        foreach (var size in FileLengths())
        {
            total = checked(total + size);
        }
        return total;
    }

    private enum RootState
    {
        Present,
        Missing,
        Blocked,
    }

    private RootState InspectRoot()
    {
        // A missing child can mean that one of its parents is a regular file.
        // Look up the nearest existing component without creating directories.
        var root = Path.TrimEndingDirectorySeparator(Root);
        for (string? path = root; path != null; path = Path.GetDirectoryName(path))
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
                    return RootState.Blocked;
                return path == root ? RootState.Present : RootState.Missing;
            }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Check the parent. A missing drive has no usable ancestor.
            }
        }
        return RootState.Blocked;
    }

    internal ulong AvailableBytes()
    {
        gate.EnterReadLock();
        try
        {
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            switch (InspectRoot())
            {
                case RootState.Blocked:
                    InvalidateOccupancy();
                    return 0;
                case RootState.Missing:
                    PublishOccupancy(0);
                    return QuotaBytes;
            }
            var remaining = (long)QuotaBytes;
            foreach (var size in FileLengths())
            {
                if (size >= remaining)
                {
                    InvalidateOccupancy();
                    return 0;
                }
                remaining -= size;
            }
            PublishOccupancy((long)QuotaBytes - remaining);
            return (ulong)remaining;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InvalidateOccupancy();
            return 0;
        }
        finally
        {
            gate.ExitReadLock();
        }
    }

    public int Read(string name, Span<byte> destination, uint offset = 0)
    {
        gate.EnterReadLock();
        try
        {
            try
            {
                var path = Resolve(name);
                if (!OperatingSystem.IsWindows())
                {
                    return ReadPortable(path, destination, offset);
                }
                // Windows checks sharing in both directions. Allow our existing writer
                // only for its own path. WriteStream flushes under this same lock.
                uint share =
                    FILE_SHARE_READ
                    | (writerPaths.ContainsKey(path) ? FILE_SHARE_WRITE | FILE_SHARE_DELETE : 0);
                using var handle = TryOpenVerified(
                    path,
                    GENERIC_READ,
                    share,
                    OPEN_EXISTING,
                    directory: false,
                    out int error
                );
                if (handle is null)
                {
                    if (error is ErrorFileNotFound or ErrorPathNotFound or ErrorAccessDenied)
                        return 0;
                    throw new IOException("Could not open storage file.", new Win32Exception(error));
                }
                using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
                stream.Seek(offset, SeekOrigin.Begin);
                return stream.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);
            }
            catch (Exception error)
                when (error
                        is FileNotFoundException
                            or DirectoryNotFoundException
                            or UnauthorizedAccessException
                )
            {
                // External changes are not covered by this instance's lock.
                // A missing file remains an empty read even if it disappeared
                // between validation and opening; a delete-pending file (
                // racing writer, ERROR_ACCESS_DENIED in the delete window )
                // also reads as empty instead of surfacing an exception into
                // the game. Sharing violations stay observable ( IOException )
                // - the writer-sharing contract depends on them.
                return 0;
            }
        }
        finally
        {
            gate.ExitReadLock();
        }
    }

    private int ReadPortable(string path, Span<byte> destination, uint offset)
    {
        try
        {
            if (!File.Exists(path))
                return 0;
            var sharing = FileShare.Read;
            if (writerPaths.ContainsKey(path))
                sharing |= FileShare.Write | FileShare.Delete;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
            stream.Seek(offset, SeekOrigin.Begin);
            return stream.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);
        }
        catch (Exception error)
            when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public bool Exists(string name)
    {
        try
        {
            string path = Resolve(name);
            if (!OperatingSystem.IsWindows())
                return File.Exists(path);
            using var handle = TryOpenVerified(
                path,
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                OPEN_EXISTING,
                directory: false,
                out _
            );
            return handle is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (error is StoragePathException)
                throw;
            return false;
        }
    }

    public bool Delete(string name)
    {
        gate.EnterWriteLock();
        try
        {
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            var path = Resolve(name);
            if (OperatingSystem.IsWindows())
            {
                using var handle = TryOpenVerified(
                    path,
                    DELETE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    OPEN_EXISTING,
                    directory: false,
                    out int error
                );
                if (handle is null)
                {
                    // A directory is not a file to delete; the old path-based
                    // check returned false for it.
                    if (error == ErrorAccessDenied && Directory.Exists(path))
                        return false;
                    if (error == ErrorAccessDenied)
                        throw new UnauthorizedAccessException("Access to the storage path is denied.");
                    if (error is ErrorFileNotFound or ErrorPathNotFound)
                        return false;
                    throw new IOException(
                        "Could not open storage file for deletion.",
                        new Win32Exception(error)
                    );
                }
                if (!SetFileDisposition(handle, delete: true))
                    throw new IOException(
                        "Could not delete storage file.",
                        new Win32Exception(Marshal.GetLastWin32Error())
                    );
                InvalidateOccupancy();
                return true;
            }
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            InvalidateOccupancy();
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    public int Size(string name) => checked((int)Size64(name));

    private readonly record struct StorageMetadata(long Length, DateTime LastWriteTimeUtc);

    internal long Size64(string name) => ReadMetadata(name)?.Length ?? 0;

    public long Timestamp(string name)
    {
        var metadata = ReadMetadata(name);
        return metadata is null ? 0 : new DateTimeOffset(metadata.Value.LastWriteTimeUtc).ToUnixTimeSeconds();
    }

    private StorageMetadata? ReadMetadata(string name)
    {
        string path;
        try
        {
            path = Resolve(name);
            if (OperatingSystem.IsWindows())
            {
                using var handle = TryOpenVerified(
                    path,
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    OPEN_EXISTING,
                    directory: false,
                    out int error
                );
                if (handle is null)
                {
                    if (error is ErrorFileNotFound or ErrorPathNotFound or ErrorAccessDenied)
                        return null;
                    throw new IOException("Could not query storage metadata.", new Win32Exception(error));
                }
                if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
                    throw new IOException(
                        "Could not query storage metadata.",
                        new Win32Exception(Marshal.GetLastWin32Error())
                    );
                long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
                long fileTime =
                    ((long)info.LastWriteTime.dwHighDateTime << 32)
                    | unchecked((uint)info.LastWriteTime.dwLowDateTime);
                return new StorageMetadata(length, DateTime.FromFileTimeUtc(fileTime));
            }
            var metadata = new FileInfo(path);
            metadata.Refresh();
            return metadata.Exists ? new StorageMetadata(metadata.Length, metadata.LastWriteTimeUtc) : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public string[] Files()
    {
        string[] relativePaths;
        gate.EnterReadLock();
        try
        {
            // Other storage instances must finish their atomic replacements
            // before a directory snapshot can expose transient files.
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            if (InspectRoot() != RootState.Present)
                return [];
            // Project the enumeration records directly. Each call still sees external changes.
            var files = new FileSystemEnumerable<string>(
                Root,
                RelativeName,
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false,
                }
            )
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            };
            relativePaths = files.ToArray();
        }
        catch (DirectoryNotFoundException) when (InspectRoot() != RootState.Present)
        {
            return [];
        }
        finally
        {
            gate.ExitReadLock();
        }

        Array.Sort(relativePaths, StringComparer.Ordinal);
        return relativePaths;
    }

    private static string RelativeName(ref FileSystemEntry entry)
    {
        if (entry.Directory.Length <= entry.RootDirectory.Length)
            return entry.FileName.ToString().Replace('\\', '/');

        var folder = RelativeFolder(ref entry);
        return string.Create(folder.Length + 1 + entry.FileName.Length, entry, static (target, item) =>
        {
            var prefix = RelativeFolder(ref item);
            prefix.CopyTo(target);
            target[prefix.Length] = '/';
            item.FileName.CopyTo(target[(prefix.Length + 1)..]);
            target.Replace('\\', '/');
        });
    }

    private static ReadOnlySpan<char> RelativeFolder(ref FileSystemEntry entry) =>
        entry.Directory[entry.RootDirectory.Length..].TrimStart(Path.DirectorySeparatorChar);

    public ulong OpenStream(string name)
    {
        gate.EnterWriteLock();
        try
        {
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            if (streams.Count >= MaximumOpenStreams)
                throw new IOException("Too many open storage streams.");
            var path = Resolve(name);
            if (writerPaths.ContainsKey(path))
                throw new IOException("A write stream for this file is already open.");
            EnsureDirectory(Path.GetDirectoryName(path)!);
            // Refresh the quota baseline once per opened stream. The chunks of
            // this stream then update the shared value incrementally instead
            // of re-enumerating the whole tree for every chunk.
            PublishOccupancy(SumLengths());
            // The first nonempty block may still be rejected. Leave an existing save
            // intact until there is replacement data that fits the quota.
            FileStream stream;
            if (OperatingSystem.IsWindows())
            {
                VerifyDirectory(Path.GetDirectoryName(path)!);
                var openedHandle = TryOpenVerified(
                    path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ,
                    OPEN_EXISTING,
                    directory: false,
                    out int error
                );
                if (openedHandle is null && error is (ErrorFileNotFound or ErrorPathNotFound))
                {
                    openedHandle = TryOpenVerified(
                        path,
                        GENERIC_READ | GENERIC_WRITE | DELETE,
                        FILE_SHARE_READ,
                        CREATE_NEW,
                        directory: false,
                        out error
                    );
                }
                if (openedHandle is null)
                    throw new IOException("Could not open storage stream.", new Win32Exception(error));
                stream = new FileStream(openedHandle, FileAccess.Write, 4096, isAsync: false);
            }
            else
            {
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            }
            var handle = nextStream++;
            bool registered = false;
            try
            {
                streams.Add(handle, stream);
                registered = true;
                streamPaths[handle] = path;
                writerPaths.Add(path, stream);
                return handle;
            }
            catch
            {
                if (registered)
                {
                    streams.Remove(handle);
                    streamPaths.Remove(handle);
                }
                try
                {
                    stream.Dispose();
                }
                catch (Exception)
                {
                    // Preserve the registration failure if cleanup also fails.
                }
                throw;
            }
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    public bool WriteStream(ulong handle, ReadOnlySpan<byte> bytes)
    {
        gate.EnterWriteLock();
        try
        {
            if (!streams.TryGetValue(handle, out var stream))
            {
                return false;
            }

            if (bytes.IsEmpty)
                return true;
            // A new stream starts at offset zero. Only its first block replaces
            // existing bytes. Subsequent blocks are charged as pure growth.
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            var replaced = stream.Position == 0 ? stream.Length : 0;
            var occupancy = ReadOccupancy();
            if (occupancy < 0)
            {
                occupancy = SumLengths();
                PublishOccupancy(occupancy);
            }
            if (occupancy - replaced + bytes.Length > (long)QuotaBytes)
                return false;
            try
            {
                stream.Write(bytes);
                if (bytes.Length < replaced)
                    stream.SetLength(bytes.Length);
                stream.Flush();
            }
            catch (Exception)
            {
                InvalidateOccupancy();
                throw;
            }
            // The chunk is incremental, not a new authoritative enumeration.
            PublishOccupancy(occupancy + bytes.Length - replaced, synchronized: false);
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    // Both close and cancel retain bytes already written to the stream.
    public bool CloseStream(ulong handle)
    {
        gate.EnterWriteLock();
        try
        {
            if (!streams.Remove(handle, out var stream))
            {
                return false;
            }

            if (streamPaths.Remove(handle, out var path))
            {
                writerPaths.Remove(path);
            }
            stream.Dispose();
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    /// <summary>
    /// Closes every write stream still open for this storage instance ( process
    /// shutdown ). Bytes already written are retained by the files.
    /// </summary>
    internal void CloseAllStreams()
    {
        gate.EnterWriteLock();
        try
        {
            foreach (var stream in streams.Values)
            {
                try
                {
                    stream.Dispose();
                }
                catch (IOException)
                {
                    // Shutdown cleanup keeps closing the remaining streams.
                }
            }
            streams.Clear();
            streamPaths.Clear();
            writerPaths.Clear();
            try
            {
                using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
                InvalidateOccupancy();
            }
            catch (IOException)
            {
                // Shutdown cleanup must not fail because another writer is busy.
            }
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }
}
