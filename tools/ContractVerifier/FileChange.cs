// Validate the full set of contracts before replacing any file.
// Per-file swaps stay on the original volume.
internal sealed record FileChange(string Path, byte[]? Original, byte[] Content)
{
    internal static int Commit(IEnumerable<FileChange> changes)
    {
        var pending = changes
            .Where(c => c.Original == null || !c.Original.AsSpan().SequenceEqual(c.Content))
            .ToArray();
        if (pending.Length == 0)
        {
            return 0;
        }

        foreach (var item in pending)
        {
            item.CheckUnchanged();
        }

        var staged = new List<(FileChange Item, string Temp)>();
        var replaced = new Stack<FileChange>();
        try
        {
            foreach (var item in pending)
            {
                var folder = System.IO.Path.GetDirectoryName(item.Path)!;
                Directory.CreateDirectory(folder);
                var temp = System.IO.Path.Combine(folder, $".edit-{Guid.NewGuid():N}.tmp");
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged.Add((item, temp));
                output.Write(item.Content);
                output.Flush(flushToDisk: true);
            }

            foreach (var (item, temp) in staged)
            {
                item.CheckUnchanged();
                if (item.Original == null)
                {
                    File.Move(temp, item.Path);
                }
                else
                {
                    File.Replace(temp, item.Path, null);
                }

                replaced.Push(item);
            }

            return replaced.Count;
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var item in replaced)
            {
                try
                {
                    if (!File.ReadAllBytes(item.Path).AsSpan().SequenceEqual(item.Content))
                    {
                        throw new IOException($"Concurrent edit, rollback skipped for {item.Path}");
                    }

                    if (item.Original == null)
                    {
                        File.Delete(item.Path);
                    }
                    else
                    {
                        var restore = new FileChange(item.Path, item.Content, item.Original);
                        Commit([restore]);
                    }
                }
                catch (Exception rollback)
                {
                    errors.Add(rollback);
                }
            }

            if (errors.Count != 1)
            {
                throw new AggregateException("Some files could not be restored.", errors);
            }

            throw;
        }
        finally
        {
            foreach (var (_, temp) in staged)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Temporary file cleanup failed for {temp}: {ex.Message}");
                }
            }
        }
    }

    private void CheckUnchanged()
    {
        if (Directory.Exists(Path))
        {
            throw new IOException($"Expected a regular file: {Path}");
        }

        if (!File.Exists(Path))
        {
            if (Original != null)
            {
                throw new IOException($"File disappeared: {Path}");
            }

            return;
        }

        if ((File.GetAttributes(Path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException($"Refusing to overwrite a read-only or linked file: {Path}");
        }

        if (Original == null || !File.ReadAllBytes(Path).AsSpan().SequenceEqual(Original))
        {
            throw new IOException($"File changed during verification: {Path}");
        }
    }
}
