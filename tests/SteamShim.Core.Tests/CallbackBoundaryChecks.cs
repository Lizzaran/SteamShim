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
        Check(boards.Entry(0, userId) == null, "zero is not a download handle");
        var downloaded = boards.Download(boardHandle);
        Check(
            downloaded == 1339
                && boards.Find(boardHandle)?.Entries == entriesHandle
                && callbacks.TryDequeue(out var scores)
                && scores is { CallbackId: 1105, Handle: 1339 }
                && Convert.ToHexString(scores.Payload) == "3A050000000000003C050000000000000100000000000000",
            "downloaded board handle, entries handle, count and padding"
        );
        var second = boards.Download(boardHandle);
        var later = boards.Find(boardHandle)!.Entries;
        Check(
            second == 1341
                && later != entriesHandle
                && boards.Entry(entriesHandle, userId) is { } current
                && Convert.ToHexString(current) == entry
                && boards.Entry(entriesHandle, userId) == null,
            "a second download does not invalidate the first and consumed lists expire"
        );
        Check(
            boards.Entry(later, userId) != null && boards.Find(boardHandle)!.Entries == 0,
            "latest list is independently consumed"
        );
        Check(
            boards.Download(999) == 0 && boards.Find(999) == null,
            "unknown boards do not allocate handles"
        );
        var again = boards.Create("Score", 2, 1);
        var payload = new byte[16];
        Check(
            callbacks.TryGet(again, 1104, payload, out _) && BitConverter.ToUInt64(payload) == boardHandle,
            "a repeated board lookup reuses the board"
        );

        var isolated = new CallbackDispatcher();
        var owned = new LocalLeaderboards(isolated);
        owned.Create("Test", 1, 1);
        owned.Download(boardHandle);
        isolated.Forget(boardHandle);
        isolated.Forget(entriesHandle);
        for (ulong i = entriesHandle + 1; i <= CallbackDispatcher.LastHandle; ++i)
            isolated.AllocateOpaque();
        ExpectException<InvalidOperationException>(
            () => isolated.AllocateOpaque(),
            "a generic release never frees a board or its active download"
        );
        Check(
            owned.Entry(entriesHandle, userId) != null && isolated.AllocateOpaque() == entriesHandle,
            "consumption releases the download but retains the board"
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

        dispatcher.Forget(last);
        var transfer = dispatcher.CompleteWithTransfer(99, _ => [1]);
        dispatcher.Forget(transfer);
        Check(dispatcher.TryGet(transfer, 99, new byte[1], out _), "read the transfer header");
        ExpectException<InvalidOperationException>(
            () => dispatcher.AllocateOpaque(),
            "a pending buffer transfer holds its slot after the notification"
        );
        dispatcher.EndTransfer(transfer);
        Check(dispatcher.AllocateOpaque() == transfer, "completed buffer transfer releases its slot");

        dispatcher.Forget(transfer);
        var bufferFirst = dispatcher.CompleteWithTransfer(99, _ => [2]);
        dispatcher.EndTransfer(bufferFirst);
        ExpectException<InvalidOperationException>(
            () => dispatcher.AllocateOpaque(),
            "a completed buffer does not consume an unread notification"
        );
        Check(
            dispatcher.TryGet(bufferFirst, 99, new byte[1], out _)
                && dispatcher.AllocateOpaque() == bufferFirst,
            "both completion orders allow recycling"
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
        Check(!dispatcher.TryDequeue(out var empty) && empty == null, "empty callback queue");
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
            "draining the queue clears the output"
        );
        Check(dispatcher.IsCompleted(handle, out failed) && failed, "dequeue retains failed result");
        posted!.Payload[0] = 77;
        Check(
            dispatcher.TryGet(handle, 7, destination, out failed) && failed && destination[0] == 10,
            "mutating a dequeued event leaves the completed result unchanged"
        );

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
        fromFactory!.Payload[1] = 99;
        Check(
            dispatcher.TryGet(generatedHandle, 8, destination, out failed) && !failed && destination[1] == 3,
            "dequeue snapshots the factory buffer for subsequent reads"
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
                && first?.Handle == nestedHandle
                && dispatcher.TryDequeue(out var second)
                && second?.Handle == outer,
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
