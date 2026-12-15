using System.Text;

namespace SteamShim.Loader;

/// <summary>
/// Reads an export of a DLL file via PE parsing (without loading the DLL itself).
/// Returns the export's RVA so the target address inside the injected process can
/// be computed as module base + RVA.
/// </summary>
internal static class PeExports
{
    public static bool TryGetExportRva(string dllPath, string exportName, out uint rva)
    {
        rva = 0;
        try
        {
            byte[] data = File.ReadAllBytes(dllPath);
            uint U32(int off) => BitConverter.ToUInt32(data, off);
            ushort U16(int off) => BitConverter.ToUInt16(data, off);

            if (data.Length < 0x40 || U16(0) != 0x5A4D)
            {
                return false;
            }
            int lfanew = (int)U32(0x3C);
            if (U32(lfanew) != 0x00004550)
            {
                return false;
            }
            ushort machine = U16(lfanew + 4);
            bool plus = machine == 0x8664 || machine == 0xAA64;
            ushort sections = U16(lfanew + 6);
            ushort optionalSize = U16(lfanew + 20);
            int optionalStart = lfanew + 24;
            int dirOff = plus ? 0x70 : 0x60;
            uint exportRva = U32(optionalStart + dirOff);
            if (exportRva == 0)
            {
                return false;
            }

            int secStart = optionalStart + optionalSize;
            if (secStart + 40 * sections > data.Length)
            {
                return false;
            }

            long Rva2File(uint r)
            {
                for (int i = 0; i < sections; i++)
                {
                    int s = secStart + 40 * i;
                    uint vsize = U32(s + 8);
                    uint vaddr = U32(s + 12);
                    uint rawSize = U32(s + 16);
                    uint rawPtr = U32(s + 20);
                    if (r >= vaddr && r < vaddr + Math.Max(vsize, rawSize))
                    {
                        return rawPtr + (r - vaddr);
                    }
                }
                return r; // Header RVAs map to themselves.
            }

            int expFile = (int)Rva2File(exportRva);
            uint nameCount = U32(expFile + 0x18);
            uint functionsRva = U32(expFile + 0x1C);
            uint namesRva = U32(expFile + 0x20);
            uint ordinalsRva = U32(expFile + 0x24);
            if (nameCount == 0 || namesRva == 0 || functionsRva == 0)
            {
                return false;
            }

            int namesFile = (int)Rva2File(namesRva);
            int ordFile = (int)Rva2File(ordinalsRva);
            int funcsFile = (int)Rva2File(functionsRva);
            for (uint i = 0; i < nameCount; i++)
            {
                uint nameRva = U32(namesFile + 4 * (int)i);
                int nameFile = (int)Rva2File(nameRva);
                int end = nameFile;
                while (end < data.Length && data[end] != 0)
                {
                    end++;
                }
                string name = Encoding.ASCII.GetString(data, nameFile, end - nameFile);
                if (!string.Equals(name, exportName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (ordinalsRva == 0)
                {
                    return false;
                }
                ushort ordinal = U16(ordFile + 2 * (int)i);
                rva = U32(funcsFile + 4 * ordinal);
                return rva != 0;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
