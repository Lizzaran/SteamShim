using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Offsets for the native loader walk. The structure sizes differ between
    // x64 and x86 (LIST_ENTRY is 16 vs. 8 bytes); all offsets are therefore
    // selected at runtime. Before this existed the walk was x64-only because
    // PEB.Ldr on x86 (+0x0C) points at ProcessHeap in the x64 layout.
    private static class PebLayout
    {
        public const int ProcessInformationPointers = 6;
        public const int PebPointerIndex = 1;
        public static int LoaderDataOffset => Environment.Is64BitProcess ? 0x18 : 0x0C;
        public static int LoadOrderListOffset => Environment.Is64BitProcess ? 0x10 : 0x0C;
        public static int ModuleBaseOffset => Environment.Is64BitProcess ? 0x30 : 0x18;
        public static int LastListLinkOffset => Environment.Is64BitProcess ? 0x20 : 0x10;
        public static int ListLinkStride => Environment.Is64BitProcess ? 0x10 : 0x08;
        public static int FullDllNameLengthOffset => Environment.Is64BitProcess ? 0x48 : 0x24;
        public static int FullDllNameBufferOffset => Environment.Is64BitProcess ? 0x50 : 0x28;
        public static int BaseDllNameLengthOffset => Environment.Is64BitProcess ? 0x58 : 0x2C;
        public static int BaseDllNameBufferOffset => Environment.Is64BitProcess ? 0x60 : 0x30;
    }

    private const uint ModuleHandlePin = 0x00000001;
    private const int ModulePinnedState = 1;
    private static int modulePinState;

    /// <summary>
    /// Test seam: runs instead of the loader pin query. Returning false
    /// simulates a pin failure through the production error path. Production
    /// never sets it.
    /// </summary>
    internal static Func<bool>? PinModuleOperation { get; set; }

    /// <summary>
    /// True once the process-lifetime pin reference is held. The pin is
    /// independent of HideModule; a failed attempt leaves this false so the
    /// cloak orchestration can refuse to hide the module.
    /// </summary>
    internal static bool ModulePinHeld => Volatile.Read(ref modulePinState) == ModulePinnedState;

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
        // Modifying the loader lists requires the Windows loader lock.
        UnderLoaderLock(() => UnlinkEntry(FindLoaderEntry(module)));
    }

    /// <summary>
    /// Pins a module in memory before it leaves the loader lists. A hidden
    /// module can no longer be found by name, so a later LoadLibrary redirect
    /// must hand out the already loaded handle; pinning keeps that handle
    /// alive even if the game later calls FreeLibrary on it. The pin is taken
    /// once per process and is independent of HideModule: the default
    /// configuration also needs a permanent reference. A failure throws so
    /// the attach can record it; PEB hiding is skipped while no pin is held.
    /// A racing first caller can take an extra permanent reference; that is
    /// harmless and avoids holding a managed lock around the loader call.
    /// </summary>
    internal static void PinModule()
    {
        if (Volatile.Read(ref modulePinState) == ModulePinnedState)
        {
            return;
        }

        var pinned = PinModuleOperation is { } operation
            ? operation()
            : GetModuleHandleExW(
                ModuleHandlePin | ModuleHandleFromAddress,
                (nint)(delegate* unmanaged[Cdecl]<nint>)&SteamShimExport,
                out _
            );
        if (!pinned)
        {
            throw new IOException(
                $"Module pinning failed (Win32 {Marshal.GetLastWin32Error()}); "
                    + "the module stays loadable only while references exist."
            );
        }

        Volatile.Write(ref modulePinState, ModulePinnedState);
        DebugLog("Module pinned permanently (loader reference independent of HideModule).");
    }

    /// <summary>
    /// Attach-time permanent pin. Pin failure is recorded and swallowed so
    /// the emulation still starts; the cloak orchestration retries the pin
    /// and refuses to hide the module while it is not held.
    /// </summary>
    internal static void PinModuleForAttach()
    {
        try
        {
            PinModule();
        }
        catch (Exception error)
        {
            DebugLog($"Attach: permanent module pin failed ({error.Message}); continuing without a pin.");
            RecordError(error);
        }
    }

    /// <summary>
    /// Hides the module from the PEB loader lists and wipes the entry's
    /// name/path buffers. The PE headers stay intact: the real steam_api calls
    /// GetProcAddress(module, "CreateInterface") on the module handle for every
    /// interface creation and for Steam re-initialisation. Erasing the headers
    /// would break real games after their first interface wrap.
    /// </summary>
    internal static void HideModuleEntry(nint module)
    {
        // Never mutate the loader lists protocol-free while other threads may
        // load or unload modules; take the Windows loader lock around the edit.
        UnderLoaderLock(() => HideModuleEntryUnderLoaderLock(module));
    }

    /// <summary>
    /// Hides a module entry when the caller already holds the loader lock
    /// ( the module initializer / early-cloak path runs under the loader lock ).
    /// </summary>
    internal static void HideModuleEntryUnderLoaderLock(nint module)
    {
        var entry = FindLoaderEntry(module);
        WipeEntryString(entry, PebLayout.FullDllNameLengthOffset, PebLayout.FullDllNameBufferOffset);
        WipeEntryString(entry, PebLayout.BaseDllNameLengthOffset, PebLayout.BaseDllNameBufferOffset);
        UnlinkEntry(entry);
    }

    private static void UnderLoaderLock(Action action)
    {
        // LdrLockLoaderLock is recursive for the owning thread; callers that
        // already hold the loader lock should use the *UnderLoaderLock helper.
        var status = LdrLockLoaderLock(0, out _, out var cookie);
        if (status < 0)
        {
            throw new IOException($"Failed to acquire the loader lock (0x{status:X8}).");
        }
        try
        {
            action();
        }
        finally
        {
            LdrUnlockLoaderLock(0, cookie);
        }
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

    private static void ZeroMemory(nint address, int length)
    {
        if (!VirtualProtect(address, (nuint)length, PageReadWrite, out uint oldProtect))
        {
            return;
        }

        var p = (byte*)address;
        for (int i = 0; i < length; i++)
        {
            p[i] = 0;
        }

        _ = VirtualProtect(address, (nuint)length, oldProtect, out _);
    }
}
