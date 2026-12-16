using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace SteamShim;

public sealed partial class LocalWorkshop
{
    private static class DetailsLayout
    {
        public const int Result = 8;
        public const int FileType = 12;
        public const int CreatorAppId = 0x10;
        public const int ConsumerAppId = 0x14;
        public const int Title = 0x18;
        public const int TitleCapacity = 0x81;
        public const int Description = 0x99;

        // The seven padding bytes before the owner belong to the caller.
        public const int DescriptionCapacity = 8000;
        public const int Owner = 0x1fe0;
        public const int Created = 0x1fe8;
        public const int Updated = 0x1fec;
        public const int Added = 0x1ff0;
        public const int Visibility = 0x1ff4;
        public const int Banned = 0x1ff8;
        public const int Accepted = 0x1ff9;
        public const int TagsTruncated = 0x1ffa;
        public const int Tags = 0x1ffb;
        public const int TagsCapacity = 0x401;
        public const int ContentHandle = 0x2400;
        public const int PreviewHandle = 0x2408;
        public const int Filename = 0x2410;
        public const int FilenameCapacity = 0x104;
        public const int ContentAndPreviewSizes = 0x2514;
        public const int Url = 0x251c;
        public const int UrlCapacity = 0x100;
        public const int VotesUpAndDown = 0x261c;
        public const int Score = 0x2624;
        public const int ChildCount = 0x2628;
        public const int TotalFilesSize = 0x2630;
    }

    public static void FillDetails(Span<byte> destination, WorkshopItem item, uint appId, ulong steamId)
    {
        // Write in field order. Short buffers retain the fields completed before the failure.
        BinaryPrimitives.WriteUInt64LittleEndian(destination, item.Id);
        BinaryPrimitives.WriteInt32LittleEndian(destination[DetailsLayout.Result..], Success);
        BinaryPrimitives.WriteInt32LittleEndian(destination[DetailsLayout.FileType..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.ConsumerAppId..], appId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.CreatorAppId..], appId);

        var title = Encoding.UTF8.GetBytes(item.Title);
        var prefixLength = Utf8Text.GetPrefixLength(title, DetailsLayout.TitleCapacity - 1);
        WriteText(
            destination,
            DetailsLayout.Title,
            DetailsLayout.TitleCapacity,
            title.AsSpan(0, prefixLength)
        );
        WriteText(destination, DetailsLayout.Description, DetailsLayout.DescriptionCapacity, "steamshim"u8);
        WriteMetadata(destination, steamId);
        WriteFileDetails(destination, item.Id);

        BinaryPrimitives.WriteUInt64LittleEndian(destination[DetailsLayout.VotesUpAndDown..], 1337);
        BinaryPrimitives.WriteSingleLittleEndian(destination[DetailsLayout.Score..], 1337f);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.ChildCount..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(
            destination[DetailsLayout.TotalFilesSize..],
            ContentSize(item)
        );
    }

    private static void WriteMetadata(Span<byte> destination, ulong steamId)
    {
        const uint itemTimestamp = 1337;
        BinaryPrimitives.WriteUInt64LittleEndian(destination[DetailsLayout.Owner..], steamId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.Created..], itemTimestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.Updated..], itemTimestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.Added..], itemTimestamp);

        BinaryPrimitives.WriteUInt32LittleEndian(destination[DetailsLayout.Visibility..], 0);
        destination[DetailsLayout.Banned] = 0;
        destination[DetailsLayout.Accepted] = 1;
        destination[DetailsLayout.TagsTruncated] = 0;
        WriteText(destination, DetailsLayout.Tags, DetailsLayout.TagsCapacity, "sexual,content"u8);
    }

    private static void WriteFileDetails(Span<byte> destination, ulong id)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination[DetailsLayout.ContentHandle..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[DetailsLayout.PreviewHandle..], 0);

        // The entire filename field must fit, even though a UInt64 uses at most 20 decimal digits.
        var filename = destination.Slice(DetailsLayout.Filename, DetailsLayout.FilenameCapacity);
        Utf8Formatter.TryFormat(id, filename[..^1], out var written);
        filename[written] = 0;

        BinaryPrimitives.WriteUInt64LittleEndian(destination[DetailsLayout.ContentAndPreviewSizes..], 0);
        WriteText(destination, DetailsLayout.Url, DetailsLayout.UrlCapacity, "https://steamshim"u8);
    }

    private static void WriteText(Span<byte> destination, int offset, int capacity, ReadOnlySpan<byte> text)
    {
        var field = destination.Slice(offset, capacity);
        text.CopyTo(field);
        field[text.Length] = 0;
    }
}
