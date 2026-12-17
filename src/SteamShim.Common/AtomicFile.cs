using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim;

public static class AtomicFile
{
    public sealed class DocumentChangedException()
        : IOException("The file has changed since it was opened. Reload it or save a separate copy.");

    public static void Write(string path, ReadOnlySpan<byte> bytes) => Write(path, bytes, flushToDisk: false);

    // Flushes file content before replacing the destination. This does not make
    // multiple files a transaction or guarantee persistence of directory metadata.
    public static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk) =>
        WriteCore(path, bytes, flushToDisk, overwrite: true);

    // Recovery must not overwrite a file that reappears after the last read.
    public static void Create(string path, ReadOnlySpan<byte> bytes) =>
        WriteCore(path, bytes, flushToDisk: true, overwrite: false);

    // A missing baseline means the caller has never observed an existing file.
    public static void WriteIfUnchanged(string path, ReadOnlySpan<byte> bytes, byte[]? original)
    {
        if (original is null)
            Create(path, bytes);
        else
            SaveDocument(Path.GetFullPath(path), bytes, original);
    }

    // Hold one lock across both the comparison and the replacement by cooperating editors.
    // Keep the original mutex name for compatibility with existing INI editors.
    internal static void SaveDocument(string fullPath, ReadOnlySpan<byte> bytes, byte[]? originalBytes)
    {
        using var writer = AcquireDocumentWriter(fullPath);
        if (originalBytes is not null && !File.ReadAllBytes(fullPath).AsSpan().SequenceEqual(originalBytes))
            throw new DocumentChangedException();

        Write(fullPath, bytes, flushToDisk: true);
    }

    // Saving, moving and recovering the same file share this lock. It must stay on one thread.
    internal static IDisposable AcquireDocumentWriter(string fullPath) =>
        AcquireWriter(
            fullPath,
            "SteamShim-Ini-",
            0,
            "Another editor is saving this file. Reload it or save a separate copy."
        );

    // Storage checks and the corresponding writes must use a single lock per
    // normalized root across instances and cooperating processes in this session.
    internal static IDisposable AcquireStorageWriter(string root) =>
        AcquireWriter(
            root,
            "SteamShim-Storage-",
            5000,
            "Another writer is still updating the storage folder."
        );

    private static IDisposable AcquireWriter(string fullPath, string prefix, int timeout, string busyMessage)
    {
        var key = OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var writer = new Mutex(false, prefix + id);
        try
        {
            if (!writer.WaitOne(timeout))
                throw new IOException(busyMessage);
        }
        catch (AbandonedMutexException)
        {
            // We now own the lock. Check the actual file content before writing.
        }
        catch
        {
            writer.Dispose();
            throw;
        }
        return new DocumentWriter(writer);
    }

    private sealed class DocumentWriter(Mutex writer) : IDisposable
    {
        public void Dispose()
        {
            writer.ReleaseMutex();
            writer.Dispose();
        }
    }

    // Let the filesystem retain the displaced file as part of the same replacement.
    internal static void ReplaceWithBackup(string path, ReadOnlySpan<byte> bytes, string backup) =>
        WriteCore(path, bytes, flushToDisk: true, overwrite: true, backup: backup);

    private static void WriteCore(
        string path,
        ReadOnlySpan<byte> bytes,
        bool flushToDisk,
        bool overwrite,
        string? backup = null
    )
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        // The temporary file must remain on the same volume as its destination.
        // Keep the temporary component short even when the target already uses
        // most of the filesystem's per-component filename limit.
        var temporary = Path.Combine(directory, $".atomic-{Guid.NewGuid():N}.tmp");
        bool temporaryCreated = false;
        try
        {
            using (
                var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            )
            {
                temporaryCreated = true;
                stream.Write(bytes);
                if (flushToDisk)
                {
                    stream.Flush(flushToDisk: true);
                }
            }
            if (backup != null)
                File.Replace(temporary, path, backup);
            else
                File.Move(temporary, path, overwrite);
            // A successful rename consumed the temporary file. Only clean up failed writes.
            temporaryCreated = false;
        }
        finally
        {
            try
            {
                if (temporaryCreated)
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Cleanup must never replace the original write/rename exception.
                try
                {
                    Trace.TraceError(
                        $"Temporary file cleanup failed ({error.GetType().Name}, 0x{error.HResult:X8})."
                    );
                }
                catch (Exception)
                {
                    // A custom trace listener must not change the write result either.
                }
            }
        }
    }
}
