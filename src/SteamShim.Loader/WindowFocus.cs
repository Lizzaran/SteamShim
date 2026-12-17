using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SteamShim.Loader;

/// <summary>
/// Brings the freshly started target window to the foreground. This is shared
/// by managed and standalone launches, so a directly started loader behaves like
/// a launcher start.
/// </summary>
internal static class WindowFocus
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);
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

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    internal static void Start(int pid)
    {
        var thread = new Thread(() => Focus(pid)) { IsBackground = true, Name = "SteamShim window focus" };
        thread.Start();
    }

    private static void Focus(int pid)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return;
                }
                process.Refresh();
                var window = process.MainWindowHandle;
                if (window != 0 && IsWindowVisible(window) && !IsIconic(window))
                {
                    if (TryActivate(window))
                    {
                        return;
                    }
                }
            }
            catch (Exception error)
                when (error
                        is ArgumentException
                            or InvalidOperationException
                            or System.ComponentModel.Win32Exception
                            or NotSupportedException
                )
            {
                return;
            }
            Thread.Sleep(PollInterval);
        }
    }

    private static bool TryActivate(nint window)
    {
        _ = BringWindowToTop(window);
        _ = SetForegroundWindow(window);
        if (GetForegroundWindow() == window)
        {
            return true;
        }

        var foreground = GetForegroundWindow();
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
            {
                _ = AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }
}
