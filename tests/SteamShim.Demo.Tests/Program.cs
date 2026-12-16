global using Microsoft.VisualStudio.TestTools.UnitTesting;
global using SteamShim.Demo;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

return await IsolatedTests.RunAsync<DemoTests>();

// Both runners create a separate instance and temporary directory for each case.
// Only the explicit PowerShell live test contacts Steam or opens a game window.
[TestClass]
public sealed partial class DemoTests : IsolatedTests
{
    private static readonly SteamData Game = new(
        Product.AppId,
        1111,
        "german",
        "Muster",
        "76561198000000001",
        LoggedOn: true,
        Subscribed: true,
        AppLicensed: true,
        OwnLicense: true,
        Trial: null,
        FamilySharing: false,
        FreeWeekend: false,
        OverlayEnabled: true,
        DlcCount: 1,
        DlcName: "Test",
        DlcLicensed: true,
        DlcInstalled: true
    );

    private static readonly Integrity Development = new(
        "development",
        "development",
        "match",
        "match",
        new(true, true, true, true, true, true)
    );
}
