using System.IO.Enumeration;

namespace SteamShim;

public sealed class LocalStorage
{
    public const ulong QuotaBytes = 100UL * 1024 * 1024;
    public string Root { get; }

    private readonly string rootPrefix;
    private readonly ReaderWriterLockSlim gate = new();
    private readonly Dictionary<ulong, FileStream> streams = [];
    private readonly Dictionary<string, FileStream> writerPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
    );
    private ulong nextStream = 1;

    public LocalStorage(string root)
    {
        Root = Path.GetFullPath(root);
        rootPrefix = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        TryEnsureRoot();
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
            if (part.IsEmpty || part[^1] is '.' or ' ')
                throw new ArgumentException("Invalid path component");
        }

        // Normalize the short relative name before joining it to the full root.
        var relative = OperatingSystem.IsWindows() ? name.Replace('/', '\\') : name.Replace('\\', '/');
        var path = Path.GetFullPath(Path.Combine(Root, relative));
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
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
                throw new IOException("Links are not allowed in the storage path");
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
            AtomicFile.Write(path, bytes);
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
        new(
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
        };

    private bool FitsQuota(int added, long replaced = 0)
    {
        if (added <= replaced)
            return true;
        var remaining = (long)QuotaBytes - added + replaced;
        foreach (var size in FileLengths())
        {
            if (size > remaining)
                return false;
            remaining -= size;
        }
        return remaining >= 0;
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
                    return 0;
                case RootState.Missing:
                    return QuotaBytes;
            }
            var remaining = (long)QuotaBytes;
            foreach (var size in FileLengths())
            {
                if (size >= remaining)
                    return 0;
                remaining -= size;
            }
            return (ulong)remaining;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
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
                if (!File.Exists(path))
                {
                    return 0;
                }

                // Windows checks sharing in both directions. Allow our existing writer
                // only for its own path. WriteStream flushes under this same lock.
                var sharing = FileShare.Read;
                if (writerPaths.ContainsKey(path))
                {
                    sharing |= FileShare.Write;
                }

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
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

    public bool Exists(string name) => File.Exists(Resolve(name));

    public bool Delete(string name)
    {
        gate.EnterWriteLock();
        try
        {
            using var reservation = AtomicFile.AcquireStorageWriter(rootPrefix);
            var path = Resolve(name);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }

    public int Size(string name) => checked((int)Size64(name));

    internal long Size64(string name) => ReadMetadata(name)?.Length ?? 0;

    public long Timestamp(string name)
    {
        var metadata = ReadMetadata(name);
        return metadata is null ? 0 : new DateTimeOffset(metadata.LastWriteTimeUtc).ToUnixTimeSeconds();
    }

    private FileInfo? ReadMetadata(string name)
    {
        try
        {
            var metadata = new FileInfo(Resolve(name));
            metadata.Refresh();
            return metadata.Exists ? metadata : null;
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
            var path = Resolve(name);
            if (writerPaths.ContainsKey(path))
                throw new IOException("A write stream for this file is already open.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The first nonempty block may still be rejected. Leave an existing save
            // intact until there is replacement data that fits the quota.
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            var handle = nextStream++;
            bool registered = false;
            try
            {
                streams.Add(handle, stream);
                registered = true;
                writerPaths.Add(path, stream);
                return handle;
            }
            catch
            {
                if (registered)
                {
                    streams.Remove(handle);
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
            if (!FitsQuota(bytes.Length, replaced))
                return false;
            stream.Write(bytes);
            if (bytes.Length < replaced)
                stream.SetLength(bytes.Length);
            stream.Flush();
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

            writerPaths.Remove(stream.Name);
            stream.Dispose();
            return true;
        }
        finally
        {
            gate.ExitWriteLock();
        }
    }
}
