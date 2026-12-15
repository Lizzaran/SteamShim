namespace SteamShim;

public sealed class LocalStorage
{
    public const ulong QuotaBytes = 100UL * 1024 * 1024;
    public string Root { get; }

    private readonly string rootPrefix;
    private readonly object gate = new();
    private readonly Dictionary<ulong, FileStream> streams = [];
    private Dictionary<string, int>? writerPaths;
    private ulong nextStream = 1;

    public LocalStorage(string root)
    {
        Root = Path.GetFullPath(root);
        rootPrefix = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Root);
    }

    private string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name) || name.Contains(':'))
        {
            throw new ArgumentException("Invalid storage path");
        }

        var segments = name.Replace('\\', '/').Split('/');
        if (segments.Any(segment => segment is ".." or "." or ""))
        {
            throw new ArgumentException("Invalid path component");
        }

        var path = Path.GetFullPath(Path.Combine(Root, Path.Combine(segments)));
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
        lock (gate)
        {
            AtomicFile.Write(Resolve(name), bytes);
            return true;
        }
    }

    public int Read(string name, Span<byte> destination, uint offset = 0)
    {
        lock (gate)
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
                if (writerPaths?.ContainsKey(path) == true)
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
    }

    public bool Exists(string name) => File.Exists(Resolve(name));

    public bool Delete(string name)
    {
        lock (gate)
        {
            var path = Resolve(name);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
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
        var relativePaths = new List<string>();
        lock (gate)
        {
            CollectFiles(Root, relativePaths);
        }

        relativePaths.Sort(StringComparer.Ordinal);
        return relativePaths.ToArray();
    }

    private void CollectFiles(string directory, List<string> relativePaths)
    {
        // Enumeration already supplies attributes. Reuse those rather than
        // issuing an additional GetAttributes request for each returned entry.
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            if (entry is DirectoryInfo child)
            {
                CollectFiles(child.FullName, relativePaths);
                continue;
            }

            relativePaths.Add(Path.GetRelativePath(Root, entry.FullName).Replace('\\', '/'));
        }
    }

    public ulong OpenStream(string name)
    {
        lock (gate)
        {
            var path = Resolve(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            var handle = nextStream++;
            bool registered = false;
            try
            {
                streams.Add(handle, stream);
                registered = true;
                writerPaths ??= new(StringComparer.OrdinalIgnoreCase);
                writerPaths.TryGetValue(path, out var writers);
                writerPaths[path] = writers + 1;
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
    }

    public bool WriteStream(ulong handle, ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (!streams.TryGetValue(handle, out var stream))
            {
                return false;
            }

            stream.Write(bytes);
            stream.Flush();
            return bytes.Length != 0;
        }
    }

    // Both close and cancel retain bytes already written to the stream.
    public bool CloseStream(ulong handle)
    {
        lock (gate)
        {
            if (!streams.Remove(handle, out var stream))
            {
                return false;
            }

            if (writerPaths!.TryGetValue(stream.Name, out var writers))
            {
                if (writers == 1)
                {
                    writerPaths.Remove(stream.Name);
                }
                else
                {
                    writerPaths[stream.Name] = writers - 1;
                }
            }
            stream.Dispose();
            return true;
        }
    }
}
