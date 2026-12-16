namespace SteamShim.Testing;

internal static class CoreTestSupport
{
    internal static int checks { get; private set; }

    internal static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception("FAILED: " + name);
        }

        checks++;
    }

    internal static void ExpectException<T>(Action action, string description)
        where T : Exception
    {
        var thrown = false;
        try
        {
            action();
        }
        catch (T)
        {
            thrown = true;
        }

        Check(thrown, description);
    }

    internal static void WriteLocalFixtures(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "schema.json"),
            """{"game":{"availableGameStats":{"achievements":[]}}}"""
        );
        File.WriteAllText(
            Path.Combine(root, "inventory.json"),
            """{"item_definition_ids":[100,200],"items_count":2,"100":{"name":"Alpha","available_properties":"name"},"200":{"name":"Beta","available_properties":"name"}}"""
        );
        Directory.CreateDirectory(Path.Combine(root, "Workshop", "42"));
        File.WriteAllBytes(Path.Combine(root, "Workshop", "42", "content.bin"), new byte[] { 1, 2, 3 });
    }
}
