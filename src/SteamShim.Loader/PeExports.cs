using System.Text;

namespace SteamShim.Loader;

/// <summary>
/// Reads an export of a DLL file via PE parsing (without loading the DLL itself).
/// Returns the export's RVA so the target address inside the injected process can
/// be computed as module base + RVA. All offsets are range-checked against the
/// file size and forwarded exports are rejected instead of being returned as code.
/// </summary>
internal static class PeExports
{
    private const long MaximumFileBytes = 256L * 1024 * 1024;

    public static bool TryGetExportRva(string dllPath, string exportName, out uint rva) =>
        TryGetExportRvaCore(dllPath, exportName, 0, out rva);

    /// <summary>
    /// Resolves an export by ordinal ( EAT index + base ) for the final x64
    /// SteamShim.dll whose control-export names are hidden from the name table.
    /// Forwarded exports are rejected exactly like in the name-based lookup.
    /// </summary>
    public static bool TryGetExportRvaByOrdinal(string dllPath, uint exportOrdinal, out uint rva) =>
        TryGetExportRvaCore(dllPath, null, exportOrdinal, out rva);

    private static bool TryGetExportRvaCore(
        string dllPath,
        string? exportName,
        uint exportOrdinal,
        out uint rva
    )
    {
        rva = 0;
        try
        {
            var info = new FileInfo(dllPath);
            if (!info.Exists || info.Length < 0x40 || info.Length > MaximumFileBytes)
            {
                return false;
            }
            byte[] data = File.ReadAllBytes(dllPath);
            return TryParse(data, exportName, exportOrdinal, out rva);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryParse(byte[] data, string? exportName, uint exportOrdinal, out uint rva)
    {
        rva = 0;
        long length = data.Length;

        bool ReadU16(long offset, out ushort value)
        {
            value = 0;
            if (offset < 0 || offset > length - 2)
            {
                return false;
            }
            value = BitConverter.ToUInt16(data, (int)offset);
            return true;
        }

        bool ReadU32(long offset, out uint value)
        {
            value = 0;
            if (offset < 0 || offset > length - 4)
            {
                return false;
            }
            value = BitConverter.ToUInt32(data, (int)offset);
            return true;
        }

        if (!ReadU16(0, out var dosMagic) || dosMagic != 0x5A4D)
        {
            return false;
        }
        if (!ReadU32(0x3C, out var ntHeaderRaw))
        {
            return false;
        }
        long ntHeader = ntHeaderRaw;
        if (ntHeader < 0x40 || ntHeader > length - 24)
        {
            return false;
        }
        if (!ReadU32(ntHeader, out var signature) || signature != 0x00004550)
        {
            return false;
        }
        if (!ReadU16(ntHeader + 4, out var machine))
        {
            return false;
        }
        bool plus = machine == 0x8664 || machine == 0xAA64;
        if (!ReadU16(ntHeader + 6, out var sectionCount) || !ReadU16(ntHeader + 20, out var optionalSize))
        {
            return false;
        }
        long optionalStart = ntHeader + 24;
        long directoryOffset = plus ? 0x70 : 0x60;
        if (optionalSize < directoryOffset + 8 || optionalStart + directoryOffset + 8 > length)
        {
            return false;
        }
        if (!ReadU32(optionalStart + directoryOffset, out var exportRva) || exportRva == 0)
        {
            return false;
        }
        if (!ReadU32(optionalStart + directoryOffset + 4, out var exportSize))
        {
            return false;
        }
        long sectionTable = optionalStart + optionalSize;
        long sectionBytes = 40L * sectionCount;
        if (
            optionalStart < 0
            || sectionTable < 0
            || sectionBytes < 0
            || sectionTable > length
            || sectionBytes > length - sectionTable
        )
        {
            return false;
        }

        // Map an RVA to a file offset using the section table; header RVAs map
        // to themselves when they still lie inside the file.
        bool RvaToFile(uint value, out long fileOffset)
        {
            fileOffset = 0;
            for (int index = 0; index < sectionCount; index++)
            {
                long section = sectionTable + 40L * index;
                if (
                    !ReadU32(section + 8, out var virtualSize)
                    || !ReadU32(section + 12, out var virtualAddress)
                    || !ReadU32(section + 16, out var rawSize)
                    || !ReadU32(section + 20, out var rawPointer)
                )
                {
                    return false;
                }
                long span = Math.Max(virtualSize, rawSize);
                if (value >= virtualAddress && (ulong)value < (ulong)virtualAddress + (ulong)span)
                {
                    long offset = (long)rawPointer + ((long)value - virtualAddress);
                    if (offset < 0 || offset > length)
                    {
                        return false;
                    }
                    fileOffset = offset;
                    return true;
                }
            }
            if (value < length)
            {
                fileOffset = value;
                return true;
            }
            return false;
        }

        if (!RvaToFile(exportRva, out long exportFile) || exportFile > length - 40)
        {
            return false;
        }
        if (
            !ReadU32(exportFile + 0x10, out var exportBase)
            || !ReadU32(exportFile + 0x14, out var functionCount)
            || !ReadU32(exportFile + 0x18, out var nameCount)
            || !ReadU32(exportFile + 0x1C, out var functionsRva)
            || !ReadU32(exportFile + 0x20, out var namesRva)
            || !ReadU32(exportFile + 0x24, out var ordinalsRva)
        )
        {
            return false;
        }
        if (functionCount == 0 || functionCount > 1_000_000 || functionsRva == 0)
        {
            return false;
        }
        if (!RvaToFile(functionsRva, out long functionsFile) || functionsFile > length)
        {
            return false;
        }
        if (functionCount > (length - functionsFile) / 4)
        {
            return false;
        }

        bool IsForwarder(uint value) =>
            value == 0 || (value >= exportRva && (ulong)value < (ulong)exportRva + exportSize);

        if (exportName is null)
        {
            if (exportOrdinal < exportBase || exportOrdinal - exportBase >= functionCount)
            {
                return false;
            }
            if (
                !ReadU32(functionsFile + 4L * (exportOrdinal - exportBase), out var ordinalRva)
                || IsForwarder(ordinalRva)
            )
            {
                return false;
            }
            rva = ordinalRva;
            return true;
        }
        if (nameCount == 0 || nameCount > 1_000_000 || namesRva == 0 || ordinalsRva == 0)
        {
            return false;
        }
        if (!RvaToFile(namesRva, out long namesFile) || !RvaToFile(ordinalsRva, out long ordinalsFile))
        {
            return false;
        }
        if (
            namesFile > length
            || ordinalsFile > length
            || nameCount > (length - namesFile) / 4
            || nameCount > (length - ordinalsFile) / 2
        )
        {
            return false;
        }

        for (uint index = 0; index < nameCount; index++)
        {
            if (!ReadU32(namesFile + 4L * index, out var nameRva) || !RvaToFile(nameRva, out long nameFile))
            {
                return false;
            }
            long end = nameFile;
            while (end < length && data[end] != 0)
            {
                end++;
            }
            if (end >= length)
            {
                return false;
            }
            int nameLength = checked((int)(end - nameFile));
            if (
                nameLength != exportName.Length
                || !Encoding
                    .ASCII.GetBytes(exportName)
                    .AsSpan()
                    .SequenceEqual(data.AsSpan((int)nameFile, nameLength))
            )
            {
                continue;
            }
            if (!ReadU16(ordinalsFile + 2L * index, out var ordinal) || ordinal >= functionCount)
            {
                return false;
            }
            if (!ReadU32(functionsFile + 4L * ordinal, out var functionRva))
            {
                return false;
            }
            // A forwarder string lives inside the export directory: reject it
            // instead of handing its RVA to the target as a code address.
            if (IsForwarder(functionRva))
            {
                return false;
            }
            rva = functionRva;
            return true;
        }
        return false;
    }
}
