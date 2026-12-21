namespace SteamShim;

public sealed record CallbackResult(ulong Handle, int CallbackId, byte[] Payload, bool Failed);

/// <summary>
/// Local API call and opaque handles. API call handles use a tagged 64-bit
/// space and are classified by live registry membership; APIs whose handle
/// type is 32-bit ( inventory results and leaderboard ids ) keep the compact
/// [FirstOpaqueHandle, LastOpaqueHandle] space. A live handle is never reused.
/// </summary>
public sealed class CallbackDispatcher
{
    public const ulong FirstOpaqueHandle = 1337;
    public const ulong LastOpaqueHandle = 20000;

    // The low 32 bits stay outside the compact opaque range, so even buggy
    // game code that truncates a SteamAPICall_t cannot collide with an
    // inventory/leaderboard handle.
    public const ulong FirstCallHandle = 0x5353484900010000UL + FirstOpaqueHandle;
    public const ulong LastCallHandle = 0x5353484900010000UL + LastOpaqueHandle;

    // Handle-less events bypass the handle pool. Keep their number bounded so a
    // game that triggers notifications without draining the callback pump
    // cannot grow memory without limit. Every event is queued in order; beyond
    // the cap the oldest handle-less event is dropped.
    internal const int MaximumHandlelessEvents = 16384;
    private const string NoCallHandles = "All local API handles are exhausted";
    private const string NoOpaqueHandles = "All local handles are exhausted";
    private ulong nextHandle = FirstOpaqueHandle;
    private ulong nextCallHandle = FirstCallHandle;
    private readonly object syncRoot = new();
    private int handlelessEvents;
    private long droppedHandlelessEvents;

    // A successful result read allows recycling on wraparound, never before.
    // Keep an index into the FIFO so polling consumers cannot leave stale
    // notifications for a handle that has since been reused.
    internal readonly record struct Notification(CallbackResult Result, Group? Owner = null);

    private readonly Dictionary<ulong, LinkedListNode<Notification>> completedResults = [];
    private readonly HashSet<ulong> readResults = [];
    private readonly Dictionary<ulong, Group?> reservedHandles = [];
    private readonly HashSet<ulong> building = [];

    // A transfer can finish before or after its header is read.
    [Flags]
    private enum TransferState
    {
        Pending = 0,
        HeaderRead = 1,
        Delivered = 2,
    }

    private readonly Dictionary<ulong, TransferState> transfers = [];
    private readonly LinkedList<Notification> pendingEvents = [];

    // A query or inventory result owns its events, even when the numeric handles wrap.
    // All group state is protected by the dispatcher's existing lock.
    internal sealed class Group(CallbackDispatcher dispatcher)
    {
        internal CallbackDispatcher Dispatcher => dispatcher;
        private bool closed;
        private HashSet<ulong>? calls;
        private HashSet<LinkedListNode<Notification>>? events;
        private ulong reservation;

        internal ulong Reserve()
        {
            lock (dispatcher.syncRoot)
            {
                if (closed || reservation != 0)
                    throw new InvalidOperationException("The reservation is no longer available.");
                return reservation = dispatcher.AllocateOpaque(this);
            }
        }

        internal ulong Complete(int callbackId, ReadOnlySpan<byte> payload)
        {
            lock (dispatcher.syncRoot)
            {
                if (closed)
                    return 0;
                var handle = dispatcher.FindAvailableCallHandle();
                dispatcher.Publish(new CallbackResult(handle, callbackId, payload.ToArray(), false), this);
                (calls ??= []).Add(handle);
                return handle;
            }
        }

        internal void Post(int callbackId, ReadOnlySpan<byte> payload)
        {
            lock (dispatcher.syncRoot)
            {
                if (closed)
                    return;
                var result = new CallbackResult(0, callbackId, payload.ToArray(), false);
                (events ??= []).Add(dispatcher.EnqueueHandlelessLocked(new Notification(result, this)));
            }
        }

        internal void UnlinkCall(ulong handle) => calls?.Remove(handle);

        internal void UnlinkEvent(LinkedListNode<Notification> node) => events?.Remove(node);

        internal void Close()
        {
            lock (dispatcher.syncRoot)
            {
                if (closed)
                    return;
                closed = true;
                if (reservation != 0)
                    dispatcher.reservedHandles.Remove(reservation);
                if (events != null)
                    foreach (var node in events)
                    {
                        dispatcher.pendingEvents.Remove(node);
                        dispatcher.handlelessEvents--;
                    }
                if (calls != null)
                    foreach (var handle in calls.ToArray())
                        dispatcher.Forget(handle);
                events = null;
                calls = null;
            }
        }
    }

