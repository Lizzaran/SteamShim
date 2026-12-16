using System.ComponentModel;
using System.Text;
using SteamShim.Overlay;

internal static partial class Program
{
    private static unsafe void CheckDiagnostics()
    {
        const string operation = "Grüße 😀";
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
    }
}
