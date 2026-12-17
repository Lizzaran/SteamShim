using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace SteamShim.Launcher;

/// <summary>
/// Receives play requests for the open launcher window. Requests arrive from
/// shortcuts and other launcher invocations, so they are queued by the window
/// instead of reading the library from a second process.
/// </summary>
internal sealed class LauncherPlayListener : IDisposable
{
    private readonly NamedPipeServerStream server;
    private readonly Mutex presence;
    private readonly Action<long> callback;
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private bool disposed;

    private LauncherPlayListener(NamedPipeServerStream server, Mutex presence, Action<long> callback)
    {
        this.server = server;
        this.presence = presence;
        this.callback = callback;
        loop = Task.Run(AcceptAsync);
    }

    internal static LauncherPlayListener? TryStart(Action<long> callback, string? pipeName = null)
    {
        NamedPipeServerStream? server = null;
        Mutex? presence = null;
        try
        {
            var name = pipeName ?? LauncherCommand.ServerPipeName();
            server = new NamedPipeServerStream(
                name,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            presence = new Mutex(
                initiallyOwned: false,
                name: LauncherCommand.PresenceName(name),
                options: new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }
            );
            return new LauncherPlayListener(server, presence, callback);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or PlatformNotSupportedException
            )
        {
            presence?.Dispose();
            server?.Dispose();
            return null;
        }
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var reader = new StreamReader(
                    server,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 128,
                    leaveOpen: true
                );
                var line = await reader.ReadLineAsync(stop.Token).ConfigureAwait(false);
                if (
                    long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId)
                    && gameId > 0
                )
                    callback(gameId);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (IOException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                // A client may disappear before sending its request. Accept the next one.
            }
            finally
            {
                if (server.IsConnected)
                {
                    try
                    {
                        server.Disconnect();
                    }
                    catch (IOException) { }
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        stop.Cancel();
        presence.Dispose();
        server.Dispose();
        try
        {
            loop.Wait(500);
        }
        catch (AggregateException) { }
        stop.Dispose();
    }
}
