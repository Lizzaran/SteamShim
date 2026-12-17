using System.ComponentModel;
using System.Text;
using SteamShim.Overlay;

internal static partial class Program
{
    private static unsafe void CheckDiagnostics()
    {
        const string operation = "Café 😀";
        Expect(
            OverlayExports.Invoke(static () => OverlayResult.RendererMissing, operation),
            (int)OverlayResult.RendererMissing
        );
        var required = OverlayDiagnostics.Copy(0, 0);
        var bytes = new byte[required + 4];
        fixed (byte* pointer = bytes)
        {
            for (int capacity = 1; capacity <= required; capacity++)
            {
                bytes.AsSpan().Fill(0x5a);
                Expect(OverlayDiagnostics.Copy((nint)pointer, capacity), required);
                var end = bytes.AsSpan(0, capacity).IndexOf((byte)0);
                Expect(end >= 0, true);
                _ = new UTF8Encoding(false, true).GetString(bytes.AsSpan(0, end));
                Expect(bytes[capacity], (byte)0x5a);
            }
            Expect(
                Encoding
                    .UTF8.GetString(bytes.AsSpan(0, required - 1))
                    .StartsWith(operation, StringComparison.Ordinal),
                true
            );
        }
        Expect(OverlayDiagnostics.Copy(0, 1), -1);
        Expect(OverlayDiagnostics.Copy(0, -1), -1);
        Expect(
            OverlayExports.Invoke(static () => throw new Win32Exception(126), "load"),
            (int)OverlayResult.InitializationFailed
        );
        Expect(
            OverlayExports.Invoke(static () => throw new EntryPointNotFoundException(), "bind"),
            (int)OverlayResult.IncompatibleApi
        );
        Expect(
            OverlayExports.Invoke(
                static () => throw new InvalidOperationException("do-not-retain"),
                "status"
            ),
            (int)OverlayResult.UnexpectedError
        );
        var before = OverlayDiagnostics.Copy(0, 0);
        Task.Run(() =>
            {
                OverlayDiagnostics.Clear();
                Expect(OverlayDiagnostics.Copy(0, 0), 1);
            })
            .GetAwaiter()
            .GetResult();
        Expect(OverlayDiagnostics.Copy(0, 0), before);
        Expect(OverlayExports.Invoke(static () => OverlayResult.Ok, "ok"), 0);
        Expect(OverlayDiagnostics.Copy(0, 0), 1);

        Func<OverlayResult> poll = static () => OverlayResult.NotInitialized;
        for (int i = 0; i < 2048; i++)
        {
            OverlayExports.Invoke(poll, "poll");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            OverlayExports.Invoke(poll, "poll");
        }
        Expect(GC.GetAllocatedBytesForCurrentThread() - allocated, 0L);

        // Truncation must not split a surrogate pair at the 512-unit boundary.
        var longOperation = new string('a', 511) + "😀" + new string('b', 32);
        Expect(
            OverlayExports.Invoke(() => OverlayResult.RendererMissing, longOperation),
            (int)OverlayResult.RendererMissing
        );
        var truncatedRequired = OverlayDiagnostics.Copy(0, 0);
        var truncated = new byte[truncatedRequired];
        fixed (byte* pointer = truncated)
        {
            Expect(OverlayDiagnostics.Copy((nint)pointer, truncated.Length), truncatedRequired);
        }
        var decoded = new UTF8Encoding(false, true).GetString(truncated, 0, truncatedRequired - 1);
        Expect(decoded, new string('a', 511));

        // Idle polling with no SDK module must stay allocation-free even on the
        // Toolhelp fallback path ( no steam_api* module is loaded here ).
        var probe = SteamApiLocator.FindSteamApiModule();
        if (probe == 0)
        {
            for (int i = 0; i < 2048; i++)
            {
                Expect(SteamClient.FromActiveApi(), null);
            }
            var idleBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++)
            {
                Expect(SteamClient.FromActiveApi(), null);
            }
            Expect(GC.GetAllocatedBytesForCurrentThread() - idleBefore, 0L);
        }
        else
        {
            SteamApiLocator.ReleaseModule(probe);
        }
    }
}
