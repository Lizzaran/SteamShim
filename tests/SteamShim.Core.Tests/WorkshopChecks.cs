using System.Buffers.Binary;
using SteamShim;

partial class Program
{
    static void TestWorkshopBoundaries(string root)
    {
        var workshop = new LocalWorkshop(Path.Combine(root, "Workshop"), new IniDocument());
        var query = workshop.Create([42]);
        CheckQueryCallback(workshop, query);
        CheckWorkshopTextFields();
        CheckWorkshopSelection(root);
        var buffer = Enumerable.Repeat((byte)0xa5, LocalWorkshop.DetailsSize).ToArray();
        var untouched = buffer.ToArray();
        Check(
            !workshop.QueryResult(0, 0, buffer, 1, 2) && buffer.SequenceEqual(untouched),
            "unknown query leaves caller memory untouched"
        );
        BinaryPrimitives.WriteInt32LittleEndian(untouched.AsSpan(8), 2);
        Check(
            !workshop.QueryResult(query, 1, buffer, 1, 2) && buffer.SequenceEqual(untouched),
            "invalid index still writes only the failure code"
        );
        Check(
            workshop.QueryResult(query, 0, buffer, 1, 2)
                && buffer.AsSpan(0x1fd9, 7).SequenceEqual(untouched.AsSpan(0x1fd9, 7)),
            "success leaves description padding untouched"
        );
        Check(
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0x2624)) == 0x44a72000,
            "workshop score preserves its exact floating-point representation"
        );

        Check(
            LocalWorkshop.DetailsSize == 0x2638
                && BitConverter.ToInt32(buffer, 12) == 0
                && BitConverter.ToUInt64(buffer, 0x2630) == 3,
            "UGC021 file type and total content size"
        );
        var callbacks = new CallbackDispatcher();
        var handle = workshop.RequestDetails(callbacks, 42, 1, 2);
        var payload = new byte[0x2640];
        Check(
            !callbacks.TryGet(handle, 3402, new byte[0x2638], out _)
                && callbacks.TryGet(handle, 3402, payload, out _)
                && BitConverter.ToUInt64(payload) == 42
                && BitConverter.ToUInt64(payload, 0x2630) == 3
                && payload[0x2638] == 0,
            "UGC021 callback exact size includes cache flag and trailing padding"
        );

        const int updatedOffset = 0x1fec;
        var truncated = Enumerable.Repeat((byte)0xa5, updatedOffset + 3).ToArray();
        ExpectException<ArgumentOutOfRangeException>(
            () => workshop.QueryResult(query, 0, truncated, 1, 2),
            "a truncated timestamp rejects the buffer"
        );
        Check(
            truncated.AsSpan(0, updatedOffset).SequenceEqual(buffer.AsSpan(0, updatedOffset))
                && truncated.AsSpan(updatedOffset).SequenceEqual(new byte[] { 0xa5, 0xa5, 0xa5 }),
            "earlier fields are visible but a truncated timestamp is untouched"
        );
    }

    static void CheckWorkshopSelection(string root)
    {
        var path = Path.Combine(root, "selection");
        foreach (var name in new[] { "90", "7", "12", "other" })
            Directory.CreateDirectory(Path.Combine(path, name));
        var workshop = new LocalWorkshop(path, new());
        var all = workshop.Create();
        var bytes = new byte[LocalWorkshop.DetailsSize];
        Check(
            workshop.QueryResult(all, 0, bytes, 1, 2)
                && BitConverter.ToUInt64(bytes) == 7
                && workshop.QueryResult(all, 1, bytes, 1, 2)
                && BitConverter.ToUInt64(bytes) == 12,
            "query all returns numeric order and actual published IDs"
        );
        ulong[] ids = [90, 999, 7];
        var selected = workshop.Create(ids);
        ids[0] = 12;
        var callbacks = new CallbackDispatcher();
        var payload = new byte[280];
        Check(
            callbacks.TryGet(workshop.Send(callbacks, selected), 3401, payload, out _)
                && BitConverter.ToUInt32(payload, 12) == 2
                && BitConverter.ToUInt32(payload, 16) == 2
                && workshop.QueryResult(selected, 0, bytes, 1, 2)
                && BitConverter.ToUInt64(bytes) == 90
                && bytes.AsSpan(0x18).StartsWith("90\0"u8)
                && workshop.QueryResult(selected, 1, bytes, 1, 2)
                && BitConverter.ToUInt64(bytes) == 7
                && !workshop.QueryResult(selected, 2, bytes, 1, 2),
            "requested IDs and counts share a filtered snapshot"
        );
        Check(
            workshop.Release(selected) && workshop.Send(callbacks, selected) == 0,
            "cannot send a released query"
        );
        Parallel.For(0, 1000, i =>
        {
            var id = workshop.Create([7]);
            if (!workshop.Exists(id) || !workshop.Release(id))
                throw new InvalidOperationException("Lost a workshop query.");
        });
        Check(workshop.Exists(all), "parallel create/release leaves independent queries intact");
        for (var i = 0; i < 100; ++i)
        {
            var racing = workshop.Create([7]);
            ulong call = 0;
            Parallel.Invoke(() => call = workshop.Send(callbacks, racing), () => workshop.Release(racing));
            if (callbacks.IsCompleted(call, out _) || callbacks.TryDequeue(out _))
                throw new InvalidOperationException("A released query posted a late callback.");
        }
        Check(!callbacks.TryDequeue(out _), "parallel send and release leave no pending results");
        Directory.Delete(Path.Combine(path, "90"));
        Check(
            workshop.InstallInfo(90) == null && !Directory.Exists(Path.Combine(path, "90")),
            "missing workshop folders are not recreated"
        );
    }

    static void CheckQueryCallback(LocalWorkshop workshop, ulong query)
    {
        var callbacks = new CallbackDispatcher();
        var handle = workshop.Send(callbacks, query);
        var expected = new byte[280];
        BinaryPrimitives.WriteUInt64LittleEndian(expected, query);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(16), 1);

        var actual = new byte[expected.Length];
        Check(
            callbacks.TryGet(handle, 3401, actual, out var failed)
                && !failed
                && actual.SequenceEqual(expected),
            "query result has both counts and zeroed padding"
        );
        Check(
            callbacks.TryDequeue(out var result)
                && result?.Handle == handle
                && result.Payload.SequenceEqual(expected),
            "queued and stored workshop results expose the same bytes"
        );
    }

    static void CheckWorkshopTextFields()
    {
        const int filenameOffset = 0x2410;
        const int filenameCapacity = 0x104;
        var item = new WorkshopItem(ulong.MaxValue, "Workshop", "unused");
        var buffer = Enumerable.Repeat((byte)0xa5, LocalWorkshop.DetailsSize).ToArray();
        LocalWorkshop.FillDetails(buffer, item, 0, 0);

        var field = buffer.AsSpan(filenameOffset, filenameCapacity);
        var expected = "18446744073709551615\0"u8;
        Check(field.StartsWith(expected), "maximum file ID uses unsigned decimal digits and a terminator");
        Check(
            !field[expected.Length..].ContainsAnyExcept((byte)0xa5),
            "unused filename bytes retain caller data"
        );
        Check(
            buffer.AsSpan(0x99).StartsWith("steamshim\0"u8)
                && buffer.AsSpan(0x251c).StartsWith("https://steamshim\0"u8),
            "fixed UTF-8 fields include the trailing zero"
        );

        var shortBuffer = Enumerable.Repeat((byte)0xa5, filenameOffset + filenameCapacity - 1).ToArray();
        ExpectException<ArgumentOutOfRangeException>(
            () => LocalWorkshop.FillDetails(shortBuffer, item, 0, 0),
            "the full filename field is required"
        );
        Check(
            !shortBuffer.AsSpan(filenameOffset).ContainsAnyExcept((byte)0xa5),
            "a truncated filename field remains unchanged"
        );
    }
}
