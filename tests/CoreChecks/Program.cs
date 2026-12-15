partial class Program
{
    static int Main()
    {
        try
        {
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
        var fixture = Directory.CreateTempSubdirectory("CoreChecks-");
        try
        {
            var root = fixture.FullName;
            WriteLocalFixtures(root);
            TestStorageAndStats(root);
            TestCallbacks();
            TestInventoryAndWorkshop(root);
            TestCallbackBoundaries();
            TestLeaderboardPayloads();
            TestLocalData(root);
            TestInventoryFormat(root);
            TestWorkshopBoundaries(root);
            TestPersistenceImprovements(root);
            TestSchemaSnapshots(root);
            TestGeneralProductBugs(root);
            Console.WriteLine($"PASS: {checks} offline Core checks");
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }
}
