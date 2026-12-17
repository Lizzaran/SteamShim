using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Loader.Tests;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestPing")]
    public static int Ping() => 42;

    // Bootstrap-style export ( same contract as SteamShim_Attach: called by the
    // loader on a Windows thread AFTER the module was loaded, receives the
    // module base ). Writes a marker so scenarios can prove that the bootstrap
    // call actually happened inside the target - including the debug loop path.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrap", CallConvs = [typeof(CallConvCdecl)])]
    public static int Bootstrap(IntPtr module)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"bootstrap_{Environment.ProcessId}.txt"),
                $"module=0x{module:X}"
            );
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // Bootstrap export that reports failure ( return value 0 ). The loader must
    // treat this as a failed injection, not log "Injected:".
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrapZero", CallConvs = [typeof(CallConvCdecl)])]
    public static int BootstrapZero(IntPtr module) => 0;

    // Bootstrap export that outlives the loader's 20 s call timeout.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrapSlow", CallConvs = [typeof(CallConvCdecl)])]
    public static int BootstrapSlow(IntPtr module)
    {
        Thread.Sleep(30000);
        return 1;
    }

    // R2-L-12 fixture: a bootstrap export that, when LOADERTEST_DELAYED_MAP=1
    // is set in the target's environment, reads the per-process HideModule
    // mapping only after 2.1 s ( beyond the old 2 s release timeout ) and marks
    // it consumed. A bootstrap export is used instead of a module initializer
    // because NativeAOT libraries do not reliably run managed initializers on
    // LoadLibraryW.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestDelayedConsume", CallConvs = [typeof(CallConvCdecl)])]
    public static int StartDelayedMapConsumer(IntPtr module)
    {
        if (Environment.GetEnvironmentVariable("LOADERTEST_DELAYED_MAP") == "1")
        {
            var consumer = new Thread(DelayedMapConsumer) { IsBackground = true };
            consumer.Start();
        }
        return 1;
    }

    private static void DelayedMapConsumer()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            Thread.Sleep(2100);
            int pid = Environment.ProcessId;
            byte[] hash = SHA256.HashData(
                Encoding.UTF8.GetBytes("SteamShim.IniMap.v1:" + pid.ToString(CultureInfo.InvariantCulture))
            );
            string name = @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
            using var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
            using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            int length = view.ReadInt32(0);
            if (length < 0 || length > view.Capacity - 8)
                return;
            byte[] payload = new byte[length];
            view.ReadArray(8, payload, 0, length);
            view.Write(5, (byte)1);
            view.Flush();
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"map_{pid}.txt"), Encoding.UTF8.GetString(payload));
        }
        catch
        {
            // Map already gone ( old 2 s release ) or not created: no marker.
        }
    }
}
