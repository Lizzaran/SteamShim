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