    public static bool IsLocalOpaque(ulong handle) => handle is >= FirstOpaqueHandle and <= LastOpaqueHandle;

    /// <summary>
    /// True only for API call handles currently owned by this dispatcher.
    /// The numeric range of a SteamAPICall_t is opaque, so a real client
    /// handle that happens to look local must still be forwarded.
    /// </summary>
    internal bool IsLocalCall(ulong handle)
    {
        lock (syncRoot)
            return completedResults.ContainsKey(handle) || building.Contains(handle);
    }

    /// <summary>
    /// Reports a local API call handle without asking the real client.
    /// Successful calls are k_ESteamAPICallFailureNone; failed local I/O
    /// operations use k_ESteamAPICallFailureNetworkFailure (1), the closest
    /// available failure value, while their CallbackResult flag still carries
    /// the precise completed/failed state.
    /// </summary>
    internal bool TryGetCallFailureReason(ulong handle, out int failureReason)
    {
        lock (syncRoot)
        {
            if (completedResults.TryGetValue(handle, out var completed))
            {
                failureReason = completed.Value.Result.Failed
                    ? 1 // k_ESteamAPICallFailureNetworkFailure
                    : -1; // k_ESteamAPICallFailureNone
                return true;
            }

            if (building.Contains(handle))
            {
                failureReason = -1; // k_ESteamAPICallFailureNone
                return true;
            }
        }

        failureReason = 2; // k_ESteamAPICallFailureInvalidHandle
        return false;
    }

    public ulong Complete(int callbackId, ReadOnlySpan<byte> payload, bool failed = false)
    {
        var copy = payload.ToArray();
        lock (syncRoot)
        {
            var handle = FindAvailableCallHandle();
            return Publish(new CallbackResult(handle, callbackId, copy, failed));
        }
    }

    public ulong CompleteWithHandle(int callbackId, Func<ulong, byte[]> payload, bool failed = false)
    {
        lock (syncRoot)
        {
            var handle = FindAvailableCallHandle();
            // A factory may reenter and wrap the entire handle range. Reserve its
            // handle until it returns, without publishing an incomplete event.
            building.Add(handle);
            try
            {
                return Publish(new CallbackResult(handle, callbackId, payload(handle), failed));
            }
            finally
            {
                building.Remove(handle);
            }
        }
    }

    // A read callback reports the byte count first. Until the separate buffer
    // transfer is consumed its handle must remain live even after TryGet.
    internal ulong CompleteWithTransfer(int callbackId, Func<ulong, byte[]> payload)
    {
        lock (syncRoot)
        {
            var handle = CompleteWithHandle(callbackId, payload);
            transfers.Add(handle, TransferState.Pending);
            return handle;
        }
    }

    internal void EndTransfer(ulong handle)
    {
        lock (syncRoot)
        {
            if (
                transfers.Remove(handle, out var state)
                && (state & (TransferState.HeaderRead | TransferState.Delivered)) != 0
            )
                readResults.Add(handle);
        }
    }

    // Both indexes must see the same object while the caller holds syncRoot.
    private ulong Publish(CallbackResult result, Group? owner = null)
    {
        completedResults.Add(result.Handle, pendingEvents.AddLast(new Notification(result, owner)));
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

            failed = result.Value.Result.Failed;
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
                || result.Value.Result.CallbackId != expectedId
                || destination.Length != result.Value.Result.Payload.Length
            )
            {
                return false;
            }

