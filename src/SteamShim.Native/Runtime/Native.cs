using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

/// <summary>Windows x64 native ABI. Wrapper and returned string lifetimes: process.</summary>
public static unsafe partial class Native
{
    // Volatile: Runtime is published outside SynchronizationRoot ( R4-N-02 )
    // and read by Wrap/CreateInterface on other threads. The volatile access
    // makes the fully constructed runtime's fields visible with the reference.
    internal static volatile FixRuntime Runtime = null!;
    private static readonly object SynchronizationRoot = new();
    private static readonly Dictionary<string, nint> InternedStrings = new(StringComparer.Ordinal);

    /// <summary>
    /// Test seam for the R3-N-02 lock discipline: invoked immediately before
    /// an operation that may take the Windows loader lock ( LoadLibrary,
    /// GetModuleHandle, cloak wait ... ). The native tests assert with it that
    /// SynchronizationRoot is NOT held at that moment. Production never sets
    /// it. It must never be used to change behavior, only to observe.
    /// </summary>
    internal static Action<string>? LoaderLockProbe { get; set; }
    internal const int MaximumInternedStrings = 4096;
    private const int ScratchChannelCount = 9;
    private static int scratchAllocationCount;
    private static nint steamClientHandle;
    private static readonly object ErrorSync = new();
    private static string? lastErrorMessage;

    // Native strings returned from APIs must not alias each other. Each API
    // purpose has its own per-thread buffer ( file name, leaderboard name,
    // persona, stats/schema, error text, fallback ); a call to one API can
    // therefore never overwrite the string another API returned earlier on
    // the same thread. GetAchievementName and GetAchievementDisplayAttribute
    // are two distinct APIs whose returned "const char *" callers commonly
    // hold across a call to the other one, so they have separate channels
    // ( StatsSchema is kept for schema strings that are not one of those two ).
    internal enum ScratchChannel
    {
        Generic = 0,
        FileName = 1,
        LeaderboardName = 2,
        PersonaName = 3,
        StatsSchema = 4,
        LastError = 5,
        StaticOverflow = 6,
        AchievementName = 7,
        AchievementDisplayAttribute = 8,
    }

    [ThreadStatic]
    private static ThreadScratch? threadScratch;

    /// <summary>
    /// Per-thread native string storage. The finalizer frees every allocation
    /// when the thread exits and the holder becomes unreachable, so thread
    /// churn cannot leak native buffers. The overflow dictionary keeps
    /// intern-table overflow values ( static/config strings ) stable and
    /// distinct; it is bounded per thread.
    /// </summary>
    private sealed class ThreadScratch
    {
        private const int OverflowByteLimit = 64 * 1024;
        private const int OverflowEntryLimit = 512;
        private readonly nint[] channelBuffers = new nint[ScratchChannelCount];
        private readonly int[] channelCapacities = new int[ScratchChannelCount];
        private readonly Dictionary<string, nint> stableOverflow = new(StringComparer.Ordinal);
        private long stableOverflowBytes;
        private int released;

        ~ThreadScratch()
        {
            Release();
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            for (int channel = 0; channel < channelBuffers.Length; channel++)
            {
                if (channelBuffers[channel] != 0)
                {
                    NativeMemory.Free((void*)channelBuffers[channel]);
                    channelBuffers[channel] = 0;
                    Interlocked.Decrement(ref scratchAllocationCount);
                }
            }

            foreach (var pointer in stableOverflow.Values)
            {
                NativeMemory.Free((void*)pointer);
                Interlocked.Decrement(ref scratchAllocationCount);
            }
            stableOverflow.Clear();
            stableOverflowBytes = 0;
        }

        internal nint GetScratch(string value, ScratchChannel channel)
        {
            var index = (int)channel;
            if ((uint)index >= ScratchChannelCount)
            {
                index = (int)ScratchChannel.Generic;
            }

            var required = Encoding.UTF8.GetByteCount(value) + 1;
            if (channelBuffers[index] == 0 || channelCapacities[index] < required)
            {
                var capacity = Math.Max(required, 256);
                var buffer = (nint)NativeMemory.Alloc((nuint)capacity);
                if (channelBuffers[index] != 0)
                {
                    NativeMemory.Free((void*)channelBuffers[index]);
                    Interlocked.Decrement(ref scratchAllocationCount);
                }
                Interlocked.Increment(ref scratchAllocationCount);
                channelBuffers[index] = buffer;
                channelCapacities[index] = capacity;
            }

            var length = Encoding.UTF8.GetBytes(
                value,
                new Span<byte>((void*)channelBuffers[index], channelCapacities[index])
            );
            ((byte*)channelBuffers[index])[length] = 0;
            return channelBuffers[index];
        }

        internal nint GetStableOverflow(string value)
        {
            if (stableOverflow.TryGetValue(value, out var existing))
            {
                return existing;
            }

            var required = Encoding.UTF8.GetByteCount(value) + 1;
            if (
                stableOverflow.Count >= OverflowEntryLimit
                || stableOverflowBytes + required > OverflowByteLimit
            )
            {
                // Last resort after 64 KiB / 512 unique overflow strings on one
                // thread: a dedicated channel, never the shared generic one.
                return GetScratch(value, ScratchChannel.StaticOverflow);
            }

            var buffer = (nint)NativeMemory.Alloc((nuint)required);
            var length = Encoding.UTF8.GetBytes(value, new Span<byte>((void*)buffer, required));
            ((byte*)buffer)[length] = 0;
            Interlocked.Increment(ref scratchAllocationCount);
            stableOverflow[value] = buffer;
            stableOverflowBytes += required;
            return buffer;
        }
    }

    private static ThreadScratch Scratch => threadScratch ??= new ThreadScratch();

    internal static int LiveScratchAllocationCount => Volatile.Read(ref scratchAllocationCount);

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
                    // Once it is full, further ( static/config ) values go into
                    // a bounded per-thread overflow arena: distinct native
                    // buffers, stable across scratch calls and freed at thread
                    // exit - never the shared scratch buffer.
                    return Scratch.GetStableOverflow(value);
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

    // Reusable per-thread native buffers for dynamic string returns. The
    // pointer is valid until the next call on the same thread for the SAME
    // channel; calls to other APIs/channels do not overwrite it.
    internal static nint GetScratchUtf8Pointer(string value) =>
        GetScratchUtf8Pointer(value, ScratchChannel.Generic);

    internal static nint GetScratchUtf8Pointer(string value, ScratchChannel channel) =>
        Scratch.GetScratch(value, channel);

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
