using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;
using SteamShim.Shell.Views;

namespace SteamShim.DesktopUI;

public sealed partial class GuiApplication : Application
{
    static bool check;
#if !CONFIGURATOR
    private static LauncherInstance? instance;
    private static bool instanceCheck;
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        check = args is ["--ui-check"];
#if !CONFIGURATOR
        instanceCheck = args is ["--ui-check-instance", _] && Guid.TryParseExact(args[1], "N", out _);
        check |= instanceCheck;
        using var owner =
            !check || instanceCheck
                ? new LauncherInstance(
                    instanceCheck ? "SteamShim.Test." + args[1] : "SteamShim.Desktop.Launcher"
                )
                : null;
        if (owner is { IsPrimary: false })
            return instanceCheck ? 12 : 0;
        instance = owner;
#endif
        DesktopInfo.LogToDisk = !check;
        if (check && Environment.GetEnvironmentVariable("STEAMSHIM_TEST_BUILD") is { } expected)
        {
            if (!string.Equals(expected, DesktopInfo.BuildId, StringComparison.Ordinal))
                return 43;
        }
        return AppBuilder
            .Configure<GuiApplication>()
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

#if CONFIGURATOR
    // Exercise both destinations with local results. No store requests or profile writes.
    private static bool CheckStorePickers()
    {
        var editor = new ConfigEditorViewModel(
            new Profile(
                initial: new Preferences
                {
                    AppId = "10",
                    FakeAppId = "20",
                    Dlc = [new AddOn("80", "Test")],
                }
            )
        );
        var alternate = new StorePicker(StoreTarget.FakeAppId, editor, StoreSearch.Default);
        var standard = new StorePicker(StoreTarget.AppId, editor, StoreSearch.Default);
        try
        {
            if (
                alternate.FindControl<TextBox>("Query")?.Text != "20"
                || standard.FindControl<TextBox>("Query")?.Text != "10"
                || alternate.Title == standard.Title
            )
                return false;
            alternate.ApplySelection(editor, null);
            standard.ApplySelection(editor, []);
            if (editor.IsDirty)
                return false;

            alternate.ApplySelection(editor, [new StoreItem(30, "First choice")]);
            if (!editor.StoreTabDirty || editor.AppChanged || editor.FakeAppId != "30")
                return false;

            standard.ApplySelection(editor, [new StoreItem(40, "Second choice")]);
            return editor.AppId == "40" && editor.FakeAppId == "30" && !editor.DlcDirty;
        }
        finally
        {
            alternate.Close();
            standard.Close();
        }
    }
#else
    // Called only for a hidden --ui-check window with its own disposable library.
    private static async Task<bool> CheckSearchAsync(
        SteamShim.Launcher.ViewModels.LauncherViewModel model,
        GameLibrary temporary
    )
    {
        var root = Path.GetDirectoryName(temporary.LibraryPath)!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
        var ini = Path.Combine(folder, "SteamShim.ini");
        temporary.Insert(
            new GameRecord
            {
                Title = "First",
                Folder = root,
                Exe = "first.exe",
            }
        );
        temporary.Insert(
            new GameRecord
            {
                Title = "Second",
                Folder = folder,
                ProfileMode = "Standalone",
                Exe = "outdated.exe",
            }
        );
        File.WriteAllText(ini, "[Profile.Game]\nAppId=82115371\nExecutable=second-game.exe\n");
        await model.ReloadAsync();
        if (model.Selected?.Title != "First")
            return false;
        var before = File.ReadAllBytes(temporary.LibraryPath);
        model.SearchText = "82115371";
        await model.SearchCompletion;
        if (model.Selected?.ExeName != "second-game.exe" || model.VisibleGames.Count != 1)
            return false;
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=changed.exe\n");
        model.SearchText = "first.exe";
        model.SearchText = "changed.exe";
        await model.SearchCompletion;
        if (model.Selected?.AppIdText != "64995267" || model.VisibleGames.Count != 1)
            return false;
        model.SearchText = "outdated.exe";
        await model.SearchCompletion;
        if (!model.NoMatches)
            return false;
        model.SearchText = "first.exe";
        var pending = model.SearchCompletion;
        model.SearchText = "";
        await pending;
        model.ModeFilter = 1;
        if (model.VisibleGames.Count != 1 || model.Selected?.Title != "First")
            return false;
        model.SearchText = "first";
        if (!model.SearchCompletion.IsCompleted)
            return false;
        model.ClearSearchCommand.Execute(null);
        if (model.ModeFilter != 1 || model.HasSearch)
            return false;
        model.ModeFilter = 2;
        if (model.VisibleGames.Count != 1 || model.Selected?.Title != "Second")
            return false;
        model.SearchText = "no matching game";
        await model.SearchCompletion;
        if (!model.NoMatches)
            return false;
        model.ClearFiltersCommand.Execute(null);
        if (model.ModeFilter != 0 || model.HasSearch || model.Selected?.Title != "Second")
            return false;
        model.SearchText = "no matching game";
        await model.SearchCompletion;
        model.ClearSearchCommand.Execute(null);
        if (model.Selected?.Title != "Second")
            return false;
        // A filtered reload must keep the selection, even if it matches only after reading an INI.
        model.SearchText = ".exe";
        await model.SearchCompletion;
        model.Selected = model.VisibleGames.Single(game => game.Title == "Second");
        var stamp = File.GetLastWriteTimeUtc(ini);
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=updated.exe\n");
        File.SetLastWriteTimeUtc(ini, stamp);
        await model.RefreshAsync();
        if (model.Selected?.ExeName != "updated.exe")
            return false;
        model.SearchText = "";
        File.WriteAllText(ini, "[Profile.Game]\nAppId=64995267\nExecutable=renamed.exe\n");
        File.SetLastWriteTimeUtc(ini, stamp);
        await model.RefreshDetailsAsync(default);
        if (model.Selected?.ExeName != "renamed.exe")
            return false;
        File.WriteAllText(ini, "[Main\nLanguage=french\n");
        await model.RefreshDetailsAsync(default);
        if (model.Selected is not { HasWarning: true, Executable: "" })
            return false;
        var point = DesktopWindow.Clamp(new PixelRect(-1920, 0, 1920, 1040), 1.5, 50, -300, 900, 620);
        if (
            point != new PixelPoint(-1350, 0)
            || model.VisibleGames.Count != 2
            || !before.AsSpan().SequenceEqual(File.ReadAllBytes(temporary.LibraryPath))
        )
            return false;
        // The user can add a folder again before the next external-change poll.
        using var other = new GameLibrary(root);
        other.Delete(model.Selected.Record.Id);
        await model.AddFolderAsync(folder);
        if (model.Selected?.Record.Folder != folder || model.Games.Count != 2)
            return false;
        other.LoadGames();
        other.Delete(model.Selected.Record.Id);
        await model.AddDroppedAsync([folder, folder]);
        if (model.Selected?.Record.Folder != folder || model.Games.Count != 2)
            return false;
        var journal = temporary.LibraryPath + ".profile-move";
        File.WriteAllText(journal, "{");
        await model.RefreshAsync();
        if (!model.LoadFailed || model.CanRestore)
            return false;
        File.Delete(journal);
        await model.RefreshDetailsAsync(default);
        return !model.LoadFailed && model.Selected?.Record.Folder == folder;
    }
#endif

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
#if CONFIGURATOR
            var model = new ConfigEditorViewModel();
            var main = new SteamShim.Configurator.Views.MainWindow(model);
#else
            var temporary = check ? GameLibrary.CreateTemporary() : null;
            var main =
                temporary != null
                    ? new SteamShim.Launcher.Views.MainWindow(temporary)
                    : new SteamShim.Launcher.Views.MainWindow();
            main.Opened += (_, _) =>
                instance?.OnActivation(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (instanceCheck)
                        {
                            life.Shutdown(0);
                            return;
                        }
                        if (!main.IsVisible)
                            return;
                        if (main.WindowState == WindowState.Minimized)
                            main.WindowState = WindowState.Normal;
                        var target = life.Windows.LastOrDefault(w => w.IsVisible && w.IsEnabled) ?? main;
                        target.Activate();
                    })
                );
