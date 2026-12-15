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
    }
}
