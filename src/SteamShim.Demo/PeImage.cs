using System.Buffers.Binary;
using System.Text;

namespace SteamShim.Demo;

// Minimal PE32/PE32+ reader for loaded-image checks. Expected bytes come from the file on disk
// with the same base relocations applied that the Windows loader applies to the image.
internal sealed class PeImage
{
    private const uint ExecuteFlag = 0x20000000;
    private const int MaximumCodeSectionSize = 0x10000000;

    private readonly byte[] data;
    private readonly RawSection[] sections;
    private readonly CodeSection[] codeSections;
    private readonly uint sizeOfHeaders;
    private readonly uint exportRva;
    private readonly uint exportSize;
    private readonly uint relocationRva;
    private readonly uint relocationSize;
    private readonly ulong imageBase;
    private readonly bool is64Bit;

    public uint SizeOfImage { get; }

    private readonly record struct RawSection(uint VirtualAddress, uint RawOffset, uint RawSize);

    private sealed record CodeSection(string Name, uint Rva, byte[] Expected);

    private PeImage(
        byte[] data,
        RawSection[] sections,
        CodeSection[] codeSections,
        uint sizeOfImage,
        uint sizeOfHeaders,
        ulong imageBase,
        uint exportRva,
        uint exportSize,
        uint relocationRva,
        uint relocationSize,
        bool is64Bit
    )
    {
        this.data = data;
        this.sections = sections;
        this.codeSections = codeSections;
        SizeOfImage = sizeOfImage;
        this.sizeOfHeaders = sizeOfHeaders;
        this.imageBase = imageBase;
        this.exportRva = exportRva;
        this.exportSize = exportSize;
        this.relocationRva = relocationRva;
        this.relocationSize = relocationSize;
        this.is64Bit = is64Bit;
    }

