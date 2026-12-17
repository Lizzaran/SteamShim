using System.IO.MemoryMappedFiles;
using System.Threading;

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

    [TestMethod]
    public void NamedObjectProbeFindsCreatedEvent()
    {
        string name = "Local\\SteamShim.DemoEvent." + Guid.NewGuid().ToString("N");
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        string bare = name[(name.LastIndexOf('\\') + 1)..];
        NamedObjectScan scan = NamedObjectProbe.FindEvents(bare);
        Check(scan.Error is null, $"Named event probe failed: {scan.Error}");
        Check(scan.Names.Contains(bare, StringComparer.OrdinalIgnoreCase), "Created event is visible");
    }
}
