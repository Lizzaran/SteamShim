using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private sealed class InterfaceContext(FixRuntime runtime)
    {
        // References stay fixed; each service retains its existing shared data
        // while result/query handles and async read filenames stay per wrapper.
        public readonly LocalInventory Inventory = runtime.Inventory.NewContext();
        public readonly LocalWorkshop Workshop = runtime.Workshop.NewContext();
        public readonly LocalLeaderboards Leaderboards = new(runtime.Callbacks);
        public readonly Dictionary<ulong, string> AsyncReadFileNames = [];
    }

    private static InterfaceContext GetInterfaceContext(nint self) =>
        (InterfaceContext)GCHandle.FromIntPtr(((InterfaceWrapper*)self)->ContextHandle).Target!;

    private static LocalLeaderboards GetInterfaceLeaderboards(nint self) =>
        GetInterfaceContext(self).Leaderboards;
}
