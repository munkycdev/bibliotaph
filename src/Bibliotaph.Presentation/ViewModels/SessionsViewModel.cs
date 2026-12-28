using System.Collections.ObjectModel;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Catalog;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Bibliotaph.Presentation.ViewModels;

/// <summary>
/// Sessions: every session pack as a card, in groups, each by title: the upcoming ones, then those kept at hand during
/// games, then those without a date, then Earlier ones (date passed), folded. A card opens the pack's page; New session
/// makes one and opens it. A card's right-click menu opens, edits, duplicates or deletes its binder.
/// </summary>
public sealed partial class SessionsViewModel(SessionActions actions, SessionPages sessionPages, LibraryPages pages, ILogger<SessionsViewModel> log)
    : PageViewModel
{
    public override Route Route => Route.Sessions;
    public override string Title => "Binders";

    public SessionActions Actions { get; } = actions;

    public ObservableCollection<SessionCardViewModel> Upcoming { get; } = [];

    /// <summary>Binders of rules and references, which never list as upcoming.</summary>
    public ObservableCollection<SessionCardViewModel> AtHand { get; } = [];

    public ObservableCollection<SessionCardViewModel> Undated { get; } = [];

    public ObservableCollection<SessionCardViewModel> Earlier { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpcoming), nameof(HasAtHand), nameof(HasUndated), nameof(HasEarlier), nameof(EarlierLabel), nameof(ShowEmpty))]
    public partial int Version { get; private set; }

    public bool HasUpcoming => Upcoming.Count > 0;

    public bool HasAtHand => AtHand.Count > 0;

    public bool HasUndated => Undated.Count > 0;

    public bool HasEarlier => Earlier.Count > 0;

    public bool HasSessions => HasUpcoming || HasAtHand || HasUndated || HasEarlier;

    public bool ShowEmpty => IsLoaded && !HasSessions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    public partial bool IsLoaded { get; private set; }

    /// <summary>Earlier sessions show when asked for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EarlierLabel))]
    public partial bool ShowEarlier { get; set; }

    public string EarlierLabel => BinderText.EarlierLabel(ShowEarlier, Earlier.Count);

    int _version;

    public override async Task LoadAsync()
    {
        Unsubscribe();
        await Actions.Directory.LoadAsync();
        await RefreshAsync();
        Actions.Created += OnCreated;
        Actions.Directory.Changed += OnChanged;
    }

    public override void Unload()
    {
        Unsubscribe();
        Actions.Close();
    }

    void Unsubscribe()
    {
        Actions.Created -= OnCreated;
        Actions.Directory.Changed -= OnChanged;
    }

    async void OnChanged(object? sender, EventArgs e) => await RefreshAsync();

    void OnCreated(object? sender, SessionPackInfo created) => sessionPages.Open(created.Id);

    public async Task RefreshAsync()
    {
        var version = ++_version;
        try
        {
            var today = Actions.Directory.Today;
            var all = Actions.Directory.All;
            var cards = (await Actions.Directory.CardsAsync(all)).ToDictionary(c => c.Id);
            if (version != _version) return;
            var groups = BinderGroups.Of(all, today);
            Fill(Upcoming, groups.Upcoming, cards);
            Fill(AtHand, groups.AtHand, cards);
            Fill(Undated, groups.Undated, cards);
            Fill(Earlier, groups.Earlier, cards);
            IsLoaded = true;
            Version++;
            OnPropertyChanged(nameof(HasSessions));
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Refreshing Sessions failed");
        }
    }

    static void Fill(ObservableCollection<SessionCardViewModel> row, IEnumerable<SessionPackInfo> packs, Dictionary<long, SessionCardViewModel> cards)
    {
        row.Clear();
        foreach (var pack in packs) row.Add(cards[pack.Id]);
    }

    /// <summary>After a pack was deleted from its page: the note saying so, with Undo.</summary>
    public void ShowDeleted(SessionPackSnapshot deleted) => Actions.ShowDeleted(deleted);

    [RelayCommand]
    void NewSession() => Actions.Create();

    [RelayCommand]
    void OpenSession(SessionCardViewModel card) => sessionPages.Open(card.Id);

    /// <summary>A card's Edit binder: its list page, to arrange its items and write its notes.</summary>
    [RelayCommand]
    void EditSession(SessionCardViewModel card) => sessionPages.Edit(card.Id);

    /// <summary>A card's Duplicate: the copy, without a date, joins the page rather than opening, as more may follow.</summary>
    [RelayCommand]
    async Task DuplicateSession(SessionCardViewModel card) => await Actions.DuplicateAsync(card.Pack);

    /// <summary>A card's Delete binder… or the Delete key on it: once the user says yes, the note here says so, with Undo.</summary>
    [RelayCommand]
    async Task DeleteSession(SessionCardViewModel card)
    {
        if (await Actions.ConfirmDeleteAsync(card.Pack) is { } deleted) Actions.ShowDeleted(deleted);
    }

    [RelayCommand]
    void ToggleEarlier() => ShowEarlier = !ShowEarlier;

    [RelayCommand]
    void Escape() => Actions.Dialog?.CancelCommand.Execute(null);

    [RelayCommand]
    void BrowseLibrary() => pages.Open(null);
}
