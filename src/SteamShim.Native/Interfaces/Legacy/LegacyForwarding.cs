using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // The thunk cache is shared by static and dynamic table builds. It lives
    // in a nested type so its fields are initialized on first access even
    // when generated static tables call GetLegacyForwardingThunk from their
    // own type initializer. The cache guards itself: legacy lookup code
    // reaches it from other paths as well, and a torn build/insert race would
    // hand out a half-initialized thunk.
    private static class ForwardingThunkCache
    {
        internal static readonly object Gate = new();
        internal static readonly Dictionary<int, nint> Thunks = [];
    }

    private static nint GetLegacyForwardingThunk(int originalSlot, bool duplicateR8 = false)
    {
        lock (ForwardingThunkCache.Gate)
        {
            var cacheKey = originalSlot | (duplicateR8 ? 0x10000 : 0);
            if (ForwardingThunkCache.Thunks.TryGetValue(cacheKey, out var cachedThunk))
            {
                return cachedThunk;
            }

            var machineCode = new List<byte>();
            if (sizeof(nint) == 4)
            {
                // x86-thiscall->thiscall: NOTE two x86 peculiarities - pointers are
                // 4 bytes ( the original sits at +4 inside the wrapper, slot
                // distance is slot*4 ) and this travels in ECX: the original MUST
                // be moved into ECX, otherwise the real method receives the
                // wrapper as its this ( x64 equivalent: mov rcx,[rcx+8] ).
                //   mov eax,[ecx+4]   ; original from the wrapper
                //   mov edx,[eax]     ; original vtable
                //   mov ecx,eax       ; this = original ( thiscall! )
                //   jmp [edx+slot*4]  ; same slot position, the target does the cleanup
                machineCode.AddRange([0x8B, 0x41, 0x04, 0x8B, 0x10, 0x8B, 0xC8, 0xFF, 0xA2]);
                machineCode.AddRange(BitConverter.GetBytes(originalSlot * 4));
            }
            else
            {
                // x64: mov rcx,[rcx+8] restores the original this, mov rax,[rcx]
                // loads its vtable, the jump inherits the stack arguments.
                machineCode.AddRange([0x48, 0x8B, 0x49, 8, 0x48, 0x8B, 1]);
                if (duplicateR8)
                {
                    machineCode.AddRange([0x45, 0x8B, 0xC8]);
                }

                machineCode.AddRange([0xFF, 0xA0]);
                machineCode.AddRange(BitConverter.GetBytes(originalSlot * 8));
            }

            var thunkAddress = VirtualAlloc(
                0,
                ForwardingThunkAllocationBytes,
                CommitAndReserveMemory,
                PageReadWrite
            );
            if (thunkAddress == 0)
            {
                throw new OutOfMemoryException();
            }

            Marshal.Copy(machineCode.ToArray(), 0, thunkAddress, machineCode.Count);
            if (!VirtualProtect(thunkAddress, ForwardingThunkAllocationBytes, PageExecuteRead, out _))
            {
                throw new IOException("VirtualProtect failed");
            }

            FlushInstructionCache(-1, thunkAddress, (nuint)machineCode.Count);
            ForwardingThunkCache.Thunks[cacheKey] = thunkAddress;
            return thunkAddress;
        }
    }
}
