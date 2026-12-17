using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;

public sealed partial class LauncherTests
{
    [TestMethod]
    public async Task WizardSavesOnlyCheckedDlcAndRetainsChoicesAcrossSearches()
    {
        var folder = root.CreateSubdirectory("wizard-catalog").FullName;
        CreateGameExecutable(folder, "Example.exe");
        var store = new StoreStub();
        using var model = new AddGameViewModel(new SteamCatalog(store, TimeSpan.Zero));
        await model.ScanAsync(folder);
        model.AppIdText = " 0070 ";
        store.Replies.Enqueue("""{"70":{"data":{"dlc":[101,102,103,101]}}}""");
        store.Replies.Enqueue(
            """{"101":{"data":{"name":"Art Book"}},"102":{"data":{"name":"Soundtrack"}}}"""
        );
        await model.FetchDlcAsync();
        var list = model.Dlc;
        Check(list.Count == "3 / 3" && list.CanClear && !list.CanSelect, "initial choices match the catalog");
        Check(
            list.Visible[2].DisplayName.Length > 0 && list.Visible[2].Item.Name == "",
            "unnamed DLC gets a display label only"
        );
        list.Visible[1].Chosen = false;
        list.Filter = "BOOK 101";
        Check(list.Visible.Length == 1 && list.Visible[0].Item.Id == 101, "filter by name and ID");
        list.ClearCommand.Execute(null);
        Check(
            list.Count == "1 / 3" && !list.CanClear && list.CanSelect,
            "bulk clear only affects visible rows"
        );
        list.Filter = "unknown";
        Check(!list.HasMatches && !list.CanSelect && !list.CanClear, "empty filter results have no actions");
        list.Filter = "103";
        var record = model.ToRecord()!;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(record);
        Check(
            library.LoadDlc(record.Id).Single() is { AppId: 103, Name: "" },
            "only the remaining checked ID reaches the library"
        );

        model.AppIdText = "70";
        store.Replies.Enqueue("""{"70":{"data":{"dlc":[103,101,102]}}}""");
        store.Replies.Enqueue("""{"103":{"data":{"name":"Expansion"}}}""");
        await model.FetchDlcAsync();
        Check(
            list.Visible.Single().Chosen && list.Count == "1 / 3",
            "refresh preserves the filter and decisions by ID"
        );
        list.Filter = "";
        list.SelectCommand.Execute(null);
        Check(list.Count == "3 / 3", "select all restores every row");
        list.ClearCommand.Execute(null);
        Check(
            model.CanAdd && LibraryImport.ReadCatalog(IniFile.Parse(model.ToRecord()!.IniText)).Count == 0,
            "a game can be added without any of the results"
        );
        model.AppIdText = "invalid";
        Check(
            !model.CanAdd && !model.CanFetchDlc && model.AppIdError != null,
            "invalid IDs are flagged before saving"
        );
        model.AppIdText = "71";
        Check(
            !list.HasItems && list.Filter == "" && model.CanAdd && model.CanFetchDlc,
            "changing App ID resets the lookup"
        );
    }

    [TestMethod]
    public async Task WizardEditsImportedDlcOnlyInDraft()
    {
        var folder = root.CreateSubdirectory("wizard-local").FullName;
        CreateGameExecutable(folder, "Example.exe");
        var file = Path.Combine(folder, "SteamShim.ini");
        const string original =
            "[Main]\nRealAppId=70\n[DLC]\n001=Local title\n; keep this note\n2=Book\n[Custom]\nKey=keep\n";
        File.WriteAllText(file, original);
        using var model = new AddGameViewModel();
        await model.ScanAsync(folder);
        Check(model.Dlc.Count == "2 / 2", "imported entries are shown without a store request");
        model.Dlc.SetResults([new DlcEntry(1, "Store title"), new DlcEntry(3, "Soundtrack")]);
        Check(
            model.Dlc.Count == "3 / 3" && model.Dlc.Visible[0].Item.Name == "Local title",
            "local names win over duplicate store rows"
        );
        model.Dlc.Visible[1].Chosen = false;
        model.Dlc.Filter = "Book";
        var proposed = model.ToRecord()!.IniText;
        var doc = IniFile.Parse(proposed);
        Check(
            doc.Get("DLC", "001") == "Local title"
                && doc.Get("DLC", "2") is null
                && doc.Get("DLC", "3") == "Soundtrack",
            "selection includes checked rows hidden by a filter and respects padded IDs"
        );
        Check(
            doc.Get("Custom", "Key") == "keep" && proposed.Contains("; keep this note"),
            "unrelated text is retained"
        );
        model.Dlc.Filter = "";
        model.Dlc.ClearCommand.Execute(null);
        model.AppIdText = "71";
        Check(model.Dlc.Count == "0 / 2", "changing the lookup keeps imported entries unchecked");
        Check(
            !IniFile.Parse(model.ToRecord()!.IniText).Section("DLC").Any(),
            "clear all also removes imported entries from the proposal"
        );
        Check(File.ReadAllText(file) == original, "the wizard never rewrites the source file");
    }
}
