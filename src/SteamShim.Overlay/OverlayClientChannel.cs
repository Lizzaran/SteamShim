using System.Text;

namespace SteamShim.Overlay;

/// <summary>
/// Explicit in-process channel for the authenticated original-client path.
/// Native passes the path through the unnamed
/// <c>SteamShimOverlay_SetAuthenticatedClient</c> export; the value is never
/// read from, or written to, the process environment or any named object.
/// </summary>
internal static class OverlayClientChannel
{
    // Native resolves paths with GetModuleFileNameW ( up to 32768 UTF-16 code
    // units ). UTF-8 uses at most three bytes per UTF-16 code unit.
    internal const int MaxPathBytes = 3 * 32768;

    private static readonly object Gate = new();
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );
    private static string authenticatedClientPath = "";

    internal static string? Read()
    {
        lock (Gate)
        {
            return authenticatedClientPath.Length == 0 ? null : authenticatedClientPath;
        }
    }

    /// <summary>
    /// Stores a UTF-8 encoded, drive-qualified local client path. A length of
    /// zero clears the channel. Returns false for a null/negative/excessively
    /// long buffer, invalid UTF-8, an embedded NUL, or a non-local path; a
    /// rejected update keeps the previously accepted path.
    /// </summary>
    internal static unsafe bool TrySet(nint path, int length)
    {
        if (length == 0)
        {
            lock (Gate)
            {
                authenticatedClientPath = "";
            }
            return true;
        }
        if (path == 0 || length < 0 || length > MaxPathBytes)
        {
            return false;
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(new ReadOnlySpan<byte>((void*)path, length));
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (text.Length == 0 || text.IndexOf('\0') >= 0)
        {
            return false;
        }

        // Accept the extended local prefix Native can produce; the overlay
        // compares canonical local paths and does not need the prefix.
        if (
            text.StartsWith(@"\\?\", StringComparison.Ordinal)
            || text.StartsWith(@"\\.\", StringComparison.Ordinal)
        )
        {
            if (text.Length <= 4)
            {
                return false;
            }
            text = text[4..];
        }

        if (!OverlayInstallation.IsLocalPath(text))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (!OverlayInstallation.IsLocalPath(full))
        {
            return false;
        }

        lock (Gate)
        {
            authenticatedClientPath = full;
        }
        return true;
    }
}
