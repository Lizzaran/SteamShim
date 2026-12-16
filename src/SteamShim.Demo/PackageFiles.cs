using System.Security.Cryptography;

namespace SteamShim.Demo;

// Keep verified files open without sharing write/delete access, including during native loading.
internal sealed class PackageFiles : IDisposable
{
    private readonly List<FileStream> streams = [];

    public FileStream Open(string path)
    {
        var stream = File.OpenRead(path);
        streams.Add(stream);
        return stream;
    }

    public string CheckHash(string path, string expected) =>
        Inspect(() => Convert.ToHexString(SHA256.HashData(Open(path))) == expected ? "match" : "mismatch");

    public (string Hash, string Signature) CheckExecutable(string path, string publicKey)
    {
        byte[] digest;
        try
        {
            digest = SHA256.HashData(Open(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (Failure(e), "notChecked");
        }

        string hash = Inspect(() =>
        {
            var stream = Open(path + ".sha256");
            if (stream.Length > 128)
                return "mismatch";
            using var reader = new StreamReader(stream, leaveOpen: true);
            return Convert
                .ToHexString(digest)
                .Equals(reader.ReadToEnd().Trim(), StringComparison.OrdinalIgnoreCase)
                ? "match"
                : "mismatch";
        });

        string signature = Inspect(() =>
        {
            var file = Open(path + ".sig");
            if (file.Length != 64)
                return "invalid";
            Span<byte> bytes = stackalloc byte[64];
            file.ReadExactly(bytes);
            var pair = publicKey.Split('.');
            if (pair.Length != 2)
                return "invalid";
            using var key = ECDsa.Create(
                new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint
                    {
                        X = Convert.FromBase64String(pair[0]),
                        Y = Convert.FromBase64String(pair[1]),
                    },
                }
            );
            return key.VerifyHash(digest, bytes, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? "valid"
                : "invalid";
        });
        return (hash, signature);
    }

    private static string Inspect(Func<string> check)
    {
        try
        {
            return check();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Failure(e);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return "invalid";
        }
    }

    private static string Failure(Exception e) =>
        e is FileNotFoundException or DirectoryNotFoundException ? "missing" : "unreadable";

    public void Dispose()
    {
        foreach (var stream in streams)
            stream.Dispose();
        streams.Clear();
    }
}
