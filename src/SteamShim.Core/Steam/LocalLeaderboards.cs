using System.Buffers.Binary;

namespace SteamShim;

public sealed class LocalLeaderboards(CallbackDispatcher callbacks)
{
    public sealed record Board(ulong Handle, string Name, int Sort, int Display)
    {
        public ulong Entries;
    }

    private readonly Dictionary<ulong, Board> boards = [];
    private readonly object gate = new();

    public Board? Find(ulong id)
    {
        lock (gate)
        {
            return boards.GetValueOrDefault(id);
        }
    }

    public ulong Create(string name, int sort, int display)
    {
        // The call handle must be allocated before its board handle.
        return callbacks.CompleteWithHandle(SteamCallbackIds.LeaderboardFound, _ =>
        {
            var boardHandle = callbacks.AllocateOpaque();
            lock (gate)
            {
                boards.Add(boardHandle, new(boardHandle, name, sort, display));
            }
            const int foundOffset = 8;
            var payload = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, boardHandle);
            payload[foundOffset] = 1;
            return payload;
        });
    }

    public ulong Download(ulong board)
    {
        return callbacks.CompleteWithHandle(SteamCallbackIds.LeaderboardScoresDownloaded, _ =>
        {
            var entriesHandle = callbacks.AllocateOpaque();
            lock (gate)
            {
                if (boards.TryGetValue(board, out var leaderboard))
                {
                    leaderboard.Entries = entriesHandle;
                }
            }

            const int entriesOffset = 8;
            const int countOffset = 16;
            var payload = new byte[24];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, board);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(entriesOffset), entriesHandle);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(countOffset), 1);
            return payload;
        });
    }

    public byte[]? Entry(ulong entries, ulong steamId)
    {
        // Never acquire the callback lock while holding gate. Writers acquire
        // these in callback-then-board order through their payload factories.
        lock (gate)
        {
            if (!boards.Values.Any(board => board.Entries == entries))
            {
                return null;
            }
        }

        const int rankOffset = 8;
        const int scoreOffset = 12;
        var payload = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, steamId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(rankOffset), 1);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(scoreOffset), 1337);
        return payload;
    }
}
