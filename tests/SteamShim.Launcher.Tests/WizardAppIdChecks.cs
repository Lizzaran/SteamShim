using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Store;

public sealed partial class LauncherTests
{
    private static string GameResults(params string[] names)
    {
        var rows = names.Select(
            (name, i) =>
                $$"""{"item_type":0,"type":0,"success":1,"visible":true,"appid":{{101 + i}},"name":"{{JsonEncodedText.Encode(name)}}"}"""
        );
        return """{"response":{"store_items":[""" + string.Join(",", rows) + "]}}";
    }

    [TestMethod]
    public async Task WizardSuggestsOnlyASingleGameOrUniqueExactTitle()
    {
        var folder = root.CreateSubdirectory("Solar Run").FullName;
        var title = GameScanner.SuggestTitle(CreateGameExecutable(folder, "Example.exe"));
        var stub = new StoreStub();
        using var http = new HttpClient(stub);
        var store = new StoreSearch(http, TimeSpan.Zero);
        using var wizard = new AddGameViewModel();

        async Task Search(string expected, params string[] names)
        {
            stub.Replies.Enqueue(GameResults(names));
            await wizard.OpenFolderAsync(folder, store);
            Check(
                wizard.Title == title && wizard.AppIdText == expected,
                "only an unambiguous game fills the ID"
            );
            Check(!wizard.IsWorking && wizard.CanAdd, "store search returns control to the form");
        }

        await Search("101", "A different spelling");
        Check(wizard.ToRecord()?.AppId == 101 && wizard.AppChanged, "suggestions can be saved or reset");
        await Search("102", title + " II", title.ToUpperInvariant(), "Other");
        await Search("", title.ToLowerInvariant(), title.ToUpperInvariant());
        await Search("", title + " II", title + " III");
        await Search("");
        Check(stub.Requests.Count == 5, "one search per folder opening");
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "480");
        await wizard.OpenFolderAsync(folder, store);
        Check(wizard.AppIdText == "480" && stub.Requests.Count == 5, "local ID avoids the network");
    }

    [TestMethod]
    public async Task WizardKeepsUserEditsWhileLookupIsPending()
    {
        var folder = root.CreateSubdirectory("Pending lookup").FullName;
        CreateGameExecutable(folder, "Example.exe");
        foreach (var edit in new[] { "title", "id", "folder", "manual", "close" })
        {
            var handler = new DelayedCatalog();
            using var http = new HttpClient(handler);
            using var wizard = new AddGameViewModel();
            var pending = wizard.OpenFolderAsync(folder, new StoreSearch(http));
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(wizard.IsWorking && !wizard.Busy && wizard.CanAdd, "the form remains editable");
            switch (edit)
            {
                case "title":
                    wizard.Title = "My game";
                    break;
                case "id":
                    wizard.AppIdText = "999";
                    break;
                case "folder":
                    wizard.Folder = "";
                    break;
                case "manual":
                    wizard.CancelAppLookup();
                    break;
                case "close":
                    wizard.Dispose();
                    break;
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Check(
                !wizard.IsWorking && wizard.AppIdText == (edit == "id" ? "999" : ""),
                "canceled on " + edit
            );
        }
    }

    [TestMethod]
    public async Task WizardStillWorksWhenStoreLookupFails()
    {
        var folder = root.CreateSubdirectory("Lookup offline").FullName;
        CreateGameExecutable(folder, "Example.exe");
        var stub = new StoreStub { Code = System.Net.HttpStatusCode.ServiceUnavailable };
        stub.Replies.Enqueue("");
        using var http = new HttpClient(stub);
        using var wizard = new AddGameViewModel();
        await wizard.OpenFolderAsync(folder, new StoreSearch(http));
        Check(wizard.CanAdd && wizard.AppIdText == "" && !wizard.IsWorking, "offline scan still usable");
        wizard.AppIdText = "42";
        Check(wizard.ToRecord()?.AppId == 42, "manual entry after failed lookup");
    }
}
