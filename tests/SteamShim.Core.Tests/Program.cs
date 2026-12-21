partial class Program
{
    static int Main(string[] args)
    {
        try
        {
            // The parent holds a flushed stream open in its disposable working directory.
            if (args is ["--check-shared-quota"])
            {
                var storage = new SteamShim.LocalStorage(Environment.CurrentDirectory);
                return storage.Size("chunk") == 3 && storage.AvailableBytes() == 0 ? 0 : 1;
            }
            Console.WriteLine(
                $"Test process architecture {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}"
            );
            RunChecks();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void RunChecks()
    {
        var fixture = Directory.CreateTempSubdirectory("SteamShim.Core.Tests-");
        try
        {
            var root = fixture.FullName;
            WriteLocalFixtures(root);
            TestStorageAndStats(root);
            TestCallbacks();
            TestSteamConnectionGuard();
            TestInventoryAndWorkshop(root);
            TestCallbackBoundaries();
            TestLeaderboardPayloads();
            TestLocalData(root);
            TestInventoryFormat(root);
            TestWorkshopBoundaries(root);
            TestPersistence(root);
            TestSchemaSnapshots(root);
            TestFixConfiguration(root);
            TestRegressions(root);
            TestFileSafety(root);
            TestCoreRegressions(root);
            TestStorageInventoryRegressions(root);
            Console.WriteLine($"PASS: {checks} offline Core checks");
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }
}
