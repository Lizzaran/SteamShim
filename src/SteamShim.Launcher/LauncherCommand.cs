using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Launcher;

/// <summary>
/// Command-line contract shared by desktop shortcuts and the running launcher.
/// A shortcut never points at a game or a mode-specific loader: it asks the
/// launcher to resolve the current profile and launch the game by its ID.
/// </summary>
internal static class LauncherCommand
{
    internal const string PlayOption = "--play";

    internal static string PlayArguments(long gameId) =>
        PlayOption + "=" + gameId.ToString(CultureInfo.InvariantCulture);

    internal static bool TryParsePlay(string[] args, out long gameId)
    {
        gameId = 0;
        string value;
        if (args.Length == 1 && args[0].StartsWith(PlayOption + "=", StringComparison.Ordinal))
            value = args[0][(PlayOption.Length + 1)..];
        else if (args.Length == 2 && args[0] == PlayOption)
            value = args[1];
        else
            return false;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out gameId)
            && gameId > 0;
    }

    internal static string ServerPipeName() => Identity("pipe");

    internal static string PresenceName(string pipeName) => pipeName + ".server";

    private static NamedWaitHandleOptions HandleOptions =>
        new() { CurrentUserOnly = true, CurrentSessionOnly = true };

    internal static string CurrentLauncherPath()
    {
        var current = Environment.ProcessPath;
        if (
            current != null
            && Path.GetFileName(current).Equals("SteamShim.Launcher.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(current)
        )
            return Path.GetFullPath(current);

        var beside = Path.Combine(AppContext.BaseDirectory, "SteamShim.Launcher.exe");
        if (File.Exists(beside))
            return Path.GetFullPath(beside);
        if (
            current != null
            && current.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !Path.GetFileName(current).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            && File.Exists(current)
        )
            return Path.GetFullPath(current);
        throw new FileNotFoundException(
            "The launcher executable could not be found beside this application.",
            beside
        );
    }

    private static string Identity(string kind)
    {
        var session = Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture);
        var material = $"SteamShim.Launcher.{kind}.v1|{Environment.UserName}|{session}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "SteamShim.Launcher." + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Hands a play request to the launcher window when one is already open.
    /// Returns false when no listening launcher is available.
    /// </summary>
    internal static bool TrySendPlay(long gameId, string? pipeName = null, TimeSpan? timeout = null)
    {
        var name = pipeName ?? ServerPipeName();
        if (!IsServerRunning(name))
            return false;
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out);
            client.Connect(
                (int)Math.Clamp((timeout ?? TimeSpan.FromSeconds(2)).TotalMilliseconds, 1, int.MaxValue)
            );
            using var writer = new StreamWriter(
                client,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 64,
                leaveOpen: false
            );
            writer.WriteLine(gameId.ToString(CultureInfo.InvariantCulture));
            writer.Flush();
            return true;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or TimeoutException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or PlatformNotSupportedException
            )
        {
            return false;
        }
    }

    private static bool IsServerRunning(string pipeName)
    {
        try
        {
            using var presence = Mutex.OpenExisting(PresenceName(pipeName), HandleOptions);
            return true;
        }
        catch (Exception error)
            when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint window, string text, string title, uint type);

    internal static void ShowLaunchError(string message, string title = "Cannot launch game") =>
        _ = MessageBoxW(0, message, title, 0x10);
}
