namespace SteamShim;

public sealed record CallbackResult(ulong Handle, int CallbackId, byte[] Payload, bool Failed);

/// <summary>Local API handles: [1337, 20000]. Never reuses a live handle.</summary>
public sealed class CallbackDispatcher
{
    public const ulong FirstHandle = 1337;
    public const ulong LastHandle = 20000;
    private const string NoCallHandles = "All local API handles are exhausted";
    private const string NoOpaqueHandles = "All local handles are exhausted";
    private ulong nextHandle = FirstHandle;
    private readonly object syncRoot = new();

    // Reading or popping an event does not consume its separately addressable result.
    private readonly Dictionary<ulong, CallbackResult> completedResults = [];
    private readonly HashSet<ulong> reservedHandles = [];
    private readonly Stack<CallbackResult> pendingEvents = [];

    public static bool IsLocal(ulong handle) => handle is >= FirstHandle and <= LastHandle;

    public ulong Complete(int callbackId, ReadOnlySpan<byte> payload, bool failed = false)
    {
        var copy = payload.ToArray();
        lock (syncRoot)
        {
            var handle = FindAvailableHandle(NoCallHandles);
            return Publish(new CallbackResult(handle, callbackId, copy, failed));
        }
    }

    public ulong CompleteWithHandle(int callbackId, Func<ulong, byte[]> payload, bool failed = false)
    {
        lock (syncRoot)
        {
            var handle = FindAvailableHandle(NoCallHandles);
            // A factory may reenter and wrap the entire handle range. Reserve its
            // handle until it returns, without publishing an incomplete event.
            reservedHandles.Add(handle);
            try
            {
                return Publish(new CallbackResult(handle, callbackId, payload(handle), failed));
            }
            finally
            {
                reservedHandles.Remove(handle);
            }
        }
    }

    // Both indexes must see the same object while the caller holds syncRoot.
    private ulong Publish(CallbackResult result)
    {
        completedResults.Add(result.Handle, result);
        pendingEvents.Push(result);
        return result.Handle;
    }

    public bool IsCompleted(ulong handle, out bool failed)
    {
        lock (syncRoot)
        {
            if (!completedResults.TryGetValue(handle, out var result))
            {
                failed = true;
                return false;
            }

            failed = result.Failed;
            return true;
        }
    }

    public bool TryGet(ulong handle, int expectedId, Span<byte> destination, out bool failed)
    {
        lock (syncRoot)
        {
            failed = true;
            if (
                !completedResults.TryGetValue(handle, out var result)
                || result.CallbackId != expectedId
                || destination.Length != result.Payload.Length
            )
            {
                return false;
            }

            result.Payload.CopyTo(destination);
            failed = result.Failed;
            return true;
        }
    }

    public bool TryDequeue(out CallbackResult? result)
    {
        lock (syncRoot)
        {
            return pendingEvents.TryPop(out result);
        }
    }

    public void AddEvent(int callbackId, ReadOnlySpan<byte> payload)
    {
        lock (syncRoot)
        {
            pendingEvents.Push(new(0, callbackId, payload.ToArray(), false));
        }
    }

    public ulong AllocateOpaque()
    {
        lock (syncRoot)
        {
            var handle = FindAvailableHandle(NoOpaqueHandles);
            reservedHandles.Add(handle);
            return handle;
        }
    }

    /// <summary>
    /// Releases a completed result or reserved handle so its slot can be
    /// reused. Consumers call this when the owning object is destroyed (
    /// e.g. Inventory DestroyResult ): without it, long-running sessions
    /// exhaust the fixed [1337, 20000] range.
    /// </summary>
    public void Forget(ulong handle)
    {
        lock (syncRoot)
        {
            completedResults.Remove(handle);
            reservedHandles.Remove(handle);
        }
    }

    // Called while holding syncRoot. It deliberately does not reserve the handle.
    private ulong FindAvailableHandle(string exhaustionMessage)
    {
        const ulong handleCount = LastHandle - FirstHandle + 1;
        if ((ulong)(completedResults.Count + reservedHandles.Count) >= handleCount)
        {
            throw new InvalidOperationException(exhaustionMessage);
        }

        for (ulong attempt = 0; attempt < handleCount; attempt++)
        {
            var handle = nextHandle;
            nextHandle = nextHandle == LastHandle ? FirstHandle : nextHandle + 1;
            if (!completedResults.ContainsKey(handle) && !reservedHandles.Contains(handle))
            {
                return handle;
            }
        }

        throw new InvalidOperationException(exhaustionMessage);
    }
}
