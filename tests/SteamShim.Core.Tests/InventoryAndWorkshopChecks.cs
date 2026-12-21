using System.Text;
using SteamShim;

partial class Program
{
    static void TestInventoryAndWorkshop(string root)
    {
        TestInventoryResults(root);
        TestWorkshopQueries(root);
        TestResultLifetime(root);
        TestReleasedQueries(root);
        TestUtf8WorkshopTitles();
    }

    static void TestInventoryResults(string root)
    {
        var inventory = new LocalInventory(
            Path.Combine(root, "inventory.json"),
            Path.Combine(root, "inventory-saved.json")
        );
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks);
        Check(
            inventory.Find(handle)!.Items.SequenceEqual(new[] { 100, 200 }),
            "inventory all-items definition IDs"
        );
        var encoded = inventory.Serialize(handle)!;
        Check(encoded.AsSpan(0, 4).SequenceEqual("SSHM"u8) && encoded[^1] == 0, "inventory SSHM envelope");
        var restored = inventory.Deserialize(callbacks, encoded);
        Check(
            inventory.Find(restored)!.Items.SequenceEqual(new[] { 100, 200 }),
            "inventory serialization round-trip"
        );
        var update = callbacks.AllocateOpaque();
        Check(
            !inventory.SetProperty(update, 100, "rarity", "gold"),
            "recovered update handles are not registered as results"
        );
        Check(
            inventory.SetProperty((ulong)handle, 100, "rarity", "gold")
                && inventory.Submit(callbacks, (ulong)handle),
            "inventory property update on an existing result"
        );
        Check(inventory.NewContext().Find(handle) == null, "inventory result handles are local to a wrapper");
    }

    static void TestResultLifetime(string root)
    {
        var callbacks = new CallbackDispatcher();
        var inventory = new LocalInventory(
            Path.Combine(root, "inventory.json"),
            Path.Combine(root, "lifetime.json")
        );
        var result = inventory.Create(callbacks);
        var foreign = callbacks.Complete(77, [1]);
        var foreignOpaque = callbacks.AllocateOpaque();
        inventory.Destroy(callbacks, (int)foreignOpaque);
        callbacks.Forget(foreignOpaque);
        callbacks.Forget((ulong)result);
        inventory.NewContext().Destroy(callbacks, result);
        inventory.Destroy(new CallbackDispatcher(), result);
        Check(
            callbacks.IsCompleted(foreign, out _) && inventory.Find(result) != null,
            "foreign handles are protected"
        );
        for (ulong i = (ulong)result + 1; i <= CallbackDispatcher.LastOpaqueHandle; ++i)
            callbacks.AllocateOpaque();
        ExpectException<InvalidOperationException>(
            () => callbacks.AllocateOpaque(),
            "foreign destroy frees no slots"
        );
        inventory.Destroy(callbacks, result);
        inventory.Destroy(callbacks, result);
        var replacement = inventory.Create(callbacks);
        Check(
            replacement == result && inventory.Find(replacement) != null,
            "inventory destroy recycles exactly its own slot and duplicate destroy is harmless"
        );
        var workshop = new LocalWorkshop(Path.Combine(root, "Workshop"), new());
        var query = workshop.Create();
        var pool = new CallbackDispatcher();
        var payload = new byte[280];
        const ulong extra = 1337;
        var capacity = CallbackDispatcher.LastCallHandle - CallbackDispatcher.FirstCallHandle + 1;
        for (ulong i = 0; i < capacity + extra; i++)
        {
            var call = workshop.Send(pool, query);
            if (!pool.TryGet(call, 3401, payload, out _))
                throw new Exception("Lost a workshop result.");
        }
        Check(
            pool.TryDequeue(out var first) && first!.Handle == CallbackDispatcher.FirstCallHandle + extra,
            "polling survives wraparound without stale notifications"
        );
    }

    static void TestReleasedQueries(string root)
    {
        var workshop = new LocalWorkshop(Path.Combine(root, "Workshop"), new());
        var first = new CallbackDispatcher();
        var second = new CallbackDispatcher();
        var query = workshop.Create();
        var a = workshop.Send(first, query);
        var b = workshop.Send(second, query);
        Check(
            workshop.Release(query)
                && !workshop.Release(query)
                && !first.IsCompleted(a, out _)
                && !second.IsCompleted(b, out _)
                && !first.TryDequeue(out _)
                && !second.TryDequeue(out _),
            "releasing a query cancels all unread results and notifications"
        );
        var callCapacity = CallbackDispatcher.LastCallHandle - CallbackDispatcher.FirstCallHandle + 1;
        for (ulong i = 0; i < callCapacity + 1337; ++i)
        {
            var next = workshop.Create();
            if (workshop.Send(first, next) == 0 || !workshop.Release(next))
                throw new Exception("Failed to complete a query cycle.");
        }
        Check(!first.TryDequeue(out _), "released queries survive wraparound without polling");
        var old = workshop.Create();
        var handle = workshop.Send(second, old);
        Check(second.TryGet(handle, 3401, new byte[280], out _), "read the old result");
        for (ulong i = 1; i < callCapacity; ++i)
            second.Complete(5, []);
        var reused = second.Complete(91, []);
        Check(
            handle == reused && workshop.Release(old) && second.IsCompleted(reused, out _),
            "a recycled handle belongs to the new call"
        );
    }

    static void TestWorkshopQueries(string root)
    {
        var workshop = new LocalWorkshop(Path.Combine(root, "Workshop"), new());
        var query = workshop.Create(new ulong[] { 42 });
        var detail = new byte[LocalWorkshop.DetailsSize];
        Check(query == 2000 && workshop.QueryResult(query, 0, detail, 70, 17), "local workshop query");
        Check(
            BitConverter.ToUInt64(detail) == 42
                && BitConverter.ToUInt32(detail, 0x10) == 70
                && Encoding.UTF8.GetString(detail, 0x251c, 21).StartsWith("https://steamshim"),
            "workshop native details layout"
        );
        Check(
            workshop.InstallInfo(42)!.Value.Size == 3 && workshop.Release(query) && !workshop.Exists(query),
            "workshop installation size and query release"
        );
    }

    static void TestUtf8WorkshopTitles()
    {
        var cases = new (string Title, string Prefix)[]
        {
            ("", ""),
            ("é€😀", "é€😀"),
            (new string('x', 127) + "é", new string('x', 127)),
            (new string('x', 126) + "é", new string('x', 126) + "é"),
            (new string('x', 125) + "€", new string('x', 125) + "€"),
            (new string('x', 126) + "€", new string('x', 126)),
            (new string('x', 124) + "😀", new string('x', 124) + "😀"),
            (new string('x', 125) + "😀", new string('x', 125)),
            (new string('x', 127) + "😀", new string('x', 127)),
            (new string('x', 127) + "A", new string('x', 127) + "A"),
            (new string('x', 128) + "A", new string('x', 128)),
            (new string('x', 127) + "\ud800", new string('x', 127)),
            (new string('x', 125) + "\ud800", new string('x', 125) + "\ufffd"),
        };
        for (int index = 0; index < cases.Length; index++)
        {
            var (title, prefix) = cases[index];
            var details = Enumerable.Repeat((byte)0xa5, LocalWorkshop.DetailsSize).ToArray();
            LocalWorkshop.FillDetails(details, new WorkshopItem(42, title, "unused"), 70, 17);
            var expected = Enumerable.Repeat((byte)0xa5, 0x81).ToArray();
            Encoding.UTF8.GetBytes(prefix + "\0").CopyTo(expected, 0);
            Check(
                details.AsSpan(0x18, 0x81).SequenceEqual(expected),
                $"workshop UTF-8 title boundary and padding case {index}"
            );
        }
    }
}
