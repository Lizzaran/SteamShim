using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Launcher.Library;

/// <summary>
/// Brings a freshly started game window to the foreground after the launcher's
/// Play button was used. Without a visible loader console the launcher keeps the
/// foreground, so the game would otherwise appear behind it. With ShowConsole
/// enabled the loader's console can take the foreground first; the helper
/// recognizes that console, reclaims the launcher, and only then activates the
/// game.
/// </summary>
internal static class GameWindowActivator
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachInput);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int count);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string path, StringBuilder shortPath, uint count);

    internal static async Task<bool> ActivateAsync(
        string gameFolder,
        string executable,
        DateTime startedAt,
        nint ownerWindow,
        string loaderPath,
        CancellationToken token
    )
    {
        if (string.IsNullOrWhiteSpace(gameFolder) || string.IsNullOrWhiteSpace(executable))
            return false;
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(
                Path.IsPathRooted(executable) ? executable : Path.Combine(gameFolder, executable)
            );
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        var processName = Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrEmpty(processName))
            return false;

        var recoveredConsoleFocus = false;
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
        {
            // Do not steal focus if the user already switched to another window.
            // The loader console we deliberately opened for ShowConsole is the
            // one exception: reclaim the launcher so the game can take over.
            if (ownerWindow != 0)
            {
                var foreground = GetForegroundWindow();
                if (foreground != ownerWindow)
                {
                    if (
                        !recoveredConsoleFocus
                        && IsOwnLoaderConsoleWindow(foreground, loaderPath)
                        && TryReclaimForeground(ownerWindow, foreground)
                    )
                    {
                        recoveredConsoleFocus = true;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
            foreach (var process in Process.GetProcessesByName(processName))
            {
                try
                {
                    if (process.StartTime.ToUniversalTime() < startedAt.AddSeconds(-2))
                        continue;
                    process.Refresh();
                    var window = process.MainWindowHandle;
                    if (window == 0 || !IsWindowVisible(window) || IsIconic(window))
                        continue;
                    _ = BringWindowToTop(window);
                    _ = SetForegroundWindow(window);
                    if (GetForegroundWindow() == window)
                        return true;
                }
                catch (Exception error)
                    when (error
                            is InvalidOperationException
                                or Win32Exception
                                or NotSupportedException
                                or ArgumentException
                    )
                {
                    // The process may exit or deny inspection while starting.
                }
                finally
                {
                    process.Dispose();
                }
            }
            try
            {
                await Task.Delay(PollInterval, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    internal static bool IsLoaderConsoleTitle(string? title, string? loaderPath)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(loaderPath))
            return false;
        try
        {
            var fullPath = Path.GetFullPath(loaderPath);
            var fileName = Path.GetFileName(fullPath);
            if (fileName.Length == 0)
                return false;
            if (title.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (SuffixMatches(title, fullPath))
                return true;
            var shortPath = ShortPath(fullPath);
            return shortPath is not null && SuffixMatches(title, shortPath);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    private static bool SuffixMatches(string title, string path)
    {
        var fileName = Path.GetFileName(path);
        var directory = Path.GetFileName(Path.GetDirectoryName(path));
        if (fileName.Length == 0 || string.IsNullOrEmpty(directory))
            return false;
        var suffix = directory + Path.DirectorySeparatorChar + fileName;
        return title.Contains(suffix, StringComparison.OrdinalIgnoreCase)
            || title.Contains(suffix.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static string? ShortPath(string fullPath)
    {
        var buffer = new StringBuilder(1024);
        var length = GetShortPathName(fullPath, buffer, (uint)buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
    }

    private static bool IsOwnLoaderConsoleWindow(nint window, string loaderPath)
    {
        if (window == 0 || string.IsNullOrWhiteSpace(loaderPath))
            return false;
        var title = new StringBuilder(1024);
        _ = GetWindowText(window, title, title.Capacity);
        return IsLoaderConsoleTitle(title.ToString(), loaderPath);
    }

    private static bool TryReclaimForeground(nint window, nint foreground)
    {
        if (window == 0)
            return false;
        _ = BringWindowToTop(window);
        _ = SetForegroundWindow(window);
        if (GetForegroundWindow() == window)
            return true;

        // A launcher that has just lost the foreground to its own console is
        // not allowed to take it back with a plain SetForegroundWindow call.
        // Attaching to the current foreground thread lifts that restriction.
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached =
            foregroundThread != 0
            && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            _ = BringWindowToTop(window);
            _ = SetForegroundWindow(window);
            return GetForegroundWindow() == window;
        }
        finally
        {
            if (attached)
                _ = AttachThreadInput(currentThread, foregroundThread, false);
        }
    }
}
