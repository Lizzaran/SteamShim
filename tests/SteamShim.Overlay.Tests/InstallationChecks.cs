using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Microsoft.Win32;
using SteamShim.Overlay;

internal static partial class Program
{
    private static void CheckInstallation()
    {
        const string installed = @"C:\Games\Café 1";
        static bool UnexpectedProbe(string path) =>
            throw new InvalidOperationException($"Unexpected probe of {path}");

        foreach (var missing in new string?[] { null, "", "  " })
        {
            Expect(
                OverlayInstallation.InspectInstallation(missing, installed, UnexpectedProbe),
                OverlayResult.ClientPathMissing
            );
        }

        string[] invalidPaths =
        [
            @"steamclient.dll",
            @"C:steamclient.dll",
            @"C:\Games\other.dll",
            @"\\server\share\steamclient.dll",
            @"\\?\C:\Steam\steamclient.dll",
            "C:\\Games\\\0\\steamclient.dll",
            @"C:\Games\Steam:folder\steamclient.dll",
        ];
        foreach (var invalid in invalidPaths)
        {
            Expect(
                OverlayInstallation.InspectInstallation(invalid, installed, UnexpectedProbe),
                OverlayResult.ClientPathInvalid
            );
        }

        const string client = @"C:\Games\Café 1\SteamClient.DLL";
        Expect(
            OverlayInstallation.InspectInstallation(client, installed, path => path == client),
            OverlayResult.RendererMissing
        );
        Expect(
            OverlayInstallation.InspectInstallation(client, installed, path =>
                path == client || path == @"C:\Games\Café 1\GameOverlayRenderer64.dll"
            ),
            OverlayResult.Ok
        );

        const string steam = @"C:\Program Files (x86)\Steam";
        static bool SteamFiles(string path) =>
            path == steam + @"\steamclient64.dll" || path == steam + @"\GameOverlayRenderer64.dll";
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry64 ? steam : null,
                SteamFiles
            ),
            OverlayResult.Ok
        );
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                view => view == RegistryView.Registry32 ? steam : null,
                path => path == steam + @"\steamclient64.dll"
            ),
            OverlayResult.RendererMissing
        );
        Expect(
            OverlayInstallation.InspectInstallDirectory(_ => null, UnexpectedProbe),
            OverlayResult.ClientPathMissing
        );
        Expect(
            OverlayInstallation.InspectInstallDirectory(
                _ => throw new UnauthorizedAccessException(),
                UnexpectedProbe
            ),
            OverlayResult.RegistryAccessDenied
        );
    }

    private static void CheckInstallationMismatch()
    {
        const string active = @"C:\Program Files (x86)\Steam\steamclient64.dll";
        static bool Unexpected(string path) => throw new InvalidOperationException(path);
        foreach (var directory in new[] { null, @"E:\Steam", @"C:\Program Files (x86)\Steam\Previous" })
        {
            var expected = directory is null
                ? OverlayResult.ClientPathMissing
                : OverlayResult.ClientPathInvalid;
            Expect(OverlayInstallation.InspectInstallation(active, directory, Unexpected), expected);
            Expect(
                OverlayInstallation.InspectInstallation(active, directory, Unexpected, Unexpected),
                expected
            );
        }
    }

    private static void CheckInvalidPathCharacters()
    {
        foreach (var character in new[] { '<', '>', '"', '|', '?', '*', '\u0001', '\u001f' })
        {
            var directory = @"C:\Ste" + character + "am";
            var client = directory + @"\steamclient64.dll";
            static bool Unexpected(string path) => throw new InvalidOperationException(path);
            Expect(
                OverlayInstallation.InspectInstallation(client, directory, Unexpected, Unexpected),
                OverlayResult.ClientPathInvalid
            );
            Expect(
                OverlayInstallation.InspectRegistered(
                    @"C:\Program Files (x86)\Steam\steamclient64.dll",
                    null,
                    view => view == RegistryView.Registry32 ? directory : @"C:\Program Files (x86)\Steam",
                    path =>
                        path
                            is @"C:\Program Files (x86)\Steam\steamclient64.dll"
                                or @"C:\Program Files (x86)\Steam\GameOverlayRenderer64.dll",
                    path => path == @"C:\Program Files (x86)\Steam\GameOverlayRenderer64.dll"
                ),
                OverlayResult.Ok
            );
        }
    }

    private static void CheckOverlongRegistryPaths()
    {
        const string valid = @"C:\Program Files (x86)\Steam";
        const string client = valid + @"\steamclient64.dll";
        const string renderer = valid + @"\GameOverlayRenderer64.dll";
        var overlong = @"C:\" + new string('a', 32768);
        static bool Unexpected(string path) => throw new InvalidOperationException(path);
        Expect(
            OverlayInstallation.InspectInstallation(
                overlong + @"\steamclient64.dll",
                overlong,
                Unexpected,
                Unexpected
            ),
            OverlayResult.ClientPathInvalid
        );
        Expect(
            OverlayInstallation.InspectRegistered(
                client,
                null,
                view => view == RegistryView.Registry32 ? overlong : valid,
                path => path == client || path == renderer,
                path => path == renderer
            ),
            OverlayResult.Ok
        );
        Expect(
            OverlayInstallation.InspectRegistered(
                overlong + @"\steamclient64.dll",
                client,
                _ => valid,
                path => path == client || path == renderer,
                path => path == renderer
            ),
            OverlayResult.Ok
        );
    }

    private static void CheckRegisteredLocations()
    {
        const string old = @"C:\OldSteam";
        const string moved = @"F:\Games and Apps\Steam ★\Austria";
        const string client = moved + @"\steamclient64.dll";
        const string renderer = moved + @"\GameOverlayRenderer64.dll";
        const string stale = old + @"\steamclient.dll";
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            foreach (var other in new string?[] { null, old, @"\\share\Steam", @"F:Steam" })
            {
                string? Install(RegistryView key) => key == view ? moved + @"\" : other;
                var loads = new List<string>();
                bool Load(string path)
                {
                    loads.Add(path);
                    return true;
                }
                static bool Exists(string path) => path == client || path == renderer;
                Expect(
                    OverlayInstallation.InspectRegistered(client, stale, Install, Exists),
                    OverlayResult.Ok
                );
                Expect(
                    OverlayInstallation.InspectRegistered(client, stale, Install, Exists, Load),
                    OverlayResult.Ok
                );
                Expect(loads.Single(), renderer);
            }
        }

        // A stale x64 entry that no longer exists must not hide a valid x86 client.
        const string current = moved + @"\steamclient.dll";
        Expect(
            OverlayInstallation.InspectRegistered(
                old + @"\steamclient64.dll",
                current,
                key => key == RegistryView.Registry32 ? old : moved,
                path => path == current || path == renderer,
                path => path == renderer
            ),
            OverlayResult.Ok
        );
    }

    private static void CheckRegistryAccess()
    {
        const string directory = @"E:\Steam";
        const string active = directory + @"\steamclient64.dll";
        static string Denied(RegistryView key) => throw new UnauthorizedAccessException(key.ToString());
        static bool Unexpected(string path) => throw new InvalidOperationException(path);
        Expect(
            OverlayInstallation.InspectRegistered(active, null, Denied, Unexpected, Unexpected),
            OverlayResult.RegistryAccessDenied
        );
        foreach (var allowed in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            Expect(
                OverlayInstallation.InspectRegistered(
                    active,
                    null,
                    key => key == allowed ? directory : Denied(key),
                    _ => true
                ),
                OverlayResult.Ok
            );
        }
    }

    private static void CheckConflictingInstallations()
    {
        const string active = @"E:\Steam\steamclient64.dll";
        const string other = @"C:\Old\steamclient.dll";
        static string Install(RegistryView key) => key == RegistryView.Registry32 ? @"C:\Old" : @"E:\Steam";
        static bool Unexpected(string path) => throw new InvalidOperationException(path);
        Expect(
            OverlayInstallation.InspectRegistered(
                active,
                other,
                Install,
                path => path == active || path == other,
                Unexpected
            ),
            OverlayResult.RendererMissing
        );
        int loads = 0;
        bool Fail(string path)
        {
            Expect(path, @"E:\Steam\GameOverlayRenderer64.dll");
            loads++;
            return false;
        }
        Expect(
            OverlayInstallation.InspectRegistered(active, other, Install, _ => true, Fail),
            OverlayResult.InitializationFailed
        );
        Expect(loads, 1);
        Expect(
            OverlayInstallation.InspectRegistered(
                @"C:\OldCopy\steamclient.dll",
                null,
                Install,
                Unexpected,
                Unexpected
            ),
            OverlayResult.ClientPathInvalid
        );
    }

    private static void CheckHostProvidedOverlay()
    {
        const OverlayResult missing = OverlayResult.RendererMissing;
        var host = new TestClient { Enabled = true };
        Expect(OverlayInstallation.WithHostStatus(missing, () => host), missing);
        host.CurrentPipe = 42;
        Expect(OverlayInstallation.WithHostStatus(missing, () => host), OverlayResult.Ok);
        host.Enabled = false;
        Expect(OverlayInstallation.WithHostStatus(missing, () => host), missing);
        Expect(
            OverlayInstallation.WithHostStatus(missing, () => throw new EntryPointNotFoundException()),
            missing
        );
        Expect(
            OverlayInstallation.WithHostStatus(OverlayResult.Ok, () => throw new InvalidOperationException()),
            OverlayResult.Ok
        );
        Expect(host.Starts, 0);
        Expect(host.Stops, 0);
        Expect(host.Disposals, 3);
    }

    // Archive checks never load a renderer or alter Steam. The client paths are
    // simulated. The actual renderer path, PE headers and file digest are checked.
    private static void CheckRendererFile(string file)
    {
        var path = Path.GetFullPath(file);
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidDataException(path);
        Expect(
            Path.GetFileName(path).Equals("GameOverlayRenderer64.dll", StringComparison.OrdinalIgnoreCase),
            true
        );
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        Expect(pe.PEHeaders.CoffHeader.Machine, Machine.Amd64);
        Expect(pe.PEHeaders.IsDll, true);
        Expect(pe.PEHeaders.PEHeader?.Magic, PEMagic.PE32Plus);

        foreach (var name in new[] { "steamclient.dll", "steamclient64.dll" })
        {
            var client = Path.Combine(directory, name);
            Expect(
                OverlayInstallation.InspectRegistered(
                    name == "steamclient64.dll" ? client : null,
                    name == "steamclient.dll" ? client : null,
                    view => view == RegistryView.Registry64 ? directory : null,
                    fileName =>
                        fileName == client
                        || (
                            fileName.Equals(path, StringComparison.OrdinalIgnoreCase) && File.Exists(fileName)
                        )
                ),
                OverlayResult.Ok
            );
        }

        stream.Position = 0;
        Console.WriteLine($"PASS: renderer file {Convert.ToHexString(SHA256.HashData(stream))}");
    }
}
