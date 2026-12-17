namespace SteamShim;

public sealed record CallbackResult(ulong Handle, int CallbackId, byte[] Payload, bool Failed);

/// <summary>Local API handles: [1337, 20000]. Never reuses a live handle.</summary>
public sealed class CallbackDispatcher
{
    public const ulong FirstHandle = 1337;
    public const ulong LastHandle = 20000;

    // Handle-less events bypass the handle pool. Keep their number bounded so a
    // game that triggers notifications without draining the callback pump
    // cannot grow memory without limit. Repeated identical notifications are
    // collapsed; beyond the cap the oldest handle-less event is dropped.
    internal const int MaximumHandlelessEvents = 16384;
    private const string NoCallHandles = "All local API handles are exhausted";
    private const string NoOpaqueHandles = "All local handles are exhausted";
    private ulong nextHandle = FirstHandle;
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
    private readonly Dictionary<ulong, bool> transfers = [];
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
                var handle = dispatcher.FindAvailableHandle(NoCallHandles);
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
            transfers.Add(handle, false);
            return handle;
        }
    }

    internal void EndTransfer(ulong handle)
    {
        lock (syncRoot)
        {
            if (transfers.Remove(handle, out var headerRead) && headerRead)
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
            if (transfers.ContainsKey(handle))
                transfers[handle] = true;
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
                first.Value = first.Value with
                {
                    Result = result with { Payload = result.Payload.ToArray() },
                };
            pendingEvents.RemoveFirst();
            first.Value.Owner?.UnlinkEvent(first);
            return true;
        }
    }

    public void AddEvent(int callbackId, ReadOnlySpan<byte> payload)
    {
        lock (syncRoot)
        {
            var last = pendingEvents.Last;
            if (
                last != null
                && last.Value.Owner == null
                && last.Value.Result.Handle == 0
                && last.Value.Result.CallbackId == callbackId
                && last.Value.Result.Payload.AsSpan().SequenceEqual(payload)
            )
            {
                return;
            }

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
            var handle = FindAvailableHandle(NoOpaqueHandles);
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
    private ulong FindAvailableHandle(string exhaustionMessage)
    {
        const ulong handleCount = LastHandle - FirstHandle + 1;
        if (
            (ulong)(completedResults.Count - readResults.Count + reservedHandles.Count + building.Count)
            >= handleCount
        )
        {
            throw new InvalidOperationException(exhaustionMessage);
        }

        for (ulong attempt = 0; attempt < handleCount; attempt++)
        {
            var handle = nextHandle;
            nextHandle = nextHandle == LastHandle ? FirstHandle : nextHandle + 1;
            if (readResults.Contains(handle))
                Forget(handle);
            if (
                !completedResults.ContainsKey(handle)
                && !reservedHandles.ContainsKey(handle)
                && !building.Contains(handle)
            )
            {
                return handle;
            }
        }

        throw new InvalidOperationException(exhaustionMessage);
    }
}
