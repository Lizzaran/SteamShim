using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;

namespace SteamShim.Updates;

// One short-lived, per-user pipe per approval. A command line alone never authorizes a download.
internal sealed class UpdateHandoff(NamedPipeClientStream connection, Version approved, Process launcher)
    : IDisposable
{
    internal Version Approved => approved;
    internal static bool Elevated
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            using var user = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static async Task<bool> StartAsync(
        Installation install,
        Version? approval,
        CancellationToken token
    )
    {
        if (!File.Exists(install.Updater))
            throw new FileNotFoundException(
                "SteamShim.Updater.exe is missing. Extract a complete release into the launcher folder."
            );
        if (Elevated)
            throw new InvalidOperationException(
                "Run the launcher without administrator privileges to update."
            );
        var start = new ProcessStartInfo(install.Updater)
        {
            WorkingDirectory = install.Root,
            UseShellExecute = false,
        };
        if (approval == null)
        {
            Process.Start(start)?.Dispose();
            return false;
        }
        var id = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(
            "SteamShim.Update." + id,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        start.ArgumentList.Add("--launcher");
        start.ArgumentList.Add(id);
        using var process = Process.Start(start);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(timeout.Token);
        using (var writer = new BinaryWriter(pipe, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Environment.ProcessId);
            writer.Write(approval.Major);
            writer.Write(approval.Minor);
            writer.Write(approval.Build);
        }
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        var ready = new byte[1];
        return await pipe.ReadAsync(ready, timeout.Token) == 1 && ready[0] == 1;
    }

    internal static async Task<UpdateHandoff> ConnectAsync(string id, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            throw new ArgumentException("Invalid launcher request.");
        var client = new NamedPipeClientStream(
            ".",
            "SteamShim.Update." + id,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        try
        {
            await client.ConnectAsync(10000, token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var buffer = new byte[16];
            await client.ReadExactlyAsync(buffer, timeout.Token).ConfigureAwait(false);
            var version = new Version(
                BitConverter.ToInt32(buffer, 4),
                BitConverter.ToInt32(buffer, 8),
                BitConverter.ToInt32(buffer, 12)
            );
            return new(client, version, Process.GetProcessById(BitConverter.ToInt32(buffer, 0)));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal async Task RequestCloseAsync(CancellationToken token)
    {
        if (launcher.HasExited)
            return;
        await connection.WriteAsync(new byte[] { 1 }, token);
        await launcher.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
    }

    public void Dispose()
    {
        connection.Dispose();
        launcher.Dispose();
    }
}
