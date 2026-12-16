using SteamShim;

partial class Program
{
    static void TestCallbacks()
    {
        var dispatcher = new CallbackDispatcher();
        var handle = dispatcher.Complete(99, new byte[] { 1, 2 });
        Check(
            handle == 1337 && dispatcher.IsCompleted(handle, out var failed) && !failed,
            "local handle and completion"
        );
        Check(
            !dispatcher.TryGet(handle, 98, new byte[2], out _)
                && !dispatcher.TryGet(handle, 99, new byte[1], out _),
            "callback type/size mismatch preserves result"
        );
        Check(
            dispatcher.TryGet(handle, 99, new byte[2], out failed)
                && !failed
                && dispatcher.IsCompleted(handle, out _),
            "callback remains available after reading, as in the sample"
        );
        dispatcher.AddEvent(101, [3]);
        dispatcher.AddEvent(102, [4]);
        Check(
            dispatcher.TryDequeue(out var newest)
                && newest!.CallbackId == 102
                && dispatcher.TryDequeue(out var previous)
                && previous!.CallbackId == 101,
            "callback events are delivered last in, first out"
        );
        var bounded = new CallbackDispatcher();
        for (ulong i = CallbackDispatcher.FirstHandle; i <= CallbackDispatcher.LastHandle; i++)
        {
            bounded.Complete(1, []);
        }

        ExpectException<InvalidOperationException>(
            () => bounded.Complete(1, []),
            "handle exhaustion never overwrites live results"
        );

        // DestroyResult releases the completed slot: a destroyed inventory
        // result handle becomes reusable, so long-running sessions survive.
        // The cursor has moved past the recycled handle, so reuse is proven
        // deterministically on the EXHAUSTED pool where it is the only free
        // slot left.
        var recycled = CallbackDispatcher.FirstHandle + 1;
        bounded.Forget(recycled);
        var reserved = bounded.AllocateOpaque();
        Check(reserved == recycled, "Forget releases reserved opaque handles");
        bounded.Forget(reserved);
        Check(bounded.Complete(1, [7]) == recycled, "Forget releases a completed handle for reuse");
        ExpectException<InvalidOperationException>(
            () => bounded.Complete(1, []),
            "exhaustion returns after recycling one slot"
        );
    }
}
