using Avalonia.Controls;
using Avalonia.Threading;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.ViewModels;

// UI-thread lifetime for one library. Reads can be abandoned, but a started
// write owns the library until its commit or rollback has finished.
internal sealed class LibrarySession : IDisposable
{
    private readonly Window owner;
    private readonly GameLibrary library;
    private readonly CancellationTokenSource stop = new();
    private CancellationTokenSource? selection;
    private (bool Read, string? Digest, bool Move) observed;
    private int writing;
    private bool closePending;
    internal CancellationToken Token { get; }
    internal bool Stopping => Token.IsCancellationRequested;
    internal ProfileIndex Index { get; } = new();
    internal string BundleFolder { get; }

    internal LibrarySession(Window owner, GameLibrary library)
    {
        this.owner = owner;
        this.library = library;
        BundleFolder = DesktopSession.IsCheck
            ? Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "bundle")
            : GameRunner.DefaultBundleFolder();
        Token = stop.Token;
        owner.Closing += BeforeClosing;
    }

    private void BeforeClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || writing == 0)
            return;
        e.Cancel = true;
        closePending = true;
        stop.Cancel();
    }

    public void Dispose()
    {
        owner.Closing -= BeforeClosing;
        stop.Cancel();
        stop.Dispose();
    }

    internal async Task<T> WriteAsync<T>(Func<T> operation)
    {
        Token.ThrowIfCancellationRequested();
        writing++;
        try
        {
            // Cancellation prevents queued work from starting. Once running, never interrupt a write.
            return await Task.Run(operation, Token);
        }
        finally
        {
            if (--writing == 0 && closePending)
                Dispatcher.UIThread.Post(owner.Close);
        }
    }

    internal async Task<T> ReadAsync<T>(Func<T> read)
    {
        Token.ThrowIfCancellationRequested();
        T result;
        try
        {
            result = await Task.Run(read, Token);
        }
        catch (ObjectDisposedException) when (Stopping)
        {
            throw new OperationCanceledException(Token);
        }
        Token.ThrowIfCancellationRequested();
        return result;
    }

    internal async Task<GameCardViewModel[]> LoadAsync()
    {
        // A pending move may prevent the library from being read at all. In that case
        // retry recovery even if the library itself still matches an earlier load.
        observed = default;
        var recoveryErrors = await WriteAsync(() =>
        {
            GameProfiles.RecoverInterruptedMove(library);
            return RuntimeBundle.RecoverAll(library);
        });
        (bool Read, string? Digest, bool Move) loaded = default;
        try
        {
            return await ReadAsync(() =>
            {
                var records = library.LoadGames(digest => loaded = (true, digest, library.HasPendingMove));
                var cards = new GameCardViewModel[records.Count];
                RuntimeBundle? bundle = null;
                if (records.Any(RuntimeBundle.IsDeployed))
                {
                    try
                    {
                        bundle = new RuntimeBundle(BundleFolder);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Missing central files must not prevent the user opening the library.
                        DesktopInfo.Record("runtime-check", e);
                    }
                }
                for (int i = 0; i < cards.Length; i++)
                {
                    Token.ThrowIfCancellationRequested();
                    var game = records[i];
                    cards[i] = new GameCardViewModel(game)
                    {
                        RuntimeRecoveryError = recoveryErrors.GetValueOrDefault(game.Id),
                        RuntimeUpdateAvailable =
                            !recoveryErrors.ContainsKey(game.Id) && bundle?.NeedsUpdate(game) == true,
                    };
                }
                return cards;
            });
        }
        finally
        {
            observed = loaded;
        }
    }

    internal async Task<bool> LibraryChangedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!observed.Read)
            return true;
        var current = await ReadAsync(() =>
            (Stamp: FileStamp.Read(library.LibraryPath), Move: library.HasPendingMove)
        );
        return current.Stamp.Digest != observed.Digest || current.Move != observed.Move;
    }

    internal Task<CardDetails[]> ReadDetailsAsync(
        IReadOnlyList<GameCardViewModel> cards,
        CancellationToken token
    ) =>
        ReadAsync(() =>
        {
            var rows = new CardDetails[cards.Count];
            for (int i = 0; i < cards.Count; i++)
            {
                Token.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                var card = cards[i];
                rows[i] = Index.Read(library, card.Record, card.LibraryDetails, verifyContent: true);
            }
            return rows;
        });

    internal async Task SelectAsync(GameCardViewModel? card)
    {
        selection?.Cancel();
        if (Stopping || card is not { IsStandalone: true })
            return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
        selection = request;
        try
        {
            await card.LoadDetailsAsync(library, Index, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!Stopping)
                DesktopInfo.Record("profile-details", error);
        }
        finally
        {
            if (selection == request)
                selection = null;
        }
    }
}