#endif
            if (check)
            {
                main.ShowInTaskbar = false;
                main.Opacity = 0;
                main.ShowActivated = false;
                main.Opened += (_, _) =>
                    Dispatcher.UIThread.Post(
#if CONFIGURATOR
                        () =>
#else
                        async () =>
#endif
                        {
                            bool ok =
                                main.Bounds.Width > 400
                                && main.GetVisualDescendants().OfType<TextBox>().Any();
#if CONFIGURATOR
                            ok &= CheckStorePickers();
                            ok &= main.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(x => x.Text == "Game preferences");
                            ok &=
                                main.GetVisualDescendants()
                                    .OfType<TabControl>()
                                    .SingleOrDefault()
                                    ?.Items.Count == 6;
                            var language = main.GetVisualDescendants()
                                .OfType<ComboBox>()
                                .Single(x => x.Name == "FieldLanguage");
                            model.Load(
                                new Profile(initial: new Preferences { Language = "custom-language" })
                            );
                            ok &=
                                !model.IsDirty
                                && model.Language == "custom-language"
                                && language.SelectedItem is "custom-language";
                            model.Load(new Profile());
                            ok &= !model.IsDirty && language.SelectedItem is "english";
                            model.Executable = @"C:\Games\invalid:name.exe";
                            ok &= model.InvalidEditedPath != null;
                            model.ResetCommand.Execute("Executable");
                            ok &= !model.IsDirty && model.InvalidEditedPath == null;
                            model.Language = "german";
                            ok &= model.IsDirty;
                            model.Language = "english";
                            model.BuildId = "bad";
                            model.AppId = "-2";
                            ok &=
                                model.BuildError != null
                                && model.AppError != null
                                && model.GeneralDirty
                                && model.StoreDirty;
                            model.ResetCommand.Execute("BuildId");
                            model.ResetCommand.Execute("AppId");
                            ok &= !model.IsDirty && model.BuildError == null && model.AppError == null;
                            model.AddDlcCommand.Execute(null);
                            model.Dlcs[0].Id = "7";
                            model.AddDlcCommand.Execute(null);
                            model.Dlcs[1].Id = "007";
                            ok &= model.DlcDirty && model.Dlcs.All(row => row.Error != null);
                            model.ClearDlc();
                            ok &= !model.IsDirty;
                            model.UndoDlcCommand.Execute(null);
                            ok &= model.Dlcs.Count == 2 && model.DlcDirty;
                            model.Dlcs[1].RevertCommand.Execute(null);
                            ok &= model.Dlcs[1].Id == "" && model.Dlcs[0].Error == null;
                            model.ClearDlc();
                            model.Interfaces[0].Enabled = true;
                            model.Interfaces[0].ResetCommand.Execute(null);
                            ok &=
                                !model.IsDirty && model.Interfaces.All(option => option.Help != option.Name);
                            bool? clearEnabled = null;
                            model.AddOns.PropertyChanged += (_, change) =>
                            {
                                if (change.PropertyName == nameof(model.AddOns.CanClearDlc))
                                    clearEnabled = model.AddOns.CanClearDlc;
                            };
                            model.Load(
                                new Profile(initial: new Preferences { Dlc = [new AddOn("7", "Test")] })
                            );
                            ok &= clearEnabled == true;
                            model.Load(new Profile());
                            ok &= clearEnabled == false;
#else
                            var model = (SteamShim.Launcher.ViewModels.LauncherViewModel)main.DataContext!;
                            await model.InitialLoad;
                            ok &= !model.HasGames && !model.LoadFailed && model.Selected is null;
                            if (ok && !instanceCheck && temporary != null)
                                ok = await CheckSearchAsync(model, temporary);
#endif
                            if (OperatingSystem.IsWindows())
                            {
                                ok &= main.IsExtendedIntoWindowDecorations;
                                var buttons = main.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("caption"))
                                    .ToArray();
                                ok &=
                                    buttons.Length == 3
                                    && buttons.Any(b => b.Name == "CloseWindow" && b.IsEffectivelyEnabled)
                                    && buttons.Any(b => b.Name == "Maximize" && !b.IsEffectivelyEnabled)
                                    && buttons.Any(b => b.Name == "Minimize" && b.IsEffectivelyEnabled)
                                    && !main.CanMaximize
                                    && main.CanResize
                                    && main.MinWidth < main.MaxWidth
                                    && double.IsFinite(main.MaxWidth)
                                    && main.MinHeight < main.MaxHeight
                                    && double.IsFinite(main.MaxHeight);
                            }
#if !CONFIGURATOR
                            if (instanceCheck && ok)
                            {
                                DispatcherTimer.RunOnce(() => life.Shutdown(42), TimeSpan.FromSeconds(25));
                                return;
                            }
#endif
                            // An older executable cannot silently pass the fingerprint check.
                            life.Shutdown(
                                !ok ? 41
                                : Environment.GetEnvironmentVariable("STEAMSHIM_TEST_BUILD") != null ? 44
                                : 0
                            );
                        },
                        DispatcherPriority.Background
                    );
            }
            life.MainWindow = main;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
