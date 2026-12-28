using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Bibliotaph.App.Controls;
using Bibliotaph.Presentation.ViewModels;

namespace Bibliotaph.App.Views;

public partial class LibraryView
{
    IInputElement? _focusBeforeDrawer;
    IInputElement? _focusBeforeDialog;
    LibraryViewModel? _model;

    public LibraryView()
    {
        InitializeComponent();
        // Hooked here, not in XAML: the bulk editor is a control from this assembly, and XAML events on those are wired
        // in a second compile pass the code-style analyzers don't see, so they report the handler as unused.
        BulkDialog.IsVisibleChanged += BulkDialog_IsVisibleChanged;
        ElsewhereDialog.IsVisibleChanged += ElsewhereDialog_IsVisibleChanged;
        SameBookDialog.IsVisibleChanged += SameBookDialog_IsVisibleChanged;
        PackDialog.IsVisibleChanged += PackDialog_IsVisibleChanged;
        HookOrganize();
        SizeChanged += (_, _) => FitPageHead();
        PageFoot.SizeChanged += (_, _) => FitPageHead();
        DataContextChanged += (_, _) => Attach(DataContext as LibraryViewModel);
        Unloaded += (_, _) =>
        {
            // Leaving for another page (opening a book): remember where the list was, for Back.
            if (_model is not null && VisibleList() is { } scroll) _model.SavedScrollOffset = scroll.VerticalOffset;
            Attach(null);
        };
        Loaded += (_, _) => Attach(DataContext as LibraryViewModel);
        AddBookCommand(BookCommands.Open, m => m.OpenBookCommand);
        AddBookCommand(BookCommands.OpenInNewWindow, m => m.OpenBookInNewWindowCommand);
        AddBookCommand(BookCommands.OpenOnline, m => m.OpenOnlineCommand);
        AddBookCommand(BookCommands.Details, m => m.OpenDetailsCommand);
        AddBookCommand(BookCommands.Ask, m => m.AskBookCommand);
        AddBookCommand(BookCommands.LoopAsAmbience, m => m.LoopAsAmbienceCommand);
        AddBookCommand(BookCommands.PlayOnce, m => m.PlayOnceCommand);
        AddBookCommand(BookCommands.ToggleFavorite, m => m.ToggleFavoriteCommand);
        AddBookCommand(BookCommands.TogglePin, m => m.TogglePinBookCommand);
        AddBookCommand(BookCommands.OpenElsewhere, m => m.OpenElsewhereCommand);
        AddBookCommand(BookCommands.ForgetText, m => m.ForgetTextCommand);
        AddBookCommand(BookCommands.ReadTextAgain, m => m.ReadTextAgainCommand);
        AddBookCommand(BookCommands.CatalogedWrong, m => m.CatalogedWrongCommand);
        AddBookCommand(BookCommands.RemoveFromLibrary, m => m.RemoveFromLibraryCommand);
        CommandBindings.Add(new CommandBinding(BookCommands.AddToCollection,
            (_, e) =>
            {
                if (DataContext is LibraryViewModel model && e.Parameter is CollectionRequest request) model.AddToCollection(request);
            },
            (_, e) => e.CanExecute = DataContext is LibraryViewModel && e.Parameter is CollectionRequest));
        CommandBindings.Add(new CommandBinding(BookCommands.AddToSession,
            (_, e) =>
            {
                if (DataContext is LibraryViewModel model && e.Parameter is SessionRequest request) model.AddToSession(request);
            },
            (_, e) => e.CanExecute = DataContext is LibraryViewModel && e.Parameter is SessionRequest));
    }

    /// <summary>
    /// How tall the page's head (title, toolbar, filters, notices) may grow before it scrolls: all it needs on a tall
    /// window, and on a short one (at 200% scaling, say) never so much that it pushes the books, or the dialogs laid
    /// over the whole page, past the bottom. The books keep <see cref="BooksRoom"/>, or half the room when there's less.
    /// </summary>
    void FitPageHead()
    {
        var room = Math.Max(0, ActualHeight - PageFoot.ActualHeight - PageFoot.Margin.Top - PageFoot.Margin.Bottom);
        PageHead.MaxHeight = Math.Max(room / 2, room - BooksRoom);
    }

    /// <summary>About one row of covers.</summary>
    const double BooksRoom = 320;

    /// <summary>A card menu's command, run with the card's book on the Library's own command.</summary>
    void AddBookCommand(RoutedUICommand command, Func<LibraryViewModel, ICommand> target) =>
        CommandBindings.Add(new CommandBinding(command,
            (_, e) =>
            {
                if (DataContext is LibraryViewModel model && e.Parameter is LibraryItemViewModel item) target(model).Execute(item);
            },
            (_, e) => e.CanExecute = DataContext is LibraryViewModel model && e.Parameter is LibraryItemViewModel item && target(model).CanExecute(item)));

    void Attach(LibraryViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        _model?.RestoreScroll -= OnRestoreScroll;
        _model?.PropertyChanged -= OnModelChanged;
        _model = model;
        model?.RestoreScroll += OnRestoreScroll;
        model?.PropertyChanged += OnModelChanged;
        if (model is not null) ShowGroups();
    }

