using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeModuleRange
    {
        public nint Start;
        public nint End;
        public uint Protection;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInventoryItem
    {
        public ulong InstanceId;
        public int DefinitionId;
        public ushort Quantity;
        public ushort Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCallbackMessage
    {
        public int User;
        public int CallbackId;
        public nint Payload;
        public int PayloadSize;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInformation
    {
        public nint Base;
        public uint Size;
        public nint Entry;
    }
}
