using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim;

public sealed partial class LocalStorage
{
    // An open stream only updates its own accounting cache incrementally. The
    // cache must be shared between instances and processes, otherwise two
    // streams on the same root each see only their own writes. External changes
    // cannot update the record at all, so a record older than this bound is
    // treated as stale and replaced by a full enumeration.
    internal const int OccupancyRefreshMilliseconds = 2000;

    private const int OccupancyRecordSize = 32;
    private const int OccupancyRecordMagic = 0x53535131;
    private const int OccupancyRecordVersion = 1;
    private readonly object occupancyMappingGate = new();
    private MemoryMappedFile? occupancyMapping;
    private MemoryMappedViewAccessor? occupancyView;
    private long fallbackOccupancy = -1;
    private long fallbackOccupancyTimestamp;

    // The record layout is: magic (int), version (int), occupancy bytes (long),
    // the Environment.TickCount64 time of the last authoritative enumeration
    // (long), plus reserved zero bytes. Incremental chunk updates do not
    // advance that timestamp, so an external change is still picked up by the
    // bounded resynchronisation while a stream is being written continuously.
    // All access happens while the same per-root storage mutex is held, so the
    // mapped values are not read or written concurrently.
    private MemoryMappedViewAccessor? OccupancyView()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        if (occupancyMapping is not null && occupancyView is not null)
            return occupancyView;
        lock (occupancyMappingGate)
        {
            if (occupancyMapping is not null && occupancyView is not null)
                return occupancyView;
            try
            {
                // Use the same key as AtomicFile.AcquireStorageWriter(rootPrefix).
                var key = rootPrefix.ToUpperInvariant();
                var name =
                    "SteamShim-Storage-Quota-"
                    + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                var mapping = MemoryMappedFile.CreateOrOpen(name, OccupancyRecordSize);
                occupancyView = mapping.CreateViewAccessor(0, OccupancyRecordSize);
                occupancyMapping = mapping;
            }
            catch (Exception error)
                when (error
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or NotSupportedException
                            or ArgumentException
                )
            {
                // Without shared memory only this instance can account its
                // streams. Keep the previous per-instance behavior for such
                // environments instead of failing every storage operation.
                occupancyView = null;
                occupancyMapping = null;
            }
        }
        return occupancyView;
    }

    private long ReadOccupancy()
    {
        var view = OccupancyView();
        var now = Environment.TickCount64;
        if (view is null)
        {
            if (fallbackOccupancy < 0 || now - fallbackOccupancyTimestamp > OccupancyRefreshMilliseconds)
                return -1;
            return fallbackOccupancy;
        }
        var occupancy = view.ReadInt64(8);
        if (
            view.ReadInt32(0) != OccupancyRecordMagic
            || view.ReadInt32(4) != OccupancyRecordVersion
            || occupancy < 0
        )
            return -1;
        var timestamp = view.ReadInt64(16);
        var age = now - timestamp;
        if (timestamp <= 0 || age < 0 || age > OccupancyRefreshMilliseconds)
            return -1;
        return occupancy;
    }

    private void PublishOccupancy(long occupancy, bool synchronized = true)
    {
        var view = OccupancyView();
        if (view is null)
        {
            fallbackOccupancy = occupancy;
            if (synchronized)
                fallbackOccupancyTimestamp = Environment.TickCount64;
            return;
        }
        view.Write(0, OccupancyRecordMagic);
        view.Write(4, OccupancyRecordVersion);
        view.Write(8, occupancy);
        if (synchronized)
            view.Write(16, Environment.TickCount64);
    }

    private void InvalidateOccupancy()
    {
        var view = OccupancyView();
        if (view is null)
        {
            fallbackOccupancy = -1;
            return;
        }
        view.Write(0, OccupancyRecordMagic);
        view.Write(4, OccupancyRecordVersion);
        view.Write(8, -1L);
        view.Write(16, Environment.TickCount64);
    }
}
