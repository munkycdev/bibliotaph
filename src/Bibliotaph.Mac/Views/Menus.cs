using AppKit;
using Bibliotaph.Presentation.Services;
using ObjCRuntime;

namespace Bibliotaph.Mac.Views;

/// <summary>The menu bar. Standard items use AppKit's own actions, so the responder chain does the work.</summary>
static class Menus
{
    public static NSMenu Build(MainWindowController main)
    {
        var bar = new NSMenu();
        // The Services menu every Mac app has, which macOS fills in.
        var services = new NSMenuItem("Services") { Submenu = new NSMenu("Services") };
        NSApplication.SharedApplication.ServicesMenu = services.Submenu;

        bar.AddItem(Top("Bibliotaph",
            new NSMenuItem("About Bibliotaph", (_, _) => AboutPanel.Show()),
            RestartToUpdate(main),
            NSMenuItem.SeparatorItem,
            new NSMenuItem("Settings…", ",", (_, _) => main.ShowSettings()),
            new NSMenuItem("Your Web Library…", (_, _) => main.ShowDevices()),
            NSMenuItem.SeparatorItem,
            services,
            NSMenuItem.SeparatorItem,
            Item("Hide Bibliotaph", "hide:", "h"),
            Item("Hide Others", "hideOtherApplications:", "h", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            Item("Show All", "unhideAllApplications:"),
            NSMenuItem.SeparatorItem,
            Item("Quit Bibliotaph", "terminate:", "q")));

        bar.AddItem(Top("File",
            new NSMenuItem("Add Folder…", "o", (_, _) => main.AddFolder()),
            new NSMenuItem("Add a Folder from Storage…", (_, _) => main.AddFromStorage()),
            new NSMenuItem("Add a Book I Own Elsewhere…", (_, _) => main.AddElsewhereAsync().FireAndForget()),
            new NSMenuItem("Import from an Online Library…", (_, _) => main.ShowSettings(Presentation.Services.SettingsSection.OnlineLibraries)),
            new NSMenuItem("Check a Download…", (_, _) => main.Go(Presentation.Services.Route.DownloadCheck)),
            NSMenuItem.SeparatorItem,
            Item("Close", "performClose:", "w")));

        bar.AddItem(Top("Edit",
            Item("Undo", "undo:", "z"),
            Item("Redo", "redo:", "Z"),
            NSMenuItem.SeparatorItem,
            Item("Cut", "cut:", "x"),
            Item("Copy", "copy:", "c"),
            Item("Paste", "paste:", "v"),
            Item("Select All", "selectAll:", "a"),
            NSMenuItem.SeparatorItem,
            // In a book, Find looks in it, as Ctrl+F does on Windows; elsewhere it searches the library. A submenu, as
            // in every Mac app's Edit menu.
            Submenu("Find",
                Item("Find…", "readerFind:", "f"),
                Item("Find Next", "readerFindNext:", "g"),
                Item("Find Previous", "readerFindPrevious:", "G")),
            new NSMenuItem("Search Your Library", "k", (_, _) => main.FocusSearch()),
            Shortcut(new NSMenuItem("Ask Your Library", "f", (_, _) => main.ToggleAsk()), NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask)));

        bar.AddItem(Top("Go",
            Valid(new NSMenuItem("Back", "[", (_, _) => main.GoBack()), () => main.CanGoBack),
            Valid(new NSMenuItem("Forward", "]", (_, _) => main.GoForward()), () => main.CanGoForward),
            NSMenuItem.SeparatorItem,
            new NSMenuItem("Home", "H", (_, _) => main.Go(Route.Home)),
            new NSMenuItem("All Books", "L", (_, _) => main.Go(Route.Library)),
            new NSMenuItem("Collections", "", (_, _) => main.Go(Route.Collections)),
            new NSMenuItem("Binders", "", (_, _) => main.Go(Route.Sessions)),
            new NSMenuItem("Needs Review", "", (_, _) => main.Go(Route.NeedsReview)),
            new NSMenuItem("Summary", "", (_, _) => main.Go(Route.Summary)),
            NSMenuItem.SeparatorItem,
            Item("First Page", "readerFirstPage:", "\uF729", NSEventModifierMask.CommandKeyMask),
            Item("Last Page", "readerLastPage:", "\uF72B", NSEventModifierMask.CommandKeyMask),
            Item("Next Item in Binder", "binderNextItem:", "\uF703", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            Item("Previous Item in Binder", "binderPreviousItem:", "\uF702", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask)));

        // The Library's layouts, as Finder's View menu has its own; ticked for the one showing, and off elsewhere.
        var covers = new NSMenuItem("as Covers", "1", (_, _) => { if (main.Library is { } library) library.Layout = Index.LibraryLayout.Grid; });
        var list = new NSMenuItem("as List", "2", (_, _) => { if (main.Library is { } library) library.Layout = Index.LibraryLayout.List; });
        // Sort By, as Finder's View menu has it: the Library's orders, the one in use ticked.
        var sortBy = new NSMenuItem("Sort By") { Submenu = new NSMenu("Sort By") };
        var view = Top("View",
            covers,
            list,
            NSMenuItem.SeparatorItem,
            Item("Zoom In", "readerZoomIn:", "+"),
            Item("Zoom Out", "readerZoomOut:", "-"),
            Item("Fit Width", "readerFitWidth:", "0"),
            Item("Fit Page", "readerFitPage:", "0", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            NSMenuItem.SeparatorItem,
            sortBy,
            NSMenuItem.SeparatorItem,
            Item("Show Sidebar", "toggleSidebar:", "s", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask),
            Item("Show Inspector", "toggleInspector:", "i", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            // AppKit retitles it Hide Toolbar while the toolbar shows.
            Item("Show Toolbar", "toggleToolbarShown:", "t", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask),
            NSMenuItem.SeparatorItem,
            Appearance(main),
            Item("Enter Full Screen", "toggleFullScreen:", "f", NSEventModifierMask.CommandKeyMask | NSEventModifierMask.ControlKeyMask));
        covers.ValidateMenuItem = list.ValidateMenuItem = _ => main.Library is not null;
        view.Submenu!.Delegate = new Layouts(main, covers, list, sortBy);
        bar.AddItem(view);

        bar.AddItem(Controls(main.Player));

        var window = Top("Window",
            Item("Minimize", "performMiniaturize:", "m"),
            Item("Zoom", "performZoom:"),
            NSMenuItem.SeparatorItem,
            Item("Bring All to Front", "arrangeInFront:"));
        bar.AddItem(window);
        NSApplication.SharedApplication.WindowsMenu = window.Submenu;

        // Last, as on every Mac.
        var help = Top("Help",
            new NSMenuItem("Bibliotaph Help", (_, _) => NSWorkspace.SharedWorkspace.OpenUrl(new Foundation.NSUrl(Presentation.Services.AboutInfo.GuideUrl))),
            NSMenuItem.SeparatorItem,
            Shortcut(new NSMenuItem("Keyboard Shortcuts", "/", (_, _) => ShortcutsWindow.Show()), NSEventModifierMask.CommandKeyMask),
            NSMenuItem.SeparatorItem,
            new NSMenuItem("Copy Details for a Bug Report", (_, _) => AboutPanel.CopyDetails()));
        bar.AddItem(help);
        NSApplication.SharedApplication.HelpMenu = help.Submenu;

        return bar;
    }

    /// <summary>
    /// Controls, as Music has it: the music's Play, Next and Previous, Shuffle and Repeat ticked for what's on, the
    /// ambience's own items, and Fade Out Everything. The media keys and Control Centre do the music's from anywhere.
    /// </summary>
    static NSMenuItem Controls(Presentation.ViewModels.PlayerViewModel player)
    {
        var playPause = Valid(new NSMenuItem("Play", (_, _) => player.PlayPauseCommand.Execute(null)), () => player.HasMusic);
        playPause.ValidateMenuItem = entry =>
        {
            entry.Title = player.IsPlaying ? "Pause" : "Play";
            return player.HasMusic;
        };
        var shuffle = new NSMenuItem("Shuffle", (_, _) => player.ToggleShuffleCommand.Execute(null));
        shuffle.ValidateMenuItem = entry =>
        {
            entry.State = player.Shuffle ? NSCellStateValue.On : NSCellStateValue.Off;
            return player.HasMusic;
        };
        var repeat = new NSMenu("Repeat");
        foreach (var (title, mode) in new[] { ("Off", Core.RepeatMode.Off), ("All", Core.RepeatMode.All), ("One", Core.RepeatMode.One) })
        {
            var item = new NSMenuItem(title, (_, _) => player.Repeat = mode);
            item.ValidateMenuItem = entry =>
            {
                entry.State = player.Repeat == mode ? NSCellStateValue.On : NSCellStateValue.Off;
                return player.HasMusic;
            };
            repeat.AddItem(item);
        }
        var ambience = Valid(new NSMenuItem("Pause Ambience", (_, _) => player.ToggleLoopsCommand.Execute(null)), () => player.HasLoops);
        ambience.ValidateMenuItem = entry =>
        {
            entry.Title = player.AreLoopsPlaying ? "Pause Ambience" : "Play Ambience";
            return player.HasLoops;
        };
        return Top("Controls",
            playPause,
            Valid(new NSMenuItem("Next", (_, _) => player.NextCommand.Execute(null)), () => player.CanGoNext),
            Valid(new NSMenuItem("Previous", (_, _) => player.PreviousCommand.Execute(null)), () => player.HasMusic),
            NSMenuItem.SeparatorItem,
            shuffle,
            new NSMenuItem("Repeat") { Submenu = repeat },
            NSMenuItem.SeparatorItem,
            Valid(new NSMenuItem("Loop as Ambience", (_, _) => player.LoopCurrentAsAmbienceCommand.Execute(null)), () => player.HasMusic),
            ambience,
            NSMenuItem.SeparatorItem,
            Valid(new NSMenuItem("Fade Out Everything", (_, _) => player.FadeOutEverythingCommand.Execute(null)), () => player.IsShowing),
            Valid(new NSMenuItem("Stop and Close Player", (_, _) => player.CloseCommand.Execute(null)), () => player.IsShowing));
    }

    static NSMenuItem Submenu(string title, params NSMenuItem[] items)
    {
        var menu = new NSMenu(title);
        foreach (var item in items) menu.AddItem(item);
        return new NSMenuItem(title) { Submenu = menu };
    }

    /// <summary>An item dimmed while <paramref name="can"/> says it can't run, as Back is on the first page.</summary>
    static NSMenuItem Valid(NSMenuItem item, Func<bool> can)
    {
        item.ValidateMenuItem = _ => can();
        return item;
    }

    static NSMenuItem Shortcut(NSMenuItem item, NSEventModifierMask modifiers)
    {
        item.KeyEquivalentModifierMask = modifiers;
        return item;
    }

    /// <summary>Ticks the Library's layout as the View menu opens.</summary>
    sealed class Layouts(MainWindowController main, NSMenuItem covers, NSMenuItem list, NSMenuItem sortBy) : NSMenuDelegate
    {
        public override void MenuWillOpen(NSMenu menu)
        {
            var library = main.Library;
            covers.State = library?.Layout == Index.LibraryLayout.Grid ? NSCellStateValue.On : NSCellStateValue.Off;
            list.State = library?.Layout == Index.LibraryLayout.List ? NSCellStateValue.On : NSCellStateValue.Off;
            var orders = sortBy.Submenu!;
            orders.RemoveAllItems();
            if (library is not null)
                foreach (var item in LibraryController.SortMenu(library).Skip(1)) orders.AddItem(item);
            sortBy.Enabled = library is not null;
        }

        public override void MenuWillHighlightItem(NSMenu menu, NSMenuItem? item)
        {
        }
    }

    /// <summary>
    /// Appearance: as macOS, Light or Dark, ticked for the one in use; the Mac's place for what Windows' sidebar button
    /// switches. Settings › Preferences has the same choice.
    /// </summary>
    static NSMenuItem Appearance(MainWindowController main)
    {
        var menu = new NSMenu("Appearance");
        (string Title, Core.ThemePreference Preference)[] choices =
            [("Same as macOS", Core.ThemePreference.System), ("Light", Core.ThemePreference.Light), ("Dark", Core.ThemePreference.Dark)];
        foreach (var (title, preference) in choices)
        {
            var item = new NSMenuItem(title, (_, _) => main.Theme.SetPreferenceAsync(preference).FireAndForget());
            item.ValidateMenuItem = entry =>
            {
                entry.State = main.Theme.Preference == preference ? NSCellStateValue.On : NSCellStateValue.Off;
                return true;
            };
            menu.AddItem(item);
        }
        return new NSMenuItem("Appearance") { Submenu = menu };
    }

    /// <summary>An update downloaded in the background waits for this, as a game may be under way; dimmed until then.</summary>
    static NSMenuItem RestartToUpdate(MainWindowController main)
    {
        var item = new NSMenuItem("Restart to Update", (_, _) => main.RestartToUpdate());
        item.ValidateMenuItem = _ => main.UpdateReady;
        return item;
    }

    static NSMenuItem Top(string title, params NSMenuItem[] items)
    {
        var menu = new NSMenu(title);
        foreach (var item in items) menu.AddItem(item);
        return new NSMenuItem(title) { Submenu = menu };
    }

    static NSMenuItem Item(string title, string action, string key = "", NSEventModifierMask? modifiers = null)
    {
        var item = new NSMenuItem(title, new Selector(action), key);
        if (modifiers is { } mask) item.KeyEquivalentModifierMask = mask;
        return item;
    }
}
