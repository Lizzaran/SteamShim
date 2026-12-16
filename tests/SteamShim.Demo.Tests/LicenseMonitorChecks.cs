public sealed partial class DemoTests
{
    [TestMethod]
    public void SteamIdsMustDescribePlayerAccounts()
    {
        const ulong player = 76561198000000001;
        foreach (
            var id in new[]
            {
                "1",
                "+" + Game.SteamId,
                "0" + Game.SteamId,
                Game.SteamId + " ",
                (player & ~0xFFFFFFFFUL).ToString(), // no account number
                (player & ~(0xFFUL << 56)).ToString(), // no universe
                (player | (0x6UL << 52)).ToString(), // group
                (player | (0x8UL << 32)).ToString(), // invalid instance
            }
        )
            CheckAccess(Game with { SteamId = id }, "invalidAccount", "baseGameLocked", id);

        Check(SteamAccount.IsOwner(player, player) == true, "Valid owner");
        Check(SteamAccount.IsOwner(player, player + 1) == false, "Different player may share");
        Check(SteamAccount.IsOwner(player, 1) == null, "Invalid owner cannot share");
        Check(SteamAccount.IsOwner(player, player + (1UL << 56)) == null, "Different Steam universe");
    }

    [TestMethod]
    public void LicenseEventsRefreshImmediatelyAndPollingRemainsActive()
    {
        var monitor = new LicenseMonitor();
        Check(monitor.Due(10), "Initial check");
        monitor.Refresh(Game, 10);
        monitor.OnCallback(331);
        Check(!monitor.Due(11) && monitor.Events == 0, "Overlay callback is independent");
        monitor.OnCallback(125);
        Check(monitor.Due(11), "LicensesUpdated requests an immediate read");
        monitor.Refresh(Game with { AppLicensed = false }, 11);
        Check(monitor.Data is { LicenseStatus: "noLicense", DlcUnlocked: false }, "Revoke both courses");
        monitor.OnCallback(1005);
        Check(monitor.Due(12), "DlcInstalled requests an immediate read");
        monitor.Refresh(Game with { DlcLicensed = false }, 12);
        Check(monitor.Data is { LicenseStatus: "ready", DlcUnlocked: false }, "An event alone grants no DLC");
        Check(!monitor.Due(1011) && monitor.Due(1012), "Periodic fallback at one second");
        monitor.Refresh(Game with { LoggedOn = false }, 1012);
        Check(monitor.Data?.DlcUnlocked == true, "Confirmed offline access");
        Check(monitor.Checks == 4 && monitor.Events == 2, "Separate query and event counters");
    }

    [TestMethod]
    public void DifferentPlayerNeedsANewSessionEvenAfterAnInterruptedLicense()
    {
        var monitor = new LicenseMonitor();
        var other = Game with { SteamId = "76561198000000002" };
        monitor.Refresh(Game, 0);
        monitor.Refresh(Game with { SteamId = "0" }, 1000);
        Check(monitor.Data?.LicenseStatus == "invalidAccount", "Unconfirmed account is locked");
        monitor.Refresh(other, 2000);
        Check(monitor is { Failure: "accountChanged", Data: null }, "No inherited run for second player");
        monitor.Refresh(Game, 3000);
        Check(!monitor.Due(4000) && monitor.Data == null, "Restart required even if first player returns");
        var fresh = new LicenseMonitor();
        fresh.Refresh(other, 5000);
        Check(fresh.Data?.LicenseStatus == "ready", "New session accepts the other licensed player");
    }

    [TestMethod]
    public void ClientFailureClearsAccessAndStopsPolling()
    {
        foreach (var (id, reason) in new[] { (117, "steamIpcFailure"), (704, "steamShutdown") })
        {
            var monitor = new LicenseMonitor();
            monitor.Refresh(Game, 0);
            monitor.OnCallback(id);
            Check(monitor.Data == null && monitor.Failure == reason, $"Clear Steam data after {reason}");
            monitor.OnCallback(125);
            monitor.Refresh(Game, 2000);
            Check(monitor.Data == null && !monitor.Due(3000), $"No stale access after {reason}");
            Check(monitor.Checks == 1 && monitor.Events == 0, $"No further updates after {reason}");
        }
    }
}
