using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

/// <summary>Windows x64 native ABI. Wrapper and returned string lifetimes: process.</summary>
public static unsafe partial class Native
{
    internal static FixRuntime Runtime = null!;
    private static readonly object SynchronizationRoot = new();
    private static readonly Dictionary<string, nint> InternedStrings = new(StringComparer.Ordinal);
    internal const int MaximumInternedStrings = 4096;
    private static nint steamClientHandle;
    private static readonly object ErrorSync = new();
    private static string? lastErrorMessage;

    [ThreadStatic]
    private static nint scratchUtf8;

    [ThreadStatic]
    private static int scratchUtf8Capacity;

    // Errors land in RAM ( for SteamShim_LastError ) and additionally in the
    // debug log when SHIM_DEBUG_LOG is set - so the cause remains traceable
    // even after the game has ended.
    internal static void RecordError(Exception error)
    {
        // The error state is process-wide: a failure on the bootstrap worker
        // must be visible to SteamShim_LastError on the loader/game thread.
        lock (ErrorSync)
            lastErrorMessage = error.Message;
        DebugLog($"ERROR: {error.GetType().Name}: {error.Message}\n{error.StackTrace}");
    }

    internal static string ReadLastError()
    {
        lock (ErrorSync)
            return lastErrorMessage ?? "";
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

    // Interned strings live for the process lifetime. Use this only for data
    // from a closed set ( constants, configuration, bounded schema values );
    // dynamic per-call values use GetScratchUtf8Pointer instead.
    internal static nint GetUtf8Pointer(string value)
    {
        lock (SynchronizationRoot)
        {
            if (!InternedStrings.TryGetValue(value, out var pointer))
            {
                if (InternedStrings.Count >= MaximumInternedStrings)
                {
                    // The intern table is for the closed set of static strings.
                    // Once it is full, further values use the per-thread scratch
                    // buffer so a dynamic caller can never grow process memory
                    // without bound.
                    return GetScratchUtf8Pointer(value);
                }
                InternedStrings[value] = pointer = Marshal.StringToCoTaskMemUTF8(value);
            }

            return pointer;
        }
    }

    internal static int InternedStringCount
    {
        get
        {
            lock (SynchronizationRoot)
                return InternedStrings.Count;
        }
    }

    // Reusable per-thread native buffer for dynamic string returns ( file
    // names, leaderboard names, last error ). The pointer is valid until the
    // next call on the same thread, so the cache cannot grow without bound.
    internal static nint GetScratchUtf8Pointer(string value)
    {
        var required = Encoding.UTF8.GetByteCount(value) + 1;
        if (scratchUtf8 == 0 || scratchUtf8Capacity < required)
        {
            var capacity = Math.Max(required, 256);
            var buffer = (nint)NativeMemory.Alloc((nuint)capacity);
            if (scratchUtf8 != 0)
                NativeMemory.Free((void*)scratchUtf8);
            scratchUtf8 = buffer;
            scratchUtf8Capacity = capacity;
        }
        var length = Encoding.UTF8.GetBytes(value, new Span<byte>((void*)scratchUtf8, scratchUtf8Capacity));
        ((byte*)scratchUtf8)[length] = 0;
        return scratchUtf8;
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