    public static PeImage? Load(string path, nint actualBase, out string error)
    {
        error = "";
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            error = "read";
            return null;
        }
        if (actualBase == 0)
        {
            error = "base";
            return null;
        }
        return Parse(data, actualBase, out error);
    }

    internal static PeImage? Parse(byte[] data, nint actualBase, out string error)
    {
        error = "";
        if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
        {
            error = "dos";
            return null;
        }
        uint peField = U32(data, 0x3C);
        if (peField > (uint)data.Length - 24)
        {
            error = "pe";
            return null;
        }
        int pe = (int)peField;
        ushort machine = U16(data, pe + 4);
        if (U32(data, pe) != 0x00004550 || (machine != 0x8664 && machine != 0x014C))
        {
            error = "machine";
            return null;
        }
        bool is64Bit = machine == 0x8664;
        int sectionCount = U16(data, pe + 6);
        int optionalSize = U16(data, pe + 20);
        int opt = pe + 24;
        int minimumOptionalSize = is64Bit ? 112 : 96;
        ushort magic = optionalSize >= 2 && InRange(opt, 2, data.Length) ? U16(data, opt) : (ushort)0;
        if (
            optionalSize < minimumOptionalSize
            || !InRange(opt, optionalSize, data.Length)
            || magic != (is64Bit ? 0x020B : 0x010B)
        )
        {
            error = "optional";
            return null;
        }
        ulong imageBase = is64Bit ? U64(data, opt + 24) : U32(data, opt + 28);
        uint sizeOfImage = U32(data, opt + 56);
        uint sizeOfHeaders = U32(data, opt + 60);
        int directoryOffset = opt + (is64Bit ? 112 : 96);
        uint directoryCount = U32(data, opt + (is64Bit ? 108 : 92));
        int directoryCapacity = (optionalSize - (is64Bit ? 112 : 96)) / 8;
        if (directoryCount > (uint)directoryCapacity)
            directoryCount = (uint)directoryCapacity;
        (uint Rva, uint Size) Directory(int index) =>
            index < directoryCount
                ? (U32(data, directoryOffset + index * 8), U32(data, directoryOffset + index * 8 + 4))
                : (0, 0);

        if (sectionCount <= 0)
        {
            error = "sections";
            return null;
        }
        int sectionTable = opt + optionalSize;
        if ((long)sectionTable + (long)sectionCount * 40 > data.Length)
        {
            error = "sections";
            return null;
        }

        var raw = new List<RawSection>(sectionCount);
        var code = new List<CodeSection>();
        for (int i = 0; i < sectionCount; i++)
        {
            int header = sectionTable + i * 40;
            uint virtualSize = U32(data, header + 8);
            uint virtualAddress = U32(data, header + 12);
            uint rawSize = U32(data, header + 16);
            uint rawOffset = U32(data, header + 20);
            uint characteristics = U32(data, header + 36);
            if (rawSize != 0 && ((long)rawOffset + rawSize > data.Length || rawOffset > int.MaxValue))
            {
                error = "raw";
                return null;
            }
            raw.Add(new(virtualAddress, rawOffset, rawSize));
            if ((characteristics & ExecuteFlag) == 0)
                continue;
            uint effectiveSize = virtualSize != 0 ? virtualSize : rawSize;
            if (effectiveSize == 0 || effectiveSize > MaximumCodeSectionSize)
            {
                error = "codeSize";
                return null;
            }
            byte[] expected = new byte[(int)effectiveSize];
            int copy = (int)Math.Min(effectiveSize, rawSize);
            if (copy != 0)
                Buffer.BlockCopy(data, (int)rawOffset, expected, 0, copy);
            string name = Encoding.ASCII.GetString(data, header, 8).TrimEnd('\0');
            code.Add(new(name, virtualAddress, expected));
        }
        if (code.Count == 0)
        {
            error = "code";
            return null;
        }

        var (exportRva, exportSize) = Directory(0);
        var (relocationRva, relocationSize) = Directory(5);
        var image = new PeImage(
            data,
            [.. raw],
            [.. code],
            sizeOfImage,
            sizeOfHeaders,
            imageBase,
            exportRva,
            exportSize,
            relocationRva,
            relocationSize,
            is64Bit
        );
        return image.ApplyRelocations(actualBase, out error) ? image : null;
    }

    public bool TryGetExport(string name, out uint rva, out string? forwarder, out string error)
    {
        rva = 0;
        forwarder = null;
        error = "";
        if (exportRva == 0 || exportSize < 40 || !TryRvaToOffset(exportRva, 40, out int directory))
        {
            error = "exports";
            return false;
        }
        uint nameCount = U32(data, directory + 24);
        uint functionCount = U32(data, directory + 20);
        uint namesRva = U32(data, directory + 32);
        uint functionsRva = U32(data, directory + 28);
        uint ordinalsRva = U32(data, directory + 36);
        if (nameCount > 1_000_000 || functionCount > 1_000_000)
        {
            error = "exportTable";
            return false;
        }
        for (uint i = 0; i < nameCount; i++)
        {
            if (!TryRvaToOffset(namesRva + i * 4, 4, out int nameEntry))
            {
                error = "exportNames";
                return false;
            }
            uint candidateRva = U32(data, nameEntry);
            if (!TryRvaToOffset(candidateRva, 1, out int candidateOffset))
            {
                error = "exportName";
                return false;
            }
            string? candidate = ReadAsciiZ(candidateOffset);
            if (!string.Equals(candidate, name, StringComparison.Ordinal))
                continue;
            if (!TryRvaToOffset(ordinalsRva + i * 2, 2, out int ordinalEntry))
            {
                error = "exportOrdinals";
                return false;
            }
            ushort ordinal = U16(data, ordinalEntry);
            if (
                ordinal >= functionCount
                || !TryRvaToOffset(functionsRva + (uint)ordinal * 4, 4, out int functionEntry)
            )
            {
                error = "exportFunction";
                return false;
            }
            uint functionRva = U32(data, functionEntry);
            rva = functionRva;
            if (functionRva >= exportRva && (ulong)functionRva < (ulong)exportRva + exportSize)
            {
                if (!TryRvaToOffset(functionRva, 1, out int forwarderOffset))
                {
                    error = "forwarder";
                    return false;
                }
                forwarder = ReadAsciiZ(forwarderOffset);
                if (forwarder == null)
                {
                    error = "forwarder";
                    return false;
                }
            }
            return true;
        }
        error = "export";
        return false;
    }

    public bool TryGetExpectedBytes(uint rva, int length, out byte[] bytes)
    {
        bytes = [];
        if (length <= 0)
            return false;
        foreach (var section in codeSections)
        {
            if (
                rva >= section.Rva
                && (ulong)(rva - section.Rva) + (ulong)length <= (ulong)section.Expected.Length
            )
            {
                bytes = section.Expected.AsSpan((int)(rva - section.Rva), length).ToArray();
                return true;
            }
        }
        return false;
    }

    public unsafe bool MatchesMemory(nint actualBase, out string? changedSection)
    {
        foreach (var section in codeSections)
        {
            nint address = unchecked(actualBase + (nint)section.Rva);
            ReadOnlySpan<byte> memory = new((void*)address, section.Expected.Length);
            if (!memory.SequenceEqual(section.Expected))
            {
                changedSection = section.Name;
                return false;
            }
        }
        changedSection = null;
        return true;
    }

    private bool ApplyRelocations(nint actualBase, out string error)
    {
        error = "";
        ulong delta = unchecked((ulong)actualBase - imageBase);
        if (delta == 0 || relocationRva == 0 || relocationSize == 0)
            return true;
        if (
            relocationSize > int.MaxValue
            || !TryRvaToOffset(relocationRva, (int)relocationSize, out int start)
        )
        {
            error = "relocations";
            return false;
        }
        int end = start + (int)relocationSize;
        int position = start;
        while (position + 8 <= end)
        {
            uint page = U32(data, position);
            uint blockSize = U32(data, position + 4);
            if (blockSize == 0)
                break;
            if (blockSize < 8 || (blockSize & 1) != 0 || blockSize > (uint)(end - position))
            {
                error = "relocationBlock";
                return false;
            }
            int entries = ((int)blockSize - 8) / 2;
            for (int i = 0; i < entries; i++)
            {
                ushort entry = U16(data, position + 8 + i * 2);
                int type = entry >> 12;
                if (type == 0)
                    continue;
                uint targetRva = page + (uint)(entry & 0x0FFF);
                int index = FindCodeSection(targetRva);
                if (index < 0)
                    continue;
                var section = codeSections[index];
                int offset = (int)(targetRva - section.Rva);
                Span<byte> expected = section.Expected.AsSpan();
                switch (type)
                {
                    case 10 when is64Bit && offset + 8 <= expected.Length:
                    {
                        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(expected.Slice(offset, 8));
                        BinaryPrimitives.WriteUInt64LittleEndian(
                            expected.Slice(offset, 8),
                            unchecked(value + delta)
                        );
                        break;
                    }
                    case 3 when offset + 4 <= expected.Length:
                    {
                        uint value = BinaryPrimitives.ReadUInt32LittleEndian(expected.Slice(offset, 4));
                        BinaryPrimitives.WriteUInt32LittleEndian(
                            expected.Slice(offset, 4),
                            unchecked(value + (uint)delta)
                        );
                        break;
                    }
                    case 1 when offset + 2 <= expected.Length:
                    {
                        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(expected.Slice(offset, 2));
                        BinaryPrimitives.WriteUInt16LittleEndian(
                            expected.Slice(offset, 2),
                            unchecked((ushort)(value + (ushort)(delta >> 16)))
                        );
                        break;
                    }
                    case 2 when offset + 2 <= expected.Length:
                    {
                        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(expected.Slice(offset, 2));
                        BinaryPrimitives.WriteUInt16LittleEndian(
                            expected.Slice(offset, 2),
                            unchecked((ushort)(value + (ushort)delta))
                        );
                        break;
                    }
                    default:
                        error = "relocationType";
                        return false;
                }
            }
            position += (int)blockSize;
        }
        return true;
    }

    private int FindCodeSection(uint rva)
    {
        for (int i = 0; i < codeSections.Length; i++)
        {
            var section = codeSections[i];
            if (rva >= section.Rva && (ulong)(rva - section.Rva) < (ulong)section.Expected.Length)
                return i;
        }
        return -1;
    }

    private bool TryRvaToOffset(uint rva, int length, out int offset)
    {
        offset = 0;
        if (length <= 0)
            return false;
        if (
            rva < sizeOfHeaders
            && (ulong)rva + (ulong)length <= sizeOfHeaders
            && (ulong)rva + (ulong)length <= (ulong)data.Length
        )
        {
            offset = (int)rva;
            return true;
        }
        foreach (var section in sections)
        {
            if (
                rva >= section.VirtualAddress
                && (ulong)(rva - section.VirtualAddress) + (ulong)length <= section.RawSize
            )
            {
                long fileOffset = (long)section.RawOffset + (rva - section.VirtualAddress);
                if (fileOffset + length <= data.Length)
                {
                    offset = (int)fileOffset;
                    return true;
                }
            }
        }
        return false;
    }

    private string? ReadAsciiZ(int offset)
    {
        if (offset < 0 || offset >= data.Length)
            return null;
        int end = offset;
        int limit = Math.Min(data.Length, offset + 512);
        while (end < limit && data[end] != 0)
            end++;
        if (end == limit)
            return null;
        return Encoding.ASCII.GetString(data, offset, end - offset);
    }

    private static bool InRange(int offset, int length, int total) =>
        offset >= 0 && length >= 0 && (long)offset + length <= total;

    private static ushort U16(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));

    private static uint U32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    private static ulong U64(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
}
