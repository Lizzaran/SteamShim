using System.IO.MemoryMappedFiles;

public sealed partial class DemoTests
{
    [TestMethod]
    public void NamedObjectProbeFindsCreatedSection()
    {
        string name = "Local\\SteamShim.DemoTest." + Guid.NewGuid().ToString("N");
        using var mapping = MemoryMappedFile.CreateNew(name, 4096);
        string bare = name[(name.LastIndexOf('\\') + 1)..];
        NamedObjectScan scan = NamedObjectProbe.FindSections(bare);
        Check(scan.Error is null, $"Named object probe failed: {scan.Error}");
        Check(scan.Names.Contains(bare, StringComparer.OrdinalIgnoreCase), "Created section is visible");
    }
}
