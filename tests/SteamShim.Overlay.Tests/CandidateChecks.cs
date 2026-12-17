using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim.Overlay;

internal struct FakeAlternatives : ISteamApiModuleAlternatives
{
    private readonly nint[] handles;
    private int index;

    internal FakeAlternatives(params nint[] handles)
    {
        this.handles = handles;
        index = 0;
        Requests = 0;
    }

    // Number of candidates the coordinator actually asked for. Candidates
    // that were never requested were never pinned in the Win32 enumerator.
    internal int Requests { get; private set; }

    public bool MoveNext(out nint module)
    {
        Requests++;
        if (index < handles.Length)
        {
            module = handles[index++];
            return true;
        }
        module = 0;
        return false;
    }
}

internal static unsafe partial class Program
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZeroPipe() => 0;

    // R2-O-03 / R2-O-05: candidate ownership and selection run through a
    // test seam so alternatives can be simulated without native fixtures.
    private static void CheckCandidateSelection()
    {
        var active = Bind(Exports());
        var inactiveExports = Exports();
        inactiveExports["SteamAPI_GetHSteamPipe"] = (nint)(delegate* unmanaged[Cdecl]<int>)&ZeroPipe;
        var inactive1 = Bind(inactiveExports);
        var inactive2 = Bind(inactiveExports);

        // Pipe 0 on the first candidate must not stop the search for an
        // active alternative.
        var alternatives = new FakeAlternatives(2, 3);
        SteamClient? BindCandidate(nint module, bool requireActive) =>
            module switch
            {
                1 => null,
                2 => throw new EntryPointNotFoundException("decoy"),
                3 => active,
                _ => null,
            };
        var selected = SteamClient.BindCandidates(true, 1, ref alternatives, BindCandidate);
        Expect(selected, active);
        Expect(alternatives.Requests, 2);

        // Every candidate inactive: null ( NotInitialized ), no exception.
        var inactiveOnly = new FakeAlternatives(2);
        SteamClient? InactiveOnly(nint module, bool requireActive) => null;
        Expect(SteamClient.BindCandidates(true, 1, ref inactiveOnly, InactiveOnly), null);
        Expect(inactiveOnly.Requests, 2);

        // An incompatible candidate must not mask a loaded-but-inactive SDK.
        var mixed = new FakeAlternatives(2);
        SteamClient? Mixed(nint module, bool requireActive) =>
            module == 1 ? throw new EntryPointNotFoundException("decoy") : null;
        Expect(SteamClient.BindCandidates(true, 1, ref mixed, Mixed), null);

        // Only incompatible candidates: keep the failure for IncompatibleApi.
        var incompatible = new FakeAlternatives(2);
        SteamClient? Incompatible(nint module, bool requireActive) =>
            throw new EntryPointNotFoundException("missing export");
        try
        {
            _ = SteamClient.BindCandidates(true, 1, ref incompatible, Incompatible);
            throw new InvalidOperationException("Expected incompatible candidates to throw.");
        }
        catch (EntryPointNotFoundException) { }
        Expect(incompatible.Requests, 2);

        // A first-candidate hit never requests (or pins) another module.
        var untouched = new FakeAlternatives(5);
        SteamClient? FirstActive(nint module, bool requireActive) =>
            module == 3 ? active : throw new InvalidOperationException("unexpected candidate");
        Expect(SteamClient.BindCandidates(true, 3, ref untouched, FirstActive), active);
        Expect(untouched.Requests, 0);

        // Initialize prefers an active candidate over an earlier inactive
        // binding so it attaches to the game's session.
        var loadedAlternatives = new FakeAlternatives(2);
        SteamClient? Loaded(nint module, bool requireActive) =>
            module switch
            {
                1 => inactive1,
                2 => active,
                _ => throw new InvalidOperationException("unexpected candidate"),
            };
        Expect(SteamClient.BindCandidates(false, 1, ref loadedAlternatives, Loaded), active);
        Expect(loadedAlternatives.Requests, 1);

        // No active candidate: keep the first bindable inactive binding and
        // release the later ones.
        var fallbackAlternatives = new FakeAlternatives(2);
        SteamClient? NoActive(nint module, bool requireActive) =>
            module switch
            {
                1 => inactive1,
                2 => inactive2,
                _ => throw new InvalidOperationException("unexpected candidate"),
            };
        Expect(SteamClient.BindCandidates(false, 1, ref fallbackAlternatives, NoActive), inactive1);
        Expect(fallbackAlternatives.Requests, 2);

        // Incompatible first module, bindable inactive alternative: Initialize
        // still has a usable binding to start an overlay-owned session.
        var failureThenInactive = new FakeAlternatives(2);
        SteamClient? FailureThenInactive(nint module, bool requireActive) =>
            module == 1 ? throw new EntryPointNotFoundException("decoy") : inactive1;
        Expect(SteamClient.BindCandidates(false, 1, ref failureThenInactive, FailureThenInactive), inactive1);
    }

    // R2-O-05: the end result of the candidate loop is what the public
    // exports report ( -7 only for exports that are truly incompatible ).
    private static void CheckCandidateErrorMapping()
    {
        static OverlayResult Incompatible()
        {
            var alternatives = new FakeAlternatives(0);
            _ = SteamClient.BindCandidates(true, 1, ref alternatives, static (_, _) =>
                throw new EntryPointNotFoundException("missing export")
            );
            return OverlayResult.Ok;
        }

        static OverlayResult Inactive()
        {
            var alternatives = new FakeAlternatives(0);
            var client = SteamClient.BindCandidates(true, 1, ref alternatives, static (_, _) => null);
            var session = new OverlaySession();
            return session.CheckOverlay(() => client);
        }

        Expect(OverlayExports.Invoke(Incompatible, "IsEnabled"), (int)OverlayResult.IncompatibleApi);
        Expect(OverlayExports.Invoke(Inactive, "IsEnabled"), (int)OverlayResult.NotInitialized);
    }
}
