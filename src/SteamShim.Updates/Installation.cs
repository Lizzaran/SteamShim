using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Updates;

internal sealed record Change(string Name, string? Before, string After);

internal sealed record Recovery(Guid Id, Change[] Changes);

[JsonSerializable(typeof(Recovery))]
internal sealed partial class RecoveryContext : JsonSerializerContext;

// All destinations are relative to one flat distribution. The journal includes hashes for
// both sides so a crash or a failed rollback can be retried without clobbering later edits.
internal sealed class Installation(string folder)
{
    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    internal string Updater => Path.Combine(Root, UpdatePackage.Updater);
    internal string Launcher => Path.Combine(Root, UpdatePackage.Launcher);
    internal bool IsDevelopment =>
        File.Exists(Path.Combine(Root, "bundle", "SteamShim.Loader.exe"))
        || File.Exists(Path.Combine(Root, "SteamShim.Launcher.runtimeconfig.json"))
        || File.Exists(Path.Combine(Root, "SteamShim.Updater.runtimeconfig.json"));
    private string Journal => Path.Combine(Root, ".steamshim-update.json");
    internal bool Interrupted => File.Exists(Journal);

    internal Version InstalledVersion(Version fallback)
    {
        if (!File.Exists(Launcher))
            return fallback;
        var info = FileVersionInfo.GetVersionInfo(Launcher);
        return info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0
            ? fallback
            : new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Updates cannot follow symbolic links or directory junctions.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private IDisposable Lock()
    {
        if (IsDevelopment)
            throw new IOException("Update a portable release folder. Development builds are excluded.");
        // A mounted drive can itself carry a reparse tag. Check every path component
        // below the volume root, including the installation directory and x86.
        for (var directory = new DirectoryInfo(Root); directory.Parent != null; directory = directory.Parent)
            RejectLink(directory.FullName);
        RejectLink(Path.Combine(Root, "x86"));
        RejectLink(Journal);
        var path = Path.Combine(Root, ".steamshim-update.lock");
        RejectLink(path);
        return new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            1,
            FileOptions.DeleteOnClose
        );
    }

    private string Target(string name)
    {
        if (!UpdatePackage.Names.Contains(name))
            throw new InvalidDataException("Unknown update target.");
        var path = Path.Combine(Root, name);
        RejectLink(path);
        return path;
    }

    private string Backup(Guid id, string name) =>
        Path.Combine(Root, $".steamshim-{id:N}-{Array.IndexOf(UpdatePackage.Names, name)}.bak");

    private static string? Fingerprint(string path)
    {
        if (Directory.Exists(path))
            throw new IOException($"Expected a file at {path}.");
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal int Install(UpdatePackage package, Version installed)
    {
        using var lease = Lock();
        if (Interrupted)
            throw new IOException("Recover the interrupted update first.");
        if (
            Version.Parse(package.Manifest.Version) < InstalledVersion(installed)
            || Version.Parse(package.Manifest.Version) < installed
        )
            throw new InvalidDataException("Cannot install an older release.");

        var changes = new List<Change>();
        foreach (var name in UpdatePackage.Names)
        {
            var path = Target(name);
            if (name == UpdatePackage.Ini && File.Exists(path))
                continue;
            string? before;
            try
            {
                before = Fingerprint(path);
                if (before == package.Manifest.Files[name])
                    continue;
                if (before != null)
                {
                    using var check = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
            }
            catch (IOException error)
            {
                throw new IOException($"Close SteamShim and any running games. Cannot access {name}.", error);
            }
            changes.Add(new(name, before, package.Manifest.Files[name]));
        }
        if (changes.Count == 0)
            return 0;

        var recovery = new Recovery(Guid.NewGuid(), changes.ToArray());
        AtomicFile.Create(
            Journal,
            JsonSerializer.SerializeToUtf8Bytes(recovery, RecoveryContext.Default.Recovery)
        );
        try
        {
            foreach (var change in changes)
            {
                var path = Target(change.Name);
                if (Fingerprint(path) != change.Before)
                    throw new IOException($"{change.Name} changed during installation.");
                var bytes = package.Files[change.Name];
                if (change.Before == null)
                    AtomicFile.Create(path, bytes);
                else
                    AtomicFile.ReplaceWithBackup(path, bytes, Backup(recovery.Id, change.Name));
                if (Fingerprint(path) != change.After)
                    throw new IOException($"Could not verify {change.Name} after installation.");
            }
            File.Delete(Journal);
        }
        catch
        {
            RollBack(recovery);
            throw;
        }
        CleanBackups(recovery);
        return changes.Count;
    }

    internal void Recover()
    {
        using var lease = Lock();
        if (!Interrupted)
            return;
        if (new FileInfo(Journal).Length > 16384)
            throw new InvalidDataException("Invalid update journal.");
        var recovery = JsonSerializer.Deserialize(
            File.ReadAllBytes(Journal),
            RecoveryContext.Default.Recovery
        );
        if (
            recovery?.Changes == null
            || recovery.Id == Guid.Empty
            || recovery.Changes.Any(c =>
                c == null
                || !UpdatePackage.Names.Contains(c.Name)
                || c.After?.Length != 64
                || c.Before is { Length: not 64 }
                || (c.Name == UpdatePackage.Ini && c.Before != null)
            )
            || recovery.Changes.DistinctBy(c => c.Name).Count() != recovery.Changes.Length
        )
            throw new InvalidDataException("Invalid update journal.");
        RollBack(recovery);
    }

    private void RollBack(Recovery recovery)
    {
        foreach (var change in recovery.Changes.Reverse())
        {
            var path = Target(change.Name);
            var current = Fingerprint(path);
            if (current == change.Before)
                continue;
            var backup = Backup(recovery.Id, change.Name);
            RejectLink(backup);
            if (current != change.After || Fingerprint(backup) != change.Before)
                throw new IOException($"Cannot safely restore {change.Name}. The update backups were kept.");
            if (change.Before == null)
                File.Delete(path);
            else
                File.Move(backup, path, overwrite: true);
        }
        File.Delete(Journal);
        CleanBackups(recovery);
    }

    private void CleanBackups(Recovery recovery)
    {
        foreach (var change in recovery.Changes.Where(c => c.Before != null))
        {
            try
            {
                var backup = Backup(recovery.Id, change.Name);
                RejectLink(backup);
                if (Fingerprint(backup) == change.Before)
                    File.Delete(backup);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Commit already succeeded. An unused backup cannot invalidate it.
            }
        }
    }
}
