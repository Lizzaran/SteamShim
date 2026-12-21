using SteamShim;

partial class Program
{
    static void TestCallbacks()
    {
        var dispatcher = new CallbackDispatcher();
        var handle = dispatcher.Complete(99, new byte[] { 1, 2 });
        Check(
            handle == CallbackDispatcher.FirstCallHandle
                && dispatcher.IsLocalCall(handle)
                && !dispatcher.IsLocalCall(CallbackDispatcher.FirstOpaqueHandle)
                && dispatcher.IsCompleted(handle, out var failed)
                && !failed,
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
            dispatcher.TryDequeue(out var first)
                && first!.CallbackId == 99
                && dispatcher.TryDequeue(out var next)
                && next!.CallbackId == 101
                && dispatcher.TryDequeue(out var last)
                && last!.CallbackId == 102,
            "callback events follow publication order"
        );
        var bounded = new CallbackDispatcher();
        for (ulong i = CallbackDispatcher.FirstCallHandle; i <= CallbackDispatcher.LastCallHandle; i++)
        {
            bounded.Complete(1, []);
        }

        ExpectException<InvalidOperationException>(
            () => bounded.Complete(1, []),
            "handle exhaustion never overwrites live results"
        );

        // Exercise both public release modes on an otherwise full pool.
        var recycled = CallbackDispatcher.FirstCallHandle + 1;
        bounded.Forget(recycled);
        Check(bounded.Complete(1, [7]) == recycled, "Forget releases a completed handle for reuse");
        ExpectException<InvalidOperationException>(
            () => bounded.Complete(1, []),
            "exhaustion returns after recycling one slot"
        );

        var reserved = bounded.AllocateOpaque();
        Check(
            reserved == CallbackDispatcher.FirstOpaqueHandle && CallbackDispatcher.IsLocalOpaque(reserved),
            "opaque handles use their own compact space while the call space is full"
        );

        var opaque = new CallbackDispatcher();
        var firstOpaque = opaque.AllocateOpaque();
        for (
            ulong i = CallbackDispatcher.FirstOpaqueHandle + 1;
            i <= CallbackDispatcher.LastOpaqueHandle;
            i++
        )
            opaque.AllocateOpaque();
        ExpectException<InvalidOperationException>(
            () => opaque.AllocateOpaque(),
            "opaque handles exhaust independently of the call handle space"
        );
        opaque.Forget(firstOpaque);
        Check(opaque.AllocateOpaque() == firstOpaque, "Forget releases unowned reserved opaque handles");
    }
}
