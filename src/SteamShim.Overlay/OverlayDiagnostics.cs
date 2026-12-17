using System.Text;

namespace SteamShim.Overlay;

internal static class OverlayDiagnostics
{
    private const int MaximumCharacters = 512;

    [ThreadStatic]
    private static string? message;

    [ThreadStatic]
    private static string? cachedOperation;

    [ThreadStatic]
    private static OverlayResult cachedResult;

    [ThreadStatic]
    private static string? cachedResultMessage;

    internal static void Clear() => message = null;

    internal static void Report(string operation, OverlayResult result, Exception? error = null)
    {
        try
        {
            if (
                error is null
                && cachedOperation == operation
                && cachedResult == result
                && cachedResultMessage is { } cached
            )
            {
                message = cached;
                return;
            }
            var text =
                error is null ? $"{operation}: {result}."
                : error is System.ComponentModel.Win32Exception native
                    ? $"{operation}: {result} (Win32 {native.NativeErrorCode})."
                : $"{operation}: {result} ({error.GetType().Name}, 0x{error.HResult:X8}).";
            message = Truncate(text);
            if (error is null && operation.Length <= 64)
            {
                cachedOperation = operation;
                cachedResult = result;
                cachedResultMessage = message;
            }
        }
        catch (Exception)
        {
            // Even an allocation failure in diagnostics must not escape a native export.
            message = null;
        }
    }

    // Do not cut a surrogate pair in half: a dangling high surrogate would be
    // reported as U+FFFD by the UTF-8 rune encoder instead of a clean prefix.
    private static string Truncate(string text)
    {
        if (text.Length <= MaximumCharacters)
        {
            return text;
        }
        var length = MaximumCharacters;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }
        return text[..length];
    }

    internal static unsafe int Copy(nint buffer, int capacity)
    {
        if (capacity < 0 || (buffer == 0 && capacity != 0))
        {
            return -1;
        }
        var text = message ?? "";
        var required = Encoding.UTF8.GetByteCount(text) + 1;
        if (capacity == 0)
        {
            return required;
        }
        var destination = new Span<byte>((void*)buffer, capacity);
        int written = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > capacity - written - 1)
            {
                break;
            }
            written += rune.EncodeToUtf8(destination[written..]);
        }
        destination[written] = 0;
        return required;
    }
}
