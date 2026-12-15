using SteamShim;

partial class Program
{
    static void TestStorageAndStats(string root)
    {
        var storage = new LocalStorage(Path.Combine(root, "remote"));
        storage.Write("nested/save.dat", new byte[] { 1, 2, 3, 4 });
        var bytes = new byte[8];
        Check(
            storage.Read("nested/save.dat", bytes, 1) == 3 && bytes[0] == 2 && bytes[2] == 4,
            "storage partial read"
        );
        Check(
            storage.Size("nested/save.dat") == 4 && storage.Files().Contains("nested/save.dat"),
            "file enumeration"
        );
        ExpectException<ArgumentException>(
            () => storage.Write("../escape", []),
            "storage traversal rejection"
        );
        Check(storage.Delete("nested/save.dat") && !storage.Delete("nested/save.dat"), "delete missing file");
        var stream = storage.OpenStream("stream.dat");
        Check(
            storage.WriteStream(stream, new byte[] { 4, 5 })
                && storage.CloseStream(stream)
                && storage.Size("stream.dat") == 2,
            "stream close/cancel keeps written bytes"
        );
        var stats = new LocalStats(Path.Combine(root, "stats"));
        stats.SetInt("kills", 12);
        stats.SetFloat("speed", 1.25f);
        stats.SetAchievement("first", true, 1234);
        stats.Store();
        var reloaded = new LocalStats(Path.Combine(root, "stats"));
        Check(
            reloaded.GetInt("kills") == 12 && reloaded.GetFloat("speed") == 1.25f,
            "stat persistence and numeric types"
        );
        Check(reloaded.GetAchievement("first") == (true, 1234u), "achievement persistence");
        reloaded.Reset(false);
        Check(reloaded.GetInt("kills") == 0 && reloaded.GetAchievement("first").Unlocked, "stats-only reset");
        reloaded.Reset(true);
        Check(!reloaded.GetAchievement("first").Unlocked, "achievement reset");
    }
}
