using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SteamShim.Launcher.Library;

// Links the launcher with a game ID instead of a game executable or loader.
// The launcher resolves the current settings mode when the shortcut is used.
internal sealed record ShortcutIcon(string Path, int Index);

internal static partial class DesktopShortcut
{
    internal static string Create(
        string desktop,
        string title,
        string launcher,
        string arguments,
        ShortcutIcon? icon = null
    )
    {
        if (!Path.IsPathFullyQualified(desktop) || !Directory.Exists(desktop))
            throw new DirectoryNotFoundException("Windows could not find your desktop folder.");
        if (
            !Path.IsPathFullyQualified(launcher)
            || !launcher.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(launcher)
        )
            throw new FileNotFoundException("The launcher executable is missing.", launcher);
        if (icon != null && (!Path.IsPathFullyQualified(icon.Path) || !File.Exists(icon.Path)))
            throw new FileNotFoundException("The shortcut icon is missing.", icon.Path);

        var name = FileName(title);
        var temporary = Path.Combine(desktop, $".{Guid.NewGuid():N}.lnk");
        try
        {
            SaveLink(temporary, Path.GetFullPath(launcher), arguments, icon);
            // Publish without replacing a user's existing shortcut, even if another writer wins the race.
            for (int i = 1; ; i++)
            {
                var path = Path.Combine(desktop, i == 1 ? $"{name}.lnk" : $"{name} ({i}).lnk");
                try
                {
                    File.Move(temporary, path);
                    return path;
                }
                catch (IOException) when (i < 999 && Path.Exists(path)) { }
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static string FileName(string title)
    {
        var name = string.Join(
            " ",
            title.Split(
                Path.GetInvalidFileNameChars(),
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        );
        if (name.Length > 120)
            name = name[..(char.IsHighSurrogate(name[119]) ? 119 : 120)];
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0)
            return "Game";
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return
            stem is "CON" or "PRN" or "AUX" or "NUL"
            || (
                stem.Length == 4
                && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                && "0123456789¹²³".Contains(stem[3])
            )
            ? "_" + name
            : name;
    }

    private static void SaveLink(string path, string target, string arguments, ShortcutIcon? icon)
    {
        const int changedApartment = unchecked((int)0x80010106);
        var initialized = CoInitializeEx(0, 0);
        if (initialized != changedApartment)
            Marshal.ThrowExceptionForHR(initialized);
        try
        {
            var shellLink = new Guid("00021401-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(
                CoCreateInstance(shellLink, 0, 1, typeof(IShellLinkW).GUID, out var link)
            );
            try
            {
                link.SetPath(target);
                link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
                link.SetArguments(arguments);
                if (icon != null)
                    link.SetIconLocation(icon.Path, icon.Index);
                ((IPersistFile)link).Save(path, 1);
            }
            finally
            {
                ((ComObject)(object)link).FinalRelease();
            }
        }
        finally
        {
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid clsid,
        nint outer,
        uint context,
        in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IShellLinkW>))] out IShellLinkW link
    );
}

// Source-generated Windows Shell bindings keep shortcut creation compatible with NativeAOT.
// Methods follow the Windows SDK declarations through the last member we use.
[GeneratedComInterface(
    Options = ComInterfaceOptions.ComObjectWrapper,
    StringMarshalling = StringMarshalling.Utf16
)]
[Guid("000214F9-0000-0000-C000-000000000046")]
internal partial interface IShellLinkW
{
    void GetPath(nint file, int length, nint data, uint flags);
    void GetIDList(out nint pidl);
    void SetIDList(nint pidl);
    void GetDescription(nint text, int length);
    void SetDescription(string text);
    void GetWorkingDirectory(nint directory, int length);
    void SetWorkingDirectory(string directory);
    void GetArguments(nint text, int length);
    void SetArguments(string text);
    void GetHotkey(out ushort hotkey);
    void SetHotkey(ushort hotkey);
    void GetShowCmd(out int command);
    void SetShowCmd(int command);
    void GetIconLocation(nint file, int length, out int index);
    void SetIconLocation(string file, int index);
    void SetRelativePath(string path, uint reserved);
    void Resolve(nint owner, uint flags);
    void SetPath(string file);
}

[GeneratedComInterface(
    Options = ComInterfaceOptions.ComObjectWrapper,
    StringMarshalling = StringMarshalling.Utf16
)]
[Guid("0000010B-0000-0000-C000-000000000046")]
internal partial interface IPersistFile
{
    void GetClassID(out Guid clsid);
    void IsDirty();
    void Load(string file, uint mode);
    void Save(string file, int remember);
}
