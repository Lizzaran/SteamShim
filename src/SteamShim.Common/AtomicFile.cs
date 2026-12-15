using System.Diagnostics;

namespace SteamShim;

public static class AtomicFile
{
    public static void Write(string path, ReadOnlySpan<byte> bytes) => Write(path, bytes, flushToDisk: false);

    // Flushes file content before replacing the destination. This does not make
    // multiple files a transaction or guarantee persistence of directory metadata.
    public static void Write(string path, ReadOnlySpan<byte> bytes, bool flushToDisk)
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
            File.Move(temporary, path, overwrite: true);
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