    void OnRestoreScroll(object? sender, EventArgs e) =>
        // After the refreshed list has been laid out, so the offset exists again.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_model?.SavedScrollOffset is not { } offset) return;
            _model.SavedScrollOffset = null;
            VisibleList()?.ScrollToVerticalOffset(offset);
        });

    ScrollViewer? VisibleList()
    {
        // Visibility, not IsVisible: when the view unloads, nothing in it is visible any more.
        var list = new[] { CoverGrid, DetailList, PageHits }.FirstOrDefault(l => l.Visibility == Visibility.Visible);
        return list is null ? null : FindScrollViewer(list);
    }

    static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll) return scroll;
            if (FindScrollViewer(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>
    /// A button with a menu (the arrow beside Reprocess, Add to collection) opens it below itself, by click or by
    /// keyboard, as a split button's does.
    /// </summary>
    void DropDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// A click outside the inspector closes it, on the button's release: closing on the press would leave the release
    /// to the card under it, which opens that card's details at once. Only a press outside counts, so selecting a
    /// note's text and letting go outside leaves it open.
    /// </summary>
    void DrawerShade_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = ((UIElement)sender).CaptureMouse();
    }

    void DrawerShade_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var shade = (UIElement)sender;
        if (!shade.IsMouseCaptured) return;
        shade.ReleaseMouseCapture();
        e.Handled = true;
        // Pressed outside but let go over the inspector, or off the page: it stays.
        if (shade.InputHitTest(e.GetPosition(shade)) is null || Drawer.InputHitTest(e.GetPosition(Drawer)) is not null) return;
        _model?.CloseDetailsCommand.Execute(null);
    }

    /// <summary>Dragging the details' left edge: leftwards widens them, up to most of the page.</summary>
    void DrawerEdge_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Drawer.DataContext is not InspectorViewModel { Pane: { } pane }) return;
        var widest = Math.Max(DetailsPaneViewModel.NarrowestWidth, Math.Min(DetailsPaneViewModel.WidestWidth, ActualWidth - 160));
        pane.Width = Math.Clamp(pane.Width - e.HorizontalChange, DetailsPaneViewModel.NarrowestWidth, widest);
    }

    void DrawerEdge_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (Drawer.DataContext is InspectorViewModel { Pane: { } pane }) _ = pane.SaveWidthAsync();
    }

    /// <summary>Keyboard focus goes into the inspector when it opens and back to where it was when it closes.</summary>
    void Drawer_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (Drawer.IsVisible)
        {
            _focusBeforeDrawer = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => CloseDrawer.Focus());
        }
        else if (_focusBeforeDrawer is UIElement { IsVisible: true } previous)
        {
            previous.Focus();
            _focusBeforeDrawer = null;
        }
    }

    /// <summary>The same for the bulk editor: focus goes into it as it opens, and back to Edit metadata (or wherever it was) after.</summary>
    void BulkDialog_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (BulkDialog.IsVisible)
        {
            _focusBeforeDialog = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => BulkDialog.FocusFirst());
        }
        else if (_focusBeforeDialog is UIElement { IsVisible: true } previous)
        {
            previous.Focus();
            _focusBeforeDialog = null;
        }
    }

    /// <summary>And for Add a book I own elsewhere: focus on its title as it opens, and back to the button after.</summary>
    void ElsewhereDialog_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ElsewhereDialog.IsVisible)
        {
            _focusBeforeDialog = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ElsewhereDialog.FocusFirst());
        }
        else if (_focusBeforeDialog is UIElement { IsVisible: true } previous)
        {
            previous.Focus();
            _focusBeforeDialog = null;
        }
    }

    /// <summary>And for Same book: focus on Join as one book as it opens, and back to the selection bar after.</summary>
    void SameBookDialog_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (SameBookDialog.IsVisible)
        {
            _focusBeforeDialog = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => SameBookDialog.FocusFirst());
        }
        else if (_focusBeforeDialog is UIElement { IsVisible: true } previous)
        {
            previous.Focus();
            _focusBeforeDialog = null;
        }
    }

    /// <summary>And for Pack together: focus in the name as it opens, and back to the selection bar after.</summary>
    void PackDialog_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (PackDialog.IsVisible)
        {
            _focusBeforeDialog = Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => PackDialog.FocusFirst());
        }
        else if (_focusBeforeDialog is UIElement { IsVisible: true } previous)
        {
            previous.Focus();
            _focusBeforeDialog = null;
        }
    }

    /// <summary>The Saved searches list takes the keyboard on its first search as it opens.</summary>
    void SavedSearchesPopup_Opened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FindButton(SavedSearchList, "OpenSavedSearch")?.Focus());

    /// <summary>Esc closes the list and gives the keyboard back to its button.</summary>
    void SavedSearchesPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        SavedSearchesPopup.IsOpen = false;
        SavedSearches.Focus();
        e.Handled = true;
    }

    static Button? FindButton(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button { Name: var found } button && found == name) return button;
            if (FindButton(child, name) is { } deeper) return deeper;
        }
        return null;
    }
}
