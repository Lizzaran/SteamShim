namespace SteamShim.Loader;

internal sealed class Logger : IDisposable
{
    private StreamWriter? _file;
    private bool _fileDisabled;

    // Emit runs on the watch/debug loop AND on the background injection tasks
    // since the async-injection rework - the log sink must not interleave.
    private readonly object _sync = new();

    public Logger(bool verbose, bool quiet, string? logPath)
    {
        Verbose = verbose;
        Quiet = quiet;
        if (!string.IsNullOrEmpty(logPath))
        {
            try
            {
                // FileShare.ReadWrite: a delegated SIBLING loader logs into the
                // SAME file ( --log travels along via the INI/CLI ) - with the
                // default FileShare.Read the second open would fail silently.
                // Lines interleave; every loader prefixes its own timestamp.
                _file = new StreamWriter(
                    new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)
                )
                {
                    AutoFlush = true,
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SteamShim.Loader] Log file not writable: " + ex.Message);
            }
        }
    }

    public bool Verbose { get; }

    public bool Quiet { get; }

    public bool ConsoleOut { get; set; } = true;

    public void Info(string msg)
    {
        if (!Quiet)
        {
            Emit("INFO", msg);
        }
    }

    public void Warn(string msg) => Emit("WARN", msg);

    public void Error(string msg) => Emit("ERROR", msg);

    public void Detail(string msg)
    {
        if (Verbose && !Quiet)
        {
            Emit("DET", msg);
        }
    }

    private void Emit(string level, string msg)
    {
        string line = $"[SteamShim.Loader {DateTime.Now:HH:mm:ss}] {level, -6} {msg}";
        lock (_sync)
        {
            if (ConsoleOut)
            {
                try
                {
                    Console.WriteLine(line);
                }
                catch
                {
                    // The console may be absent or already detached.
                }
            }
            if (!_fileDisabled && _file is not null)
            {
                try
                {
                    _file.WriteLine(line);
                }
                catch (Exception error)
                {
                    // A log sink that fails while running ( disk full, removed
                    // volume ) must never abort the start/injection control flow.
                    _fileDisabled = true;
                    try
                    {
                        _file.Dispose();
                    }
                    catch
                    {
                        // Ignore cleanup failures of the broken sink.
                    }
                    _file = null;
                    try
                    {
                        Console.Error.WriteLine("[SteamShim.Loader] Log file write failed: " + error.Message);
                    }
                    catch
                    {
                        // The console may be gone as well.
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _file?.Dispose();
        }
        catch
        {
            // Never let a failing log sink mask the real exit code.
        }
    }
}
