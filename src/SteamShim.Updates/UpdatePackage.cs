using System.IO.Compression;
using System.Security.Cryptography;

namespace SteamShim.Updates;

internal sealed class UpdatePackage
{
    internal const string Launcher = "SteamShim.Launcher.exe";
    internal const string Updater = "SteamShim.Updater.exe";
    internal const string Ini = "SteamShim.ini";

    // Never use an archive member or a remote path as an installation destination.
    internal static readonly string[] Names =
    [
        "SteamShim.Loader.exe",
        "SteamShim.dll",
        "SteamShim.Overlay.dll",
        "x86/SteamShim.Loader.exe",
        "x86/SteamShim.dll",
        "x86/SteamShim.Overlay.dll",
        "SteamShim.Configurator.exe",
        Ini,
        Updater,
        Launcher,
    ];

    internal Version Version { get; }
    internal IReadOnlyDictionary<string, string> Hashes { get; }
    internal IReadOnlyDictionary<string, byte[]> Files { get; }

    private UpdatePackage(
        Version version,
        Dictionary<string, string> hashes,
        Dictionary<string, byte[]> files
    )
    {
        Version = version;
        Hashes = hashes;
        Files = files;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static UpdatePackage Load(Release release, byte[] archive)
    {
        if (archive.LongLength != release.Size)
            throw new InvalidDataException("The release ZIP has an unexpected size.");
        using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (
                !Names.Contains(name)
                || files.ContainsKey(name)
                || entry.Length is <= 0 or > 64 * 1024 * 1024
                || (total += entry.Length) > 256 * 1024 * 1024
            )
                throw new InvalidDataException("Unexpected file or size in the update ZIP.");
            var bytes = new byte[(int)entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException($"Verification failed for {name}.");
            files.Add(name, bytes);
            hashes.Add(name, Hash(bytes));
        }
        if (files.Count != Names.Length)
            throw new InvalidDataException("The update ZIP is incomplete.");
        return new(release.Version, hashes, files);
    }
}
