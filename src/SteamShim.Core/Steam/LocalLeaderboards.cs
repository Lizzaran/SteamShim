using System.Buffers.Binary;

namespace SteamShim;

public sealed class LocalLeaderboards(CallbackDispatcher callbacks)
{
    public sealed record Board(ulong Handle, string Name, int Sort, int Display)
    {
        public ulong Entries;
    }

    private readonly Dictionary<ulong, Board> boards = [];
    private readonly Dictionary<string, Board> byName = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, (Board Board, CallbackDispatcher.Group Owner)> downloads = [];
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
            // CompleteWithHandle owns the dispatcher lock throughout this factory.
            ulong boardHandle;
            lock (gate)
            {
                if (!byName.TryGetValue(name, out var board))
                {
                    board = new(new CallbackDispatcher.Group(callbacks).Reserve(), name, sort, display);
                    boards.Add(board.Handle, board);
                    byName.Add(name, board);
                }
                boardHandle = board.Handle;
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
        if (Find(board) == null)
            return 0;
        return callbacks.CompleteWithHandle(SteamCallbackIds.LeaderboardScoresDownloaded, _ =>
        {
            var owner = new CallbackDispatcher.Group(callbacks);
            var entriesHandle = owner.Reserve();
            lock (gate)
            {
                var leaderboard = boards[board];
                leaderboard.Entries = entriesHandle;
                downloads.Add(entriesHandle, (leaderboard, owner));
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
        CallbackDispatcher.Group owner;
        lock (gate)
        {
            if (!downloads.Remove(entries, out var download))
                return null;
            if (download.Board.Entries == entries)
                download.Board.Entries = 0;
            owner = download.Owner;
        }
        // This local service returns one entry per download. Reading it consumes the list.
        owner.Close();

        const int rankOffset = 8;
        const int scoreOffset = 12;
        var payload = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, steamId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(rankOffset), 1);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(scoreOffset), 1337);
        return payload;
    }
}
