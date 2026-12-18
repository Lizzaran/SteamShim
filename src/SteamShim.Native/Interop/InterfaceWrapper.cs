using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceWrapper
    {
        public nint Vtable;
        public nint Original;
        public nint ContextHandle;

        // Optional dynamic-table slot map ( int[DynamicTableSlots], -1 =
        // identity ). Vtable/Original/ContextHandle keep their positions.
        public nint SlotMap;
    }
}
