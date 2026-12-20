using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Updates;

internal sealed record UpdateManifest(
    string Version,
    long Size,
    string Sha256,
    Dictionary<string, string> Files
);

[JsonSerializable(typeof(UpdateManifest))]
internal sealed partial class ManifestContext : JsonSerializerContext;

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

    internal static string? PublicKey { get; } = LoadPublicKey();
    internal UpdateManifest Manifest { get; }
    internal IReadOnlyDictionary<string, byte[]> Files { get; }

    private UpdatePackage(UpdateManifest manifest, Dictionary<string, byte[]> files)
    {
        Manifest = manifest;
        Files = files;
    }

    private static string? LoadPublicKey()
    {
        using var stream = typeof(UpdatePackage).Assembly.GetManifestResourceStream(
            "SteamShim.UpdateSigning.pub"
        );
        if (stream == null)
            return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static UpdateManifest Authenticate(
        Release release,
        byte[] json,
        byte[] signature,
        string? publicKey
    )
    {
        if (publicKey == null)
            throw new InvalidDataException("This build has no release verification key.");
        using var verifier = ECDsa.Create();
        verifier.ImportFromPem(publicKey);
        if (!verifier.VerifyData(json, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("The update signature is invalid.");
        var manifest = JsonSerializer.Deserialize(json, ManifestContext.Default.UpdateManifest);
        if (
            manifest == null
            || manifest.Version != release.Version.ToString()
            || manifest.Size != release.Size
            || manifest.Files == null
            || manifest.Files.Count != Names.Length
            || !Names.All(manifest.Files.ContainsKey)
        )
            throw new InvalidDataException("The signed manifest does not match this release.");
        return manifest;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static UpdatePackage Verify(UpdateManifest manifest, byte[] archive)
    {
        if (archive.LongLength != manifest.Size || Hash(archive) != manifest.Sha256)
            throw new InvalidDataException("The release ZIP failed verification.");
        using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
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
            if (stream.ReadByte() != -1 || Hash(bytes) != manifest.Files[name])
                throw new InvalidDataException($"Verification failed for {name}.");
            files.Add(name, bytes);
        }
        if (files.Count != Names.Length)
            throw new InvalidDataException("The update ZIP is incomplete.");
        return new(manifest, files);
    }
}
