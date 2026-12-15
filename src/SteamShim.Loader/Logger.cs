namespace SteamShim.Loader;

internal sealed class Logger : IDisposable
{
    private readonly StreamWriter? _file;

    public Logger(bool verbose, bool quiet, string? logPath)
    {
        Verbose = verbose;
        Quiet = quiet;
        if (!string.IsNullOrEmpty(logPath))
        {
            try
            {
                _file = new StreamWriter(logPath, append: true) { AutoFlush = true };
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
        if (ConsoleOut)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
                // The console may already be detached (--hidden).
            }
        }
        _file?.WriteLine(line);
    }

    public void Dispose() => _file?.Dispose();
}
