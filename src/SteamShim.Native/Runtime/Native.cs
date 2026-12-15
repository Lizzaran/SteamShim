using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

/// <summary>Windows x64 native ABI. Wrapper and returned string lifetimes: process.</summary>
public static unsafe partial class Native
{
    internal static FixRuntime Runtime = null!;
    private static readonly object SynchronizationRoot = new();
    private static readonly Dictionary<string, nint> InternedStrings = new(StringComparer.Ordinal);
    private static nint steamClientHandle;

    [ThreadStatic]
    private static string? lastErrorMessage;

    // Errors land in RAM ( for SteamShim_LastError ) and additionally in the
    // debug log when SHIM_DEBUG_LOG is set - so the cause remains traceable
    // even after the game has ended.
    internal static void RecordError(Exception error)
    {
        lastErrorMessage = error.Message;
        DebugLog($"ERROR: {error.GetType().Name}: {error.Message}\n{error.StackTrace}");
    }

    // Call trace ( SHIM_TRACE=1 in addition to SHIM_DEBUG_LOG ): writes every
    // method that goes through the generated wrappers. Initialized once;
    // without the variable it is a single bool check per call.
    private static readonly bool traceEnabled = !string.IsNullOrEmpty(
        Environment.GetEnvironmentVariable("SHIM_TRACE")
    );

    internal static void TraceCall(string methodName)
    {
        if (traceEnabled)
        {
            DebugLog($"CALL {methodName}");
        }
    }

    internal static string ReadUtf8String(nint pointer) =>
        pointer == 0 ? "" : Marshal.PtrToStringUTF8(pointer) ?? "";

    internal static byte ToNativeBool(bool value) => value ? (byte)1 : (byte)0;

    internal static nint GetUtf8Pointer(string value)
    {
        lock (SynchronizationRoot)
        {
            if (!InternedStrings.TryGetValue(value, out var pointer))
            {
                InternedStrings[value] = pointer = Marshal.StringToCoTaskMemUTF8(value);
            }

            return pointer;
        }
    }

    internal static bool CopyUtf8String(string value, nint destination, int capacity)
    {
        if (destination == 0 || capacity <= 0)
        {
            return false;
        }

        var source = Encoding.UTF8.GetBytes(value);
        var count = Utf8Text.GetPrefixLength(source, capacity - 1);

        source.AsSpan(0, count).CopyTo(new Span<byte>((void*)destination, capacity));
        ((byte*)destination)[count] = 0;
        return count == source.Length;
    }
}
