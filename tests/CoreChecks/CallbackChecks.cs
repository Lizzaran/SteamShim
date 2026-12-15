using SteamShim;

partial class Program
{
    static void TestLeaderboardPayloads()
    {
        var callbacks = new CallbackDispatcher();
        var boards = new LocalLeaderboards(callbacks);
        const ulong userId = 0x0102030405060708;
        const ulong boardHandle = 1338;
        const ulong entriesHandle = 1340;
        const string entry = "0807060504030201" + "0100000039050000" + "00000000000000000000000000000000";

        Check(boards.Entry(0, userId) == null, "no entry without a board");
        var created = boards.Create("Score", 2, 1);
        Check(
            created == 1337
                && boards.Find(boardHandle) is { Name: "Score", Sort: 2, Display: 1, Entries: 0 }
                && callbacks.TryDequeue(out var found)
                && found is { CallbackId: 1104, Handle: 1337 }
                && Convert.ToHexString(found.Payload) == "3A050000000000000100000000000000",
            "board allocation order, found flag and padding"
        );
        Check(
            boards.Entry(0, userId) is { } initial && Convert.ToHexString(initial) == entry,
            "a newly created board still matches the zero entries handle"
        );
        var downloaded = boards.Download(boardHandle);
        Check(
            downloaded == 1339
                && boards.Find(boardHandle)?.Entries == entriesHandle
                && callbacks.TryDequeue(out var scores)
                && scores is { CallbackId: 1105, Handle: 1339 }
                && Convert.ToHexString(scores.Payload) == "3A050000000000003C050000000000000100000000000000",
            "downloaded board handle, entries handle, count and padding"
        );
        Check(
            boards.Entry(0, userId) == null
                && boards.Entry(entriesHandle, userId) is { } current
                && Convert.ToHexString(current) == entry,
            "the downloaded entry replaces the initial handle and preserves rank and score"
        );
        var missing = boards.Download(999);
        Check(
            missing == 1341 && boards.Find(999) == null && boards.Entry(1342, userId) == null,
            "unknown boards consume handles without creating a board"
        );
    }

    static void TestLastCallbackHandle()
    {
        var dispatcher = new CallbackDispatcher();
        for (ulong i = CallbackDispatcher.FirstHandle; i < CallbackDispatcher.LastHandle; ++i)
        {
            if (dispatcher.AllocateOpaque() != i)
            {
                throw new InvalidOperationException("Skipped a free handle");
            }
        }

        // A reentrant allocation cannot reuse the last handle while its payload is built.
        var last = dispatcher.CompleteWithHandle(41, handle =>
        {
            ExpectException<InvalidOperationException>(
                () => dispatcher.AllocateOpaque(),
                "factory holds the last handle"
            );
            return [42];
        });
        Check(
            last == CallbackDispatcher.LastHandle && dispatcher.IsCompleted(last, out _),
            "last handle remains available to the original factory"
        );
        ExpectException<InvalidOperationException>(
            () => dispatcher.Complete(42, []),
            "full range rejects a new result"
        );

        var retry = new CallbackDispatcher();
        ExpectException<IOException>(
            () => retry.CompleteWithHandle(7, _ => throw new IOException()),
            "aborted factory"
        );
        for (ulong i = CallbackDispatcher.FirstHandle; i < CallbackDispatcher.LastHandle; ++i)
        {
            retry.AllocateOpaque();
        }

        Check(
            retry.AllocateOpaque() == CallbackDispatcher.FirstHandle,
            "factory failure releases its reservation"
        );
    }

    static void TestCallbackBoundaries()
    {
        TestLastCallbackHandle();
        var dispatcher = new CallbackDispatcher();
        Check(!dispatcher.TryDequeue(out var empty) && empty == null, "empty callback stack");
        Check(!dispatcher.IsCompleted(0, out var failed) && failed, "unknown handle reports failure");
        var original = new byte[] { 10, 20 };
        var handle = dispatcher.Complete(7, original, failed: true);
        original[0] = 90;
        var destination = new byte[] { 70, 80 };
        Check(
            !dispatcher.TryGet(handle, 8, destination, out failed)
                && failed
                && destination.AsSpan().SequenceEqual(new byte[] { 70, 80 }),
            "wrong callback leaves bytes untouched"
        );
        Check(
            dispatcher.TryGet(handle, 7, destination, out failed) && failed && destination[0] == 10,
            "completed failure still delivers the copied payload"
        );
        Check(
            dispatcher.TryDequeue(out var posted)
                && posted?.Handle == handle
                && !dispatcher.TryDequeue(out empty)
                && empty == null,
            "draining the stack clears the output"
        );
        Check(dispatcher.IsCompleted(handle, out failed) && failed, "dequeue retains failed result");

        var generated = new byte[] { 1, 2 };
        var generatedHandle = dispatcher.CompleteWithHandle(8, _ => generated);
        generated[1] = 3;
        Check(
            dispatcher.TryDequeue(out var fromFactory)
                && ReferenceEquals(fromFactory?.Payload, generated)
                && dispatcher.TryGet(generatedHandle, 8, destination, out failed)
                && !failed
                && destination.AsSpan().SequenceEqual(generated),
            "a payload factory retains array identity, unlike a copied span"
        );

        var nestedHandle = 0UL;
        var outer = dispatcher.CompleteWithHandle(8, _ =>
        {
            nestedHandle = dispatcher.Complete(9, []);
            return [];
        });
        Check(
            nestedHandle == outer + 1
                && dispatcher.TryDequeue(out var first)
                && first?.Handle == outer
                && dispatcher.TryDequeue(out var second)
                && second?.Handle == nestedHandle,
            "reentrant factories publish after nested callbacks"
        );
        ExpectException<InvalidOperationException>(
            () => dispatcher.CompleteWithHandle(10, _ => throw new InvalidOperationException()),
            "factory failure propagates"
        );
        Check(
            !dispatcher.TryDequeue(out _) && dispatcher.AllocateOpaque() == nestedHandle + 2,
            "failed factories advance the handle without posting an event"
        );
    }
}
