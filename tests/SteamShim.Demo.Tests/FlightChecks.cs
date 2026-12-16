using System.Numerics;

public sealed partial class DemoTests
{
    private static void CollectNext(Flight f, bool dlcUnlocked = true)
    {
        int initial = f.Collected;
        for (int i = 0; i < 300 && f.Collected == initial; i++)
            f.Tick(1f / 60, f.Stars[0] - f.Position, true, dlcUnlocked, false);
        if (f.Collected != initial + 1)
            throw new InvalidOperationException($"Could not collect crystal {initial + 1} of {f.Total}.");
    }

    private void CheckReset(Flight f)
    {
        var fresh = new Flight();
        Check(!f.Bonus && !f.Finished && f.Seconds == 0 && f.Collected == 0, "Reset clears progress");
        Check(f.Position == fresh.Position && f.Heading == fresh.Heading, "Reset restores ship");
        Check(f.Stars.SequenceEqual(fresh.Stars), "Reset restores all base crystals");
    }

    [TestMethod]
    public void TimerStartsWithMovementAndContinuesWhileIdle()
    {
        var f = new Flight();
        f.Tick(0.1f, Vector2.One, false, false, false);
        f.Tick(0.1f, Vector2.One, true, true, true);
        f.Tick(0.1f, Vector2.Zero, true, true, false);
        CheckReset(f);
        var start = f.Position;
        f.Tick(0.1f, Vector2.One, true, false, false);
        Check(MathF.Abs(Vector2.Distance(f.Position, start) - 26f) < 0.001f, "Diagonal speed");
        Check(MathF.Abs(f.Heading.Length() - 1) < 0.001f, "Unit heading");
        var position = f.Position;
        f.Tick(0.1f, Vector2.Zero, true, false, false);
        Check(f.Position == position && f.Seconds == 0.2f, "Idle time counts after takeoff");
    }

    [TestMethod]
    public void OverlayPauseFreezesAnActiveRunAndResumeContinuesIt()
    {
        var f = new Flight();
        CollectNext(f);
        var state = (f.Position, f.Heading, f.Seconds, f.Collected);
        f.Tick(1, -Vector2.UnitX, true, false, true);
        Check(state == (f.Position, f.Heading, f.Seconds, f.Collected), "Paused movement, score and timer");
        f.Tick(0.01f, -Vector2.UnitX, true, false, false);
        Check(f.Position.X < state.Position.X && f.Seconds > state.Seconds, "Flight resumes");
        Check(f.Collected == 1, "Resume keeps collected crystals");
    }

    [TestMethod]
    public void ShipRemainsInsideThePlayableArea()
    {
        var f = new Flight();
        for (int i = 0; i < 100; i++)
            f.Tick(0.05f, -Vector2.One, true, false, false);
        Check(f.Position == new Vector2(22, 52), "Left and upper HUD boundary");
        for (int i = 0; i < 100; i++)
            f.Tick(0.05f, Vector2.One, true, false, false);
        Check(f.Position == new Vector2(Flight.Width - 22, Flight.Height - 25), "Right and lower boundary");
    }

    [TestMethod]
    public void CrystalAtPickupRadiusScoresOnlyOnce()
    {
        var f = new Flight();
        var target = f.Stars[0];
        f.Tick((f.Position.Y - target.Y) / 260, -Vector2.UnitY, true, false, false);
        f.Tick((target.X - 24 - f.Position.X) / 260, Vector2.UnitX, true, false, false);
        Check(f.Collected == 0, "No pickup at 24 pixels");
        f.Tick(1f / 260, Vector2.UnitX, true, false, false);
        Check(f.Collected == 1 && !f.Stars.Contains(target), "Pickup at exactly 23 pixels");
        f.Tick(0.1f, Vector2.Zero, true, false, false);
        Check(f.Collected == 1, "No repeated score while stationary");
    }

    [TestMethod]
    public void BothCoursesCanFinishAndRestart()
    {
        foreach (bool bonus in new[] { false, true })
        {
            var f = new Flight();
            f.Reset(bonus);
            var pattern = f.Stars.ToArray();
            int count = bonus ? 12 : 8;
            Check(
                f.Total == count && pattern.Distinct().Count() == count,
                $"Distinct crystals on course {count}"
            );
            for (int i = 0; i < count; i++)
                CollectNext(f, dlcUnlocked: bonus);
            Check(f.Finished && f.Collected == count && f.Stars.Count == 0, $"Finish course {count}");
            var result = (f.Position, f.Heading, f.Seconds);
            f.Tick(1, Vector2.One, true, bonus, false);
            Check(
                result.Seconds > 0 && result == (f.Position, f.Heading, f.Seconds),
                "Finish freezes flight"
            );
            f.Reset(bonus);
            Check(
                f.Bonus == bonus && !f.Finished && f.Seconds == 0 && f.Stars.SequenceEqual(pattern),
                "Restart restores the selected course"
            );
        }
    }

    [TestMethod]
    public void LosingAccessClearsFinishedResultsEvenWhilePaused()
    {
        foreach (bool bonus in new[] { false, true })
        {
            var f = new Flight();
            f.Reset(bonus);
            int total = f.Total;
            for (int i = 0; i < total; i++)
                CollectNext(f, dlcUnlocked: bonus);
            Check(f.Finished, "The run must finish before access changes");

            var expired = bonus ? Game with { DlcLicensed = false } : Game with { Trial = new(60, 60) };
            f.Tick(
                1f / 60,
                Vector2.Zero,
                expired.LicenseStatus == "ready",
                expired.DlcUnlocked,
                paused: true
            );
            CheckReset(f);
        }
    }

    [TestMethod]
    public void LossOfBaseAccessResetsActiveAndPausedFlights()
    {
        foreach (bool paused in new[] { false, true })
        {
            var f = new Flight();
            CollectNext(f);
            f.Tick(0.02f, Vector2.One, false, false, paused);
            CheckReset(f);
        }
    }

    [TestMethod]
    public void LossOfDlcOnlyResetsTheBonusCourse()
    {
        var f = new Flight();
        CollectNext(f);
        f.Tick(0.02f, Vector2.Zero, true, false, true);
        Check(f.Collected == 1 && f.Seconds > 0, "Base course remains intact");
        f.Reset(true);
        CollectNext(f);
        var uninstalled = Game with { DlcInstalled = false };
        f.Tick(0.02f, Vector2.One, uninstalled.LicenseStatus == "ready", uninstalled.DlcUnlocked, true);
        CheckReset(f);
        f.Tick(0.02f, Vector2.Zero, true, true, false);
        CheckReset(f);
    }
}
