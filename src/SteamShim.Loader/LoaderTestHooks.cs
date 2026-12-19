namespace SteamShim.Loader;

/// <summary>
/// Explicit, opt-in test mode for the environment hooks used by the loader
/// end-to-end suite. The published loader keeps the hooks compiled in so the
/// suite can exercise the real binary, but they are inert unless
/// <c>STEAMSHIM_LOADER_TEST_MODE=1</c> is set and the loader does not run with
/// a real elevated token. Production runs therefore keep the default
/// behavior; an elevated loader never honors a test hook.
/// </summary>
internal static class LoaderTestHooks
{
    internal const string ModeVariable = "STEAMSHIM_LOADER_TEST_MODE";

    private static readonly Lazy<bool> EnabledState = new(DetectEnabled);

    internal static bool Enabled => EnabledState.Value;

    private static bool DetectEnabled()
    {
        string? mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (!IsTrue(mode))
        {
            return false;
        }
        // A real elevated token must never honor an environment-only hook.
        return !TrustPolicy.RealElevated;
    }

    /// <summary>
    /// Returns the hook variable only while the explicit test mode is active.
    /// </summary>
    internal static string? Get(string name) => Enabled ? Environment.GetEnvironmentVariable(name) : null;

    internal static bool IsTrue(string? value) =>
        value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses a positive integer test override. Invalid or out-of-range values
    /// fall back to <paramref name="fallback"/>.
    /// </summary>
    internal static int GetInt(string name, int fallback, int minimum, int maximum)
    {
        string? raw = Get(name);
        if (int.TryParse(raw, out int value) && value >= minimum && value <= maximum)
        {
            return value;
        }
        return fallback;
    }
}
