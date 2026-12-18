using System.Runtime.CompilerServices;

internal static partial class Program
{
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}");
            return 2;
        }
    }

    private static int Run(string[] args)
    {
        if (args is ["--probe-lifetime", var fixture])
        {
            ProbeModuleLifetime(fixture);
            return 0;
        }
        if (args is ["--probe-sdk" or "--probe-sample", var path, var hash])
        {
            ProbeSdk(path, hash, sample: args[0] == "--probe-sample");
            return 0;
        }

        if (args is ["--check-renderers", _, ..])
        {
            bool failed = false;
            foreach (var renderer in args.AsSpan(1))
            {
                try
                {
                    CheckRendererFile(renderer);
                }
                catch (Exception error)
                {
                    failed = true;
                    Console.Error.WriteLine($"FAIL {renderer}: {error.Message}");
                }
            }
            return failed ? 1 : 0;
        }

        if (args is ["--benchmark"])
        {
            return RunBenchmark();
        }

        if (args is ["--count"])
        {
            // Build-Overlay compares this with the test run so the expected
            // scenario count cannot drift from Program.Cases.
            Console.WriteLine(Cases.Count);
            return 0;
        }

        if (args.Length != 0)
        {
            throw new ArgumentException(
                "Expected no arguments, --count, --benchmark, --check-renderers <paths>, or --probe-sdk/--probe-sample <absolute DLL path> <SHA256>"
            );
        }

        int failures = 0;
        foreach (var (name, action) in Cases)
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }
        if (failures != 0 || Cases.Count == 0)
        {
            Console.Error.WriteLine($"Failed {failures} out of {Cases.Count} scenarios.");
            return 1;
        }

        Console.WriteLine($"PASS: {Cases.Count} offline overlay scenarios");
        return 0;
    }

    internal static readonly IReadOnlyDictionary<string, Action> Cases = CreateCases();

    private static Dictionary<string, Action> CreateCases()
    {
        Action[] scenarios =
        [
            CheckInstallation,
            CheckInstallationMismatch,
            CheckInvalidPathCharacters,
            CheckOverlongRegistryPaths,
            CheckRegisteredLocations,
            CheckRegistryAccess,
            CheckConflictingInstallations,
            CheckHostProvidedOverlay,
            CheckRendererPaths,
            CheckAutomaticSession,
            CheckHeader,
            CheckDiagnostics,
            CheckLegacySdk,
            CheckTransitionSdk,
            CheckFlatSdk,
            CheckMissingExports,
            CheckFutureSdk,
            CheckQueryOnlySdk,
            CheckUpdatedRenderer,
            CheckSessionRecovery,
            CheckOwnedSession,
            CheckHostSession,
            CheckFailedStarts,
            CheckSessionReplacement,
            CheckRestartAfterStop,
            CheckMissingOverlayMethod,
            CheckRepeatedCalls,
            CheckSamePipeBinding,
            CheckShutdownAfterFailure,
            CheckMixedCalls,
            CheckTenThousandStarts,
            CheckPollingAllocations,
            CheckExportPollingAllocations,
            CheckFailedPipeAfterStart,
            CheckFailedPipeOnStop,
            CheckReentrantShutdown,
            CheckCandidateSelection,
            CheckCandidateErrorMapping,
            CheckShimRedirectDetection,
            CheckInstallDirectoryCandidates,
            CheckInstallationShortPaths,
            CheckRegisteredRunningClient,
            CheckColdStartWitnessOrdering,
            CheckForeignRunningClientWitness,
            CheckRendererLoadFailureFallback,
            CheckIdleDiscoveryCache,
            CheckLoadedClientWitnessFallback,
            CheckActiveProcessReadDeniedWitness,
            CheckAuthenticatedClientWitness,
            CheckClientPathChannel,
            CheckAuthenticatedModuleResolution,
            CheckOwnedSessionContract,
            CheckStartFailureDisposal,
            CheckOwnedSessionPredecessor,
            CheckStopStartReentrancy,
            CheckOverlayDiscoveryDisposal,
        ];

        var cases = scenarios.ToDictionary(s => s.Method.Name, StringComparer.Ordinal);
        AddCompatibilityCases(cases);
        return cases;
    }

    private static void Expect<T>(
        T actual,
        T expected,
        [CallerArgumentExpression(nameof(actual))] string? expression = null
    )
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            throw new InvalidOperationException($"{expression}: expected {expected}, received {actual}");
        }
    }
}
