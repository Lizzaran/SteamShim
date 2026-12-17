using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.ViewModels;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckGameFolderLabel()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord
        {
            Title = "Sample",
            Folder = root.FullName,
            ProfileMode = "Standalone",
        };
        File.WriteAllText(Path.Combine(root.FullName, "SteamShim.ini"), "[Main]\nLanguage=english\n");
        var editor = new ProfileEditorViewModel(GameProfiles.ForGame(game, library));
        Check(editor.ProfileMode == "In game folder", "the editor uses the launcher storage label");
    }

    [TestMethod]
    public async Task CheckManagedEditor()
    {
        using var library = GameLibrary.CreateTemporary();
        var game = new GameRecord { Title = "First", Folder = root.FullName };
        library.Insert(game);
        var dialogs = new FakeDialogs { Choice = UnsavedChoice.Save };
        var editor = new ProfileEditorViewModel(GameProfiles.ForGame(game, library));
        editor.AttachDialogs(dialogs);
        Check(
            editor.ProfileName == game.Title && editor.ProfileMode == "In library",
            "library context reaches editor"
        );

        editor.Language = "german";
        Check(await editor.CanLeaveAsync() && !editor.IsDirty, "managed save permits closing");
        var saved = library.FindByFolder(game.Folder)!;
        Check(GameProfiles.ForGame(saved, library).Saved.Language == "german", "editor writes to library");

        editor.Language = "french";
        saved.Title = "Renamed";
        library.Update(saved);
        Check(
            !await editor.CanLeaveAsync() && editor.IsDirty && dialogs.Error == "Save failed",
            "conflicting library update keeps editor open"
        );
        var newer = library.FindByFolder(game.Folder)!;
        Check(
            newer.Title == "Renamed" && GameProfiles.ForGame(newer, library).Saved.Language == "german",
            "stale editor leaves the newer record untouched"
        );

        dialogs.SavePath = Path.Combine(root.FullName, "copy.ini");
        Check(
            await editor.SaveAsync(true) && editor.ProfileMode == "Local profile",
            "save as detaches a local copy"
        );
        Check(Profile.Open(dialogs.SavePath).Saved.Language == "french", "copy preserves the draft");
        Check(
            !File.Exists(Path.Combine(root.FullName, "SteamShim.ini")),
            "managed save leaves game files alone"
        );
    }
}
