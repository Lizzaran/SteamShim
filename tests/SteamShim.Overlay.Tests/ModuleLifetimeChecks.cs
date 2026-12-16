using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim.Overlay;

internal static partial class Program
{
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindLoadedModule(string name);

    private static void ProbeModuleLifetime(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "steam_api64.dll")
        {
            throw new ArgumentException("Expected the absolute path of the local SDK lifetime fixture.");
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
        var binding = BindAfterHostRelease(path);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Expect(binding.IsAlive, false);
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
        ProbeIdleBinding(path);
        ProbeFailedBinding(Path.Combine(Path.GetDirectoryName(path)!, "incomplete", "steam_api64.dll"));
        Console.WriteLine("PASS: SDK binding survives host unload and releases its module reference.");
    }

    private static unsafe void ProbeIdleBinding(string path)
    {
        var module = NativeLibrary.Load(path);
        try
        {
            var setPipe = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(module, "Fixture_SetPipe");
            setPipe(0);
            for (int i = 0; i < 2048; i++)
            {
                Expect(SteamClient.FromActiveApi(), null);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++)
            {
                if (SteamClient.FromActiveApi() != null)
                {
                    throw new InvalidOperationException("Idle SDK must not create a client.");
                }
            }
            Expect(GC.GetAllocatedBytesForCurrentThread() - before, 0L);
        }
        finally
        {
            NativeLibrary.Free(module);
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
    }

    private static void ProbeFailedBinding(string path)
    {
        var module = NativeLibrary.Load(path);
        try
        {
            try
            {
                SteamClient.FromLoadedApi();
                throw new InvalidOperationException("Expected missing SDK exports.");
            }
            catch (EntryPointNotFoundException) { }
        }
        finally
        {
            NativeLibrary.Free(module);
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BindAfterHostRelease(string path)
    {
        var module = NativeLibrary.Load(path);
        SteamClient? client;
        try
        {
            client = SteamClient.FromActiveApi();
            Expect(client != null, true);
        }
        finally
        {
            NativeLibrary.Free(module);
        }

        // Check the handle before invoking any saved pointer: the old binding
        // fails this assertion without executing code from an unloaded module.
        Expect(FindLoadedModule("steam_api64.dll"), module);
        Expect(client!.CurrentPipe, 17);
        Expect(client.CheckOverlay(), OverlayResult.Enabled);
        var weak = new WeakReference(client);
        GC.KeepAlive(client);
        return weak;
    }
}
