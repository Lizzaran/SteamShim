using System.Text;
using SteamShim;

partial class Program
{
    static void TestInventoryAndWorkshop(string root)
    {
        TestInventoryResults(root);
        TestWorkshopQueries(root);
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

    static void TestWorkshopQueries(string root)
    {
        var workshop = new LocalWorkshop(Path.Combine(root, "Workshop"), new());
        var query = workshop.Create(new ulong[] { 42 });
        var detail = new byte[LocalWorkshop.DetailsSize];
        Check(query == 2000 && workshop.QueryResult(query, 0, detail, 5472080, 17), "local workshop query");
        Check(
            BitConverter.ToUInt64(detail) == 42
                && BitConverter.ToUInt32(detail, 0x10) == 5472080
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
            LocalWorkshop.FillDetails(details, new WorkshopItem(42, title, "unused"), 5472080, 17);
            var expected = Enumerable.Repeat((byte)0xa5, 0x81).ToArray();
            Encoding.UTF8.GetBytes(prefix + "\0").CopyTo(expected, 0);
            Check(
                details.AsSpan(0x18, 0x81).SequenceEqual(expected),
                $"workshop UTF-8 title boundary and padding case {index}"
            );
        }
    }
}