            result.Value.Result.Payload.CopyTo(destination);
            if (transfers.TryGetValue(handle, out var transfer))
                transfers[handle] = transfer | TransferState.HeaderRead;
            else
                readResults.Add(handle);
            failed = result.Value.Result.Failed;
            return true;
        }
    }

    /// <summary>
    /// Transfers the event buffer to the caller. Factory buffers keep their identity until
    /// dequeue. Subsequent TryGet calls read an independent snapshot of the completed result.
    /// </summary>
    public bool TryDequeue(out CallbackResult? result)
    {
        lock (syncRoot)
        {
            var first = pendingEvents.First;
            result = first?.Value.Result;
            if (first == null)
                return false;
            if (result is { Handle: 0 })
                handlelessEvents--;

            // completedResults retains this node after it leaves the queue.
            if (result is { Handle: not 0 })
            {
                if (transfers.TryGetValue(result.Handle, out var transfer))
                    transfers[result.Handle] = transfer | TransferState.Delivered;
                else
                    readResults.Add(result.Handle);
                first.Value = first.Value with
                {
                    Result = result with { Payload = result.Payload.ToArray() },
                };
            }
            pendingEvents.RemoveFirst();
            first.Value.Owner?.UnlinkEvent(first);
            return true;
        }
    }

    public void AddEvent(int callbackId, ReadOnlySpan<byte> payload)
    {
        lock (syncRoot)
        {
            EnqueueHandlelessLocked(
                new Notification(new CallbackResult(0, callbackId, payload.ToArray(), false))
            );
        }
    }

    // Called while holding syncRoot for any event without a call handle
    // ( AddEvent or Group.Post ). Both sources share one bound: beyond the
    // cap the oldest handle-less event is dropped and its owner unlinked.
    private LinkedListNode<Notification> EnqueueHandlelessLocked(Notification notification)
    {
        if (handlelessEvents >= MaximumHandlelessEvents)
        {
            if (EvictOldestHandlelessLocked())
                return pendingEvents.AddLast(notification);
            // Repair an inconsistent counter instead of growing without bound.
            handlelessEvents = 1;
            return pendingEvents.AddLast(notification);
        }
        handlelessEvents++;
        return pendingEvents.AddLast(notification);
    }

    private bool EvictOldestHandlelessLocked()
    {
        for (var node = pendingEvents.First; node != null; node = node.Next)
        {
            if (node.Value.Result.Handle != 0)
                continue;
            var owner = node.Value.Owner;
            pendingEvents.Remove(node);
            owner?.UnlinkEvent(node);
            droppedHandlelessEvents++;
            return true;
        }
        return false;
    }

    internal int PendingHandlelessEvents
    {
        get
        {
            lock (syncRoot)
                return handlelessEvents;
        }
    }

    internal long DroppedHandlelessEvents
    {
        get
        {
            lock (syncRoot)
                return droppedHandlelessEvents;
        }
    }

    public ulong AllocateOpaque() => AllocateOpaque(null);

    private ulong AllocateOpaque(Group? owner)
    {
        lock (syncRoot)
        {
            var handle = FindAvailableOpaqueHandle();
            reservedHandles.Add(handle, owner);
            return handle;
        }
    }

    /// <summary>
    /// Releases a completed result or an unowned reservation. Pending transfers
    /// and reservations owned by a group have their own completion operations.
    /// </summary>
    public void Forget(ulong handle)
    {
        lock (syncRoot)
        {
            if (transfers.ContainsKey(handle))
                return;
            if (completedResults.Remove(handle, out var node))
            {
                if (node.List != null)
                    pendingEvents.Remove(node);
                node.Value.Owner?.UnlinkCall(handle);
            }
            readResults.Remove(handle);
            if (reservedHandles.TryGetValue(handle, out var owner) && owner == null)
                reservedHandles.Remove(handle);
        }
    }

    // Called while holding syncRoot. It deliberately does not reserve the handle.
    private ulong FindAvailableCallHandle()
    {
        const ulong handleCount = LastCallHandle - FirstCallHandle + 1;
        if ((ulong)(completedResults.Count - readResults.Count + building.Count) >= handleCount)
        {
            throw new InvalidOperationException(NoCallHandles);
        }

        for (ulong attempt = 0; attempt < handleCount; attempt++)
        {
            var handle = nextCallHandle;
            nextCallHandle = nextCallHandle == LastCallHandle ? FirstCallHandle : nextCallHandle + 1;
            if (readResults.Contains(handle))
                Forget(handle);
            if (!completedResults.ContainsKey(handle) && !building.Contains(handle))
            {
                return handle;
            }
        }

        throw new InvalidOperationException(NoCallHandles);
    }

    // Called while holding syncRoot. Opaque handles are the compact 32-bit
    // resource space and are independent of API call handles.
    private ulong FindAvailableOpaqueHandle()
    {
        const ulong handleCount = LastOpaqueHandle - FirstOpaqueHandle + 1;
        if ((ulong)reservedHandles.Count >= handleCount)
        {
            throw new InvalidOperationException(NoOpaqueHandles);
        }

        for (ulong attempt = 0; attempt < handleCount; attempt++)
        {
            var handle = nextHandle;
            nextHandle = nextHandle == LastOpaqueHandle ? FirstOpaqueHandle : nextHandle + 1;
            if (!reservedHandles.ContainsKey(handle))
            {
                return handle;
            }
        }

        throw new InvalidOperationException(NoOpaqueHandles);
    }
}
