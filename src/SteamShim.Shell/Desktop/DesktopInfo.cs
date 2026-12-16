using SteamShim.Shell.ViewModels;

namespace SteamShim.Shell.Desktop;

public static class DesktopInfo
{
    internal static string BuildId { get; private set; } = "development";
    public static string Version { get; private set; } = "Dev";

    internal static void Initialize(string version, string buildId, bool check)
    {
        Version = "v" + version;
        BuildId = buildId;
        LogToDisk = !check;
    }

    public static string Label => Version + "  ·  " + BuildId[..8];
    public static string Details => $"Build {BuildId}\nWindows x64";
    internal static bool LogToDisk { get; private set; }
    private static readonly object LogGate = new();

    // Keep diagnostic details separate from the user-facing message. No dialogs after shutdown.
    internal static async Task ReportAsync(
        IDialogs dialogs,
        string operation,
        string title,
        Exception error,
        CancellationToken stopping = default
    )
    {
        Record(operation, error);
        if (stopping.IsCancellationRequested || error is OperationCanceledException)
            return;
        try
        {
            await dialogs.ShowError(title, error.Message);
        }
        catch (Exception dialogError)
        {
            // The owner may already be closing. Do not start another dialog from an error handler.
            Record("error-dialog", dialogError);
        }
    }

    // Do not store paths, query strings, user data or exception messages.
    internal static void Record(string operation, Exception error)
    {
        if (!LogToDisk || error is OperationCanceledException)
            return;
        var line =
            $"{DateTime.UtcNow:O} {Label} {operation} {error.GetType().Name} 0x{error.HResult:X8}{Environment.NewLine}";
        try
        {
            lock (LogGate)
            {
                var folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SteamShim"
                );
                Directory.CreateDirectory(folder);
                var file = new FileInfo(Path.Combine(folder, "desktop.log"));
                if (file.Exists && file.Length > 256 * 1024)
                    File.WriteAllText(file.FullName, line);
                else
                    File.AppendAllText(file.FullName, line);
            }
        }
        catch (Exception problem)
            when (problem is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Diagnostics must not change the result of the original operation.
        }
    }
}
