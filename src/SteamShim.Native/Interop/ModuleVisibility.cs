namespace SteamShim;

public static unsafe partial class Native
{
    // Offsets and pointer counts for the existing Windows x64 loader walk.
    private static class PebLayout
    {
        public const int ProcessInformationPointers = 6;
        public const int PebPointerIndex = 1;
        public const int LoaderDataOffset = 0x18;
        public const int LoadOrderListOffset = 0x10;
        public const int ModuleBaseOffset = 0x30;
        public const int LastListLinkOffset = 0x20;
        public const int ListLinkStride = 0x10;
        public const int FullDllNameLengthOffset = 0x48;
        public const int FullDllNameBufferOffset = 0x50;
        public const int BaseDllNameLengthOffset = 0x58;
        public const int BaseDllNameBufferOffset = 0x60;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualProtect(nint address, nint size, uint newProtect, ref uint oldProtect);

    /// <summary>
    /// Shared PEB walk: finds this module's entry in the loader's
    /// InLoadOrderModuleList. Querying ProcessBasicInformation avoids embedding
    /// a GS-register thunk. Throws when the module is not registered.
    /// </summary>
    private static nint* FindLoaderEntry(nint module)
    {
        nint* information = stackalloc nint[PebLayout.ProcessInformationPointers];
        uint returned = 0;
        var status = NtQueryInformationProcess(
            -1,
            0,
            information,
            (uint)(PebLayout.ProcessInformationPointers * sizeof(nint)),
            &returned
        );
        if (status != 0)
        {
            throw new IOException("Failed to query PEB");
        }

        var peb = (byte*)information[PebLayout.PebPointerIndex];
        var ldr = *(byte**)(peb + PebLayout.LoaderDataOffset);
        var head = (nint*)(ldr + PebLayout.LoadOrderListOffset);
        for (var entry = (nint*)head[0]; entry != head; entry = (nint*)entry[0])
        {
            if (*(nint*)((byte*)entry + PebLayout.ModuleBaseOffset) == module)
            {
                return entry;
            }
        }

        throw new IOException("Failed to hide DLL from PEB");
    }

    private static void HideModuleFromPeb(nint module)
    {
        // The native helper unlinks this module from the three PEB loader lists.
        UnlinkEntry(FindLoaderEntry(module));
    }

    /// <summary>
    /// Full module cloaking: unlinks the entry from all three PEB lists, wipes
    /// the entry's path/name buffers and erases the instance's PE headers.
    /// Invoked lazily, AFTER the steam_api has loaded the module via the
    /// redirect.
    /// </summary>
    internal static void CloakModule(nint module)
    {
        // The PebLayout below is verified for x64 only ( PEB.Ldr at +0x18 ).
        // On x86 that offset is ProcessHeap - the walk would dereference heap
        // memory as PEB_LDR_DATA. Refuse to cloak instead of corrupting memory.
        if (!Environment.Is64BitProcess)
        {
            DebugLog("HideModule: PEB cloaking is x64-only - skipped on x86.");
            return;
        }

        var entry = FindLoaderEntry(module);
        WipeEntryString(entry, PebLayout.FullDllNameLengthOffset, PebLayout.FullDllNameBufferOffset);
        WipeEntryString(entry, PebLayout.BaseDllNameLengthOffset, PebLayout.BaseDllNameBufferOffset);
        UnlinkEntry(entry);
        EraseModuleHeaders(module);
    }

    private static void UnlinkEntry(nint* entry)
    {
        for (int offset = 0; offset <= PebLayout.LastListLinkOffset; offset += PebLayout.ListLinkStride)
        {
            var link = (nint*)((byte*)entry + offset);
            ((nint*)link[1])[0] = link[0];
            ((nint*)link[0])[1] = link[1];
            link[0] = (nint)link;
            link[1] = (nint)link;
        }
    }

    private static void WipeEntryString(nint* entry, int lengthOffset, int bufferOffset)
    {
        var length = *(ushort*)((byte*)entry + lengthOffset);
        var buffer = *(nint*)((byte*)entry + bufferOffset);
        if (buffer == 0 || length == 0 || length > 4096)
        {
            return;
        }

        ZeroMemory(buffer, length);
    }

    private static void EraseModuleHeaders(nint module)
    {
        // Erase the PE headers: signature-based module scans and memory dumps
        // no longer see an 'MZ'/'PE' afterwards; code and IAT stay untouched.
        ZeroMemory(module, 0x400);
    }

    private static void ZeroMemory(nint address, int length)
    {
        uint oldProtect = 0;
        if (VirtualProtect(address, length, PageReadWrite, ref oldProtect) == 0)
        {
            return;
        }

        var p = (byte*)address;
        for (int i = 0; i < length; i++)
        {
            p[i] = 0;
        }

        VirtualProtect(address, length, oldProtect, ref oldProtect);
    }
}
