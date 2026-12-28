using System.ComponentModel;
using AppKit;
using Bibliotaph.Core;
using Bibliotaph.Mac.Binding;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Presentation.ViewModels;
using Bibliotaph.Processing;
using Foundation;

namespace Bibliotaph.Mac.Views;

/// <summary>
/// A binder at the table: its pages in order down the side, by section, and the reader beside them showing the one
/// chosen, with the previous and next item a click away. The binder's reader is the shared one, kept to the item.
/// A sound in the list has a button of its own, so playing it leaves the page being read where it is, and a section
/// that holds music or ambience plays it all as a scene.
/// </summary>
public sealed class BinderController(SessionReaderViewModel binder) : NSViewController
{
    readonly Bindings _bindings = new();
    Bindings _rowBindings = new();

    internal SessionReaderViewModel Binder => binder;
    NSTableView _table = null!;
    List<object> _rows = [];
    bool _selecting;

    public override void LoadView()
    {
        var title = NSTextField.CreateLabel("");
        title.Font = NSFont.SystemFontOfSize(15, NSFontWeight.Semibold)!;
        title.LineBreakMode = NSLineBreakMode.TruncatingTail;
        var eyebrow = NSTextField.CreateLabel("");
        eyebrow.Font = NSFont.SystemFontOfSize(10, NSFontWeight.Semibold)!;
        eyebrow.TextColor = NSColor.SecondaryLabel;
        var counter = NSTextField.CreateLabel("");
        counter.TextColor = NSColor.SecondaryLabel;
        var previous = NSButton.CreateButton(NSImage.GetSystemSymbol("chevron.up", "Previous item")!, () => { });
        var next = NSButton.CreateButton(NSImage.GetSystemSymbol("chevron.down", "Next item")!, () => { });
        _bindings.Command(previous, binder.PreviousItemCommand);
        _bindings.Command(next, binder.NextItemCommand);
        var edit = NSButton.CreateButton("Edit Binder", () => { });
        edit.ControlSize = NSControlSize.Small;
        _bindings.Command(edit, binder.EditCommand);
        var more = NSButton.CreateButton(NSImage.GetSystemSymbol("ellipsis.circle", "More")!, () => { });
        more.Bordered = false;
        more.ToolTip = "More";
        more.Activated += (_, _) => MoreMenu().PopUpMenu(null, new CoreGraphics.CGPoint(0, more.Bounds.Height + 4), more);
        // At Hand: a page from another binder kept at hand, in a window of its own. There only while some binder is.
        var atHand = NSButton.CreateButton(NSImage.GetSystemSymbol("books.vertical", "At Hand")!, () => { });
        atHand.Bordered = false;
        atHand.ToolTip = "At Hand: open a page from a binder kept at hand, in a window of its own";
        atHand.Activated += (_, _) => ShowAtHandAsync(atHand).FireAndForget();
        var steps = NSStackView.FromViews([counter, new NSView(), edit, atHand, more, previous, next]);
        // Back to the item, once the pages have moved off it, as Windows has it.
        var backToItem = NSButton.CreateButton("Back to the Item", () => { });
        backToItem.ControlSize = NSControlSize.Small;
        backToItem.Image = NSImage.GetSystemSymbol("arrow.uturn.backward", null)!;
        backToItem.ImagePosition = NSCellImagePosition.ImageLeading;
        _bindings.Command(backToItem, binder.BackToItemCommand);
        // How the sound in hand plays, over the notes on the item, each there only while it has something to show.
        var under = NSStackView.FromViews([SoundPanel(), ItemNotes()]);
        under.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
        under.Alignment = NSLayoutAttribute.Leading;
        under.Spacing = 8;

        _table = new NSTableView { Style = NSTableViewStyle.SourceList, HeaderView = null!, UsesAutomaticRowHeights = true };
        _table.AddColumn(new NSTableColumn("item"));
        var source = new Source(this);
        _table.DataSource = source;
        _table.Delegate = source;
        var list = new NSScrollView { DocumentView = _table, HasVerticalScroller = true, DrawsBackground = false };

        var side = new NSView();
        foreach (var view in new NSView[] { eyebrow, title, steps, backToItem, list, under })
        {
            view.TranslatesAutoresizingMaskIntoConstraints = false;
            side.AddSubview(view);
        }
        NSLayoutConstraint.ActivateConstraints(
        [
            eyebrow.TopAnchor.ConstraintEqualTo(side.SafeAreaLayoutGuide.TopAnchor, 12),
            eyebrow.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor, 14),
            title.TopAnchor.ConstraintEqualTo(eyebrow.BottomAnchor, 2),
            title.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor, 14),
            title.TrailingAnchor.ConstraintLessThanOrEqualTo(side.TrailingAnchor, -10),
            steps.TopAnchor.ConstraintEqualTo(title.BottomAnchor, 6),
            steps.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor, 14),
            steps.TrailingAnchor.ConstraintEqualTo(side.TrailingAnchor, -10),
            backToItem.TopAnchor.ConstraintEqualTo(steps.BottomAnchor, 4),
            backToItem.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor, 14),
            list.TopAnchor.ConstraintEqualTo(backToItem.BottomAnchor, 4),
            list.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor),
            list.TrailingAnchor.ConstraintEqualTo(side.TrailingAnchor),
            under.TopAnchor.ConstraintEqualTo(list.BottomAnchor, 6),
            under.LeadingAnchor.ConstraintEqualTo(side.LeadingAnchor, 14),
            under.TrailingAnchor.ConstraintEqualTo(side.TrailingAnchor, -10),
            under.BottomAnchor.ConstraintEqualTo(side.BottomAnchor, -10),
            side.WidthAnchor.ConstraintEqualTo(260),
        ]);

        var reader = new ReaderController(binder.Viewer, null, titleInBar: true);
        AddChildViewController(reader);
        var split = new NSSplitView { IsVertical = true, DividerStyle = NSSplitViewDividerStyle.Thin };
        split.AddArrangedSubview(side);
        split.AddArrangedSubview(reader.View);
        View = split;

        _bindings.Properties(binder, [nameof(SessionReaderViewModel.Pack), nameof(SessionReaderViewModel.Current), nameof(SessionReaderViewModel.IsOutsideItem)], () =>
        {
            backToItem.Hidden = !binder.IsOutsideItem;
            title.StringValue = binder.Title;
            eyebrow.StringValue = binder.Eyebrow;
            counter.StringValue = binder.Counter;
            SelectCurrent();
        });
        _bindings.Property(binder, nameof(SessionReaderViewModel.HasAtHand), () => atHand.Hidden = !binder.HasAtHand);
        _bindings.Collection(binder.Rows, _ => Reload());
        Reload();
    }

    /// <summary>
    /// At Hand's menu, under its button: the other binders kept at hand, grouped as Windows groups them, each with its
    /// pages. A page that can't be opened is dimmed, with why as its tooltip.
    /// </summary>
    async Task ShowAtHandAsync(NSButton under)
    {
        var groups = await binder.AtHandAsync();
        var menu = new NSMenu { AutoEnablesItems = false };
        foreach (var group in groups)
        {
            if (groups.Count > 1) menu.AddItem(NSMenuItem.CreateSectionHeader(group.Heading));
            foreach (var kept in group.Binders)
            {
                menu.AddItem(new NSMenuItem(kept.Pack.Title) { Enabled = false });
                foreach (var page in kept.Pages)
                {
                    var opens = page.CanOpen || page.OpensOnline;
                    var picked = new AtHandPage(kept.Pack.Title, page);
                    menu.AddItem(new NSMenuItem(page.Heading, (_, _) => binder.OpenAtHandCommand.Execute(picked))
                    {
                        IndentationLevel = 1,
                        Enabled = opens,
                        ToolTip = (opens ? page.Where : page.Reason) ?? "",
                    });
                }
                if (kept.Pages.Count == 0) menu.AddItem(new NSMenuItem(AtHandGroups.NothingInIt) { IndentationLevel = 1, Enabled = false });
            }
        }
        if (menu.Count == 0) menu.AddItem(new NSMenuItem(AtHandGroups.NoneAtHand) { Enabled = false });
        menu.PopUpMenu(null, new CoreGraphics.CGPoint(0, under.Bounds.Height + 4), under);
    }

    void Reload()
    {
        _rowBindings.Dispose();
        _rowBindings = new Bindings();
        _rows = [.. binder.Rows];
        _table.ReloadData();
        SelectCurrent();
        // A row is drawn once, so one whose sound starts, stops or changes its role is drawn again.
        foreach (var row in _rows)
        {
            if (row is SessionItemRow { IsSound: true } item) Watch(item, [nameof(SessionItemRow.IsSounding), nameof(SessionItemRow.Sound)]);
            else if (row is SessionSectionRow section) Watch(section, [nameof(SessionSectionRow.HasSound)]);
        }
    }

    void Watch(INotifyPropertyChanged row, string[] properties)
    {
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is { } name && properties.Contains(name)) Bindings.OnMain(() => Redraw(row));
        }
        row.PropertyChanged += Changed;
        _rowBindings.Add(() => row.PropertyChanged -= Changed);
    }

    void Redraw(object row)
    {
        var index = _rows.IndexOf(row);
        if (index < 0) return;
        _table.ReloadData(NSIndexSet.FromIndex(index), NSIndexSet.FromIndex(0));
        _table.NoteHeightOfRowsWithIndexesChanged(NSIndexSet.FromIndex(index));
    }

    /// <summary>
    /// How the sound in hand plays in this binder, and how loud: Play As for a track, whose role can be chosen, and
    /// Volume for any sound. Saved as they change.
    /// </summary>
    NSStackView SoundPanel()
    {
        var playAs = NSSegmentedControl.FromLabels(["Music", "Ambience", "One-Shot"], NSSegmentSwitchTracking.SelectOne, () => { });
        playAs.ControlSize = NSControlSize.Small;
        playAs.SetToolTip("Plays in the player, with the binder's other music after it", 0);
        playAs.SetToolTip("Loops under the music until you fade it out", 1);
        playAs.SetToolTip("Plays once over everything else", 2);
        playAs.Activated += (_, _) =>
        {
            if (binder.CurrentSound is not { } sound) return;
            if (playAs.SelectedSegment == 1) sound.PlaysAsAmbience = true;
            else if (playAs.SelectedSegment == 2) sound.PlaysOnce = true;
            else sound.PlaysAsMusic = true;
        };
        var playAsRow = NSStackView.FromViews([Caption("Play As"), playAs]);
        playAsRow.Spacing = 8;
        var volume = NSSlider.FromValue(100, 0, 100, () => { });
        volume.ControlSize = NSControlSize.Small;
        volume.ToolTip = "How loud it plays in this binder";
        volume.WidthAnchor.ConstraintEqualTo(150).Active = true;
        volume.Activated += (_, _) =>
        {
            if (binder.CurrentSound is { } sound) sound.SoundVolume = volume.DoubleValue;
        };
        var volumeRow = NSStackView.FromViews([Caption("Volume"), volume]);
        volumeRow.Spacing = 8;
        var panel = NSStackView.FromViews([playAsRow, volumeRow]);
        panel.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
        panel.Alignment = NSLayoutAttribute.Leading;
        panel.Spacing = 6;
        _bindings.Property(binder, nameof(SessionReaderViewModel.CurrentSound), () =>
        {
            var sound = binder.CurrentSound;
            panel.Hidden = sound is null;
            if (sound is null) return;
            playAsRow.Hidden = !sound.CanChooseSound;
            playAs.SelectedSegment = sound.Sound switch { SoundRole.Ambience => 1, SoundRole.OneShot => 2, _ => 0 };
            volume.DoubleValue = sound.SoundVolume;
        });
        return panel;

        static NSTextField Caption(string text)
        {
            var label = NSTextField.CreateLabel(text);
            label.Font = NSFont.SystemFontOfSize(11)!;
            label.TextColor = NSColor.SecondaryLabel;
            return label;
        }
    }

    void SelectCurrent()
    {
        var index = binder.Current is { } current ? _rows.IndexOf(current) : -1;
        _selecting = true;
        if (index >= 0) _table.SelectRow(index, false);
        else _table.DeselectAll(this);
        _selecting = false;
    }

    /// <summary>The notes on the item in hand's pages, under the list while notes are shown.</summary>
    NSStackView ItemNotes()
    {
        var heading = NSTextField.CreateLabel("Notes on this item");
        heading.Font = NSFont.SystemFontOfSize(11, NSFontWeight.Semibold)!;
        heading.TextColor = NSColor.SecondaryLabel;
        var column = NSStackView.FromViews([heading]);
        column.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
        column.Alignment = NSLayoutAttribute.Leading;
        column.Spacing = 4;
        void Show()
        {
            foreach (var view in column.ArrangedSubviews.Skip(1)) view.RemoveFromSuperview();
            foreach (var note in binder.ItemNotes.Take(6))
            {
                var line = NSTextField.CreateWrappingLabel($"{note.Pages} · {note.Text}");
                line.Font = NSFont.SystemFontOfSize(11)!;
                line.MaximumNumberOfLines = 3;
                column.AddArrangedSubview(line);
                line.WidthAnchor.ConstraintLessThanOrEqualTo(column.WidthAnchor).Active = true;
            }
            column.Hidden = !binder.HasItemNotes || !binder.ShowNotes;
        }
        _bindings.Collection(binder.ItemNotes, _ => Show());
        _bindings.Properties(binder, [nameof(SessionReaderViewModel.HasItemNotes), nameof(SessionReaderViewModel.ShowNotes)], Show);
        return column;
    }

    /// <summary>What's done less often at the table: rename the item, add the page in view, pin the binder, notes, its window.</summary>
    NSMenu MoreMenu()
    {
        var menu = new NSMenu();
        void Item(string title, System.Windows.Input.ICommand command, object? parameter = null)
        {
            if (command.CanExecute(parameter)) menu.AddItem(new NSMenuItem(title, (_, _) => command.Execute(parameter)));
        }
        if (binder.Current is { } current) menu.AddItem(new NSMenuItem("Rename the Item…", (_, _) => Rename(current)));
        Item("Add This Page After It", binder.AddPageCommand);
        Item(binder.ShowNotes ? "Hide Notes" : "Show Notes", binder.ToggleNotesCommand);
        Item(binder.PinLabel, binder.TogglePinCommand);
        Item("Open in a Window of Its Own", binder.PopOutCommand);
        Item("Return to the Main Window", binder.ReturnToMainWindowCommand);
        return menu;
    }

    /// <summary>The item's name to type over; a blank one shows the book's title again.</summary>
    void Rename(SessionItemRow row)
    {
        var alert = new NSAlert { MessageText = "Rename the item", InformativeText = "A blank name shows the book's title again." };
        var field = new NSTextField(new CoreGraphics.CGRect(0, 0, 280, 24)) { StringValue = row.Label };
        alert.AccessoryView = field;
        alert.AddButton("Rename").KeyEquivalent = "\r";
        alert.AddButton("Cancel").KeyEquivalent = "\u001b";
        alert.Window.InitialFirstResponder = field;
        if (View.Window is not { } host) return;
        alert.BeginSheet(host, response =>
        {
            if ((long)response == (long)NSAlertButtonReturn.First)
            {
                binder.RenameItemCommand.Execute(row);
                row.Draft = field.StringValue;
                SessionReaderViewModel.CommitRename(row);
            }
            alert.Dispose();
        });
    }

    // The Go menu's ⌥⌘→ and ⌥⌘←, as Ctrl+Right and Ctrl+Left step through a binder on Windows.
    [Foundation.Export("binderNextItem:")]
    void NextItem(Foundation.NSObject sender)
    {
        if (binder.NextItemCommand.CanExecute(null)) binder.NextItemCommand.Execute(null);
    }

    [Foundation.Export("binderPreviousItem:")]
    void PreviousItem(Foundation.NSObject sender)
    {
        if (binder.PreviousItemCommand.CanExecute(null)) binder.PreviousItemCommand.Execute(null);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bindings.Dispose();
            _rowBindings.Dispose();
        }
        base.Dispose(disposing);
    }

    sealed class Source(BinderController owner) : NSTableViewDelegate, INSTableViewDataSource
    {
        [Export("numberOfRowsInTableView:")]
        public nint GetRowCount(NSTableView tableView) => owner._rows.Count;

        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn tableColumn, nint row)
        {
            if (owner._rows[(int)row] is SessionSectionRow section)
            {
                var name = Text(section.Name, NSFont.SystemFontOfSize(11, NSFontWeight.Semibold)!, NSColor.SecondaryLabel);
                if (!section.HasSound) return name;
                // Play this section's sound: its music and ambience take over from what's playing.
                var playSection = NowPlayingItem.Symbol("play.circle", "Play This Section's Sound");
                playSection.Activated += (_, _) => owner.Binder.PlaySectionCommand.Execute(section);
                return Beside(name, playSection);
            }
            if (owner._rows[(int)row] is not SessionItemRow item) return new NSView();
            var heading = Text($"{item.Number}  {item.Heading}", NSFont.SystemFontOfSize(12, NSFontWeight.Medium)!, item.IsDimmed ? NSColor.TertiaryLabel : NSColor.Label);
            var where = Text(item.Reason ?? item.Where, NSFont.SystemFontOfSize(11)!, item.HasReason ? NSColor.SystemOrange : NSColor.SecondaryLabel);
            var stack = NSStackView.FromViews([heading, where]);
            stack.Orientation = NSUserInterfaceLayoutOrientation.Vertical;
            stack.Alignment = NSLayoutAttribute.Leading;
            stack.Spacing = 1;
            stack.EdgeInsets = new NSEdgeInsets(4, 4, 4, 4);
            if (item.Sound is not { } role) return stack;
            // A sound: how it plays, and its own button, which is how it stops while it sounds.
            stack.AddArrangedSubview(Text(item.IsSounding ? $"{item.SoundName} · playing" : item.SoundName, NSFont.SystemFontOfSize(11)!,
                item.IsSounding ? NSColor.ControlAccent : NSColor.SecondaryLabel));
            var symbol = !item.IsSounding ? "play.fill" : role == SoundRole.Music ? "pause.fill" : "xmark";
            var play = NowPlayingItem.Symbol(symbol, item.SoundAction);
            play.Enabled = item.CanOpen;
            play.Activated += (_, _) => owner.Binder.PlaySoundCommand.Execute(item);
            return Beside(stack, play);
        }

        /// <summary>A row's text with its button at the trailing edge, the text giving way first.</summary>
        static NSStackView Beside(NSView text, NSButton button)
        {
            text.SetContentHuggingPriorityForOrientation(1, NSLayoutConstraintOrientation.Horizontal);
            text.SetContentCompressionResistancePriority(250, NSLayoutConstraintOrientation.Horizontal);
            button.SetContentHuggingPriorityForOrientation(750, NSLayoutConstraintOrientation.Horizontal);
            var row = NSStackView.FromViews([text, button]);
            row.Orientation = NSUserInterfaceLayoutOrientation.Horizontal;
            row.Alignment = NSLayoutAttribute.CenterY;
            row.Spacing = 4;
            row.EdgeInsets = new NSEdgeInsets(0, 0, 0, 6);
            return row;
        }

        public override bool IsGroupRow(NSTableView tableView, nint row) => owner._rows[(int)row] is SessionSectionRow;

        public override bool ShouldSelectRow(NSTableView tableView, nint row) => owner._rows[(int)row] is SessionItemRow { CanOpen: true } or SessionItemRow { OpensOnline: true };

        public override void SelectionDidChange(NSNotification notification)
        {
            var row = (int)owner._table.SelectedRow;
            if (owner._selecting || row < 0 || row >= owner._rows.Count || owner._rows[row] is not SessionItemRow item) return;
            if (owner.Binder.OpenItemCommand.CanExecute(item)) owner.Binder.OpenItemCommand.Execute(item);
        }

        static NSTextField Text(string text, NSFont font, NSColor color)
        {
            var label = NSTextField.CreateWrappingLabel(text);
            label.Font = font;
            label.TextColor = color;
            label.MaximumNumberOfLines = 2;
            return label;
        }
    }
}
