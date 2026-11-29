using System.Collections.ObjectModel;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Catalog;
using Bibliotaph.Core;
using Bibliotaph.Index;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Bibliotaph.Presentation.ViewModels;

/// <summary>
/// A section of Settings: its entry in the section list, and what fills the page while it is chosen. Settings calls
/// <see cref="LoadAsync"/> and <see cref="Unload"/> as the shell calls a page's, so a section listens for updates
/// only while it shows.
/// </summary>
public abstract partial class SettingsSectionViewModel : ObservableObject
{
    public abstract SettingsSection Section { get; }

    /// <summary>The section's name in the list.</summary>
    public abstract string Label { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Called each time the section is shown: when it is chosen, and when Settings shows with it chosen.</summary>
    public virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Called when another section is chosen or Settings is left.</summary>
    public virtual void Unload()
    {
    }
}

/// <summary>
/// Settings > Processing: indexing step by step with the time left, what each part is on now, pause and resume for
/// each lane, and why online-only files wait. The progress itself is <see cref="LibraryActivity"/>'s, which the
/// sidebar's status line also shows. Also whether files indexing downloaded go back to online-only, and where books
/// are looked up by their ISBN.
/// </summary>
public sealed partial class ProcessingSectionViewModel(SourceRootStore roots, LibraryActivity activity, SettingsLinks links, OnlineOnlyReturns returns,
    BookLookups lookups, RunAgainService runAgain, IUserPrompts prompts, ILogger<ProcessingSectionViewModel> log) : SettingsSectionViewModel
{
    bool _loading;

    public override SettingsSection Section => SettingsSection.Processing;
    public override string Label => "Processing";

    public LibraryActivity Activity { get; } = activity;

    /// <summary>With no folders there is nothing to process, and the section says where to add one.</summary>
    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    /// <summary>"Return files to online-only after indexing": on unless the user turned it off.</summary>
    [ObservableProperty]
    public partial bool ReturnOnlineOnly { get; set; } = true;

    /// <summary>Where books are looked up: through the web library while this PC is connected, so it names its catalogues.</summary>
    [ObservableProperty]
    public partial string LookUpExplanation { get; set; } = Explain("Open Library");

    static readonly string[] SearchedByName = ["RPGGeek", "AdventureLookup"];

    /// <summary>What else goes to the catalogues searched by name, as the web app says it.</summary>
    static string ByName(string catalogues)
    {
        var named = SearchedByName.Where(c => catalogues.Split(" or ").Contains(c)).ToList();
        if (named.Count == 0) return "and nothing else,";
        var titleOnly = named.Contains("AdventureLookup") ? " (and for AdventureLookup, the title of a book that prints no ISBN)" : "";
        return $"and a book's title for {string.Join(" and ", named)}, searched by name{titleOnly},";
    }

    static string Explain(string catalogues) =>
        $"Asks {catalogues} about the ISBNs your books print, {ByName(catalogues)} to fill in their title, authors, publisher and year, " +
        "each from the first of them that gives it. A record is used only when its title is printed in the book, and the AI's guesses give way to it." +
        (catalogues.Contains("RPGGeek", StringComparison.Ordinal) ? " RPGGeek's data is powered by BGG, boardgamegeek.com." : "");

    public override async Task LoadAsync()
    {
        _loading = true;
        try
        {
            ReturnOnlineOnly = await returns.IsOnAsync();
            LookUpExplanation = Explain(lookups.Catalogue.Name);
        }
        finally
        {
            _loading = false;
        }
        HasFolders = (await roots.ListAsync()).Count > 0;
    }

    async partial void OnReturnOnlineOnlyChanged(bool value)
    {
        if (_loading) return;
        try
        {
            await returns.SetOnAsync(value);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Saving whether files go back to online-only failed");
        }
    }

    /// <summary>What the last run-again did, under the bars; empty until one runs.</summary>
    [ObservableProperty]
    public partial string RunAgainNote { get; private set; } = "";

    /// <summary>The button at the end of a row: a step that costs a pass over the library asks first.</summary>
    [RelayCommand]
    async Task RunAgainAsync(PhaseProgress phase)
    {
        if (phase.RunAgain is not { } offer) return;
        var step = offer.Step;
        if (offer is { Question: { } both, Narrower: { } narrower })
        {
            // A message box's buttons can't be named, so the question says which is which.
            if (prompts.Choose($"{both}\n\nYes: {narrower.Confirm}.\nNo: {offer.Confirm}.", $"{offer.Hint}?", PromptKind.Question) is not { } onlyThose) return;
            if (onlyThose) step = narrower.Step;
        }
        else if (offer.Question is { } question && !prompts.Confirm(question, $"{offer.Hint}?", PromptKind.Question, okByDefault: false)) return;
        try
        {
            RunAgainNote = await Task.Run(() => runAgain.RunAsync(step)) ?? "";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Running {Step} again failed", offer.Step);
            RunAgainNote = "That couldn't be run again. Try again in a moment.";
        }
        Activity.Invalidate();
    }

    [RelayCommand]
    void ToggleIndexing() => Activity.SetPaused(Lane.Index, !Activity.IndexPaused);

    [RelayCommand]
    void ToggleOcr() => Activity.SetPaused(Lane.Ocr, !Activity.OcrPaused);

    [RelayCommand]
    void ToggleAi() => Activity.SetPaused(Lane.Classify, !Activity.AiPaused);

    [RelayCommand]
    void OpenLibrary() => links.Open(SettingsSection.Library);

    [RelayCommand]
    void OpenAiReading() => links.OpenAiReading();

    [RelayCommand]
    void OpenFilesNeedingAttention() => links.OpenFilesNeedingAttention();
}

/// <summary>
/// Settings > Preferences: light, dark or as Windows is; whether Bibliotaph opens on Home or the Library; and whether
/// every unconfirmed suggestion waits in Needs review, or only those worth a second look.
/// </summary>
/// <summary>One length the cross-fade can have, as a segment: "Off", "1 s", "3 s".</summary>
public sealed class CrossFadeChoiceViewModel(int seconds, PlayerViewModel player) : ObservableObject
{
    public int Seconds { get; } = seconds;

    public string Label { get; } = seconds == 0 ? "Off" : $"{seconds} s";

    /// <summary>Read aloud, where "3 s" alone says little.</summary>
    public string Name { get; } = seconds == 0 ? "No cross-fade" : seconds == 1 ? "1 second" : $"{seconds} seconds";

    public bool IsChosen
    {
        get => player.CrossFadeSeconds == Seconds;
        set { if (value) player.CrossFadeSeconds = Seconds; }
    }

    public void Refresh() => OnPropertyChanged(nameof(IsChosen));
}

public sealed partial class PreferencesSectionViewModel(IThemeService theme, SettingsStore settings, ReviewService review, TourViewModel tour,
    PlayerViewModel player, ILogger<PreferencesSectionViewModel> log) : SettingsSectionViewModel
{
    bool _loading;
    bool _reviewAll;
    IReadOnlyList<CrossFadeChoiceViewModel>? _crossFades;

    public override SettingsSection Section => SettingsSection.Preferences;
    public override string Label => "Preferences";

    public bool UseSystem
    {
        get => theme.Preference == ThemePreference.System;
        set { if (value) theme.SetPreferenceAsync(ThemePreference.System).FireAndForget(); }
    }

    public bool UseLight
    {
        get => theme.Preference == ThemePreference.Light;
        set { if (value) theme.SetPreferenceAsync(ThemePreference.Light).FireAndForget(); }
    }

    public bool UseDark
    {
        get => theme.Preference == ThemePreference.Dark;
        set { if (value) theme.SetPreferenceAsync(ThemePreference.Dark).FireAndForget(); }
    }

    /// <summary>While a Windows contrast theme is on, the system's colours show whatever is chosen here.</summary>
    public bool IsHighContrast => theme.IsHighContrast;

    /// <summary>Start on: the Library rather than Home when Bibliotaph opens.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartOnHome))]
    public partial bool StartOnLibrary { get; set; }

    public bool StartOnHome
    {
        get => !StartOnLibrary;
        set { if (value) StartOnLibrary = false; }
    }

    /// <summary>How long one sound takes to give way to the next when you change it yourself: Off, then a few lengths.</summary>
    public IReadOnlyList<CrossFadeChoiceViewModel> CrossFades =>
        _crossFades ??= [.. SoundMix.CrossFadeChoices.Select(seconds => new CrossFadeChoiceViewModel(seconds, player))];

    /// <summary>Needs review gets only what sources disagree about, and missing titles (the default).</summary>
    public bool ReviewWhenUnsure
    {
        get => !_reviewAll;
        set { if (value) SetReviewAllAsync(false).FireAndForget(); }
    }

    /// <summary>Needs review gets every suggestion nobody has confirmed.</summary>
    public bool ReviewEverything
    {
        get => _reviewAll;
        set { if (value) SetReviewAllAsync(true).FireAndForget(); }
    }

    /// <summary>"Counting…" while every book's cards are counted again.</summary>
    [ObservableProperty]
    public partial string ReviewNote { get; set; } = "";

    /// <summary>The top bar's toggle changes the theme too, so the choice follows it while the section shows.</summary>
    public override async Task LoadAsync()
    {
        theme.Changed -= OnThemeChanged;
        theme.Changed += OnThemeChanged;
        OnThemeChanged(this, EventArgs.Empty);
        _loading = true;
        try
        {
            StartOnLibrary = await settings.GetAsync(SettingKeys.StartPage) == nameof(Route.Library);
        }
        finally
        {
            _loading = false;
        }
        _reviewAll = await review.GetReviewAllAsync();
        OnPropertyChanged(nameof(ReviewWhenUnsure));
        OnPropertyChanged(nameof(ReviewEverything));
        await player.ReadyAsync();
        foreach (var choice in CrossFades) choice.Refresh();
    }

    public override void Unload() => theme.Changed -= OnThemeChanged;

    /// <summary>Show the tour again: on Home, the chapter the library is ready for.</summary>
    [RelayCommand]
    Task ShowTour() => tour.ReplayAsync();

    void OnThemeChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(UseSystem));
        OnPropertyChanged(nameof(UseLight));
        OnPropertyChanged(nameof(UseDark));
        OnPropertyChanged(nameof(IsHighContrast));
    }

    async partial void OnStartOnLibraryChanged(bool value)
    {
        if (_loading) return;
        try
        {
            await settings.SetAsync(SettingKeys.StartPage, value ? nameof(Route.Library) : nameof(Route.Home));
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Saving the start page failed");
        }
    }

    async Task SetReviewAllAsync(bool reviewAll)
    {
        if (_reviewAll == reviewAll) return;
        _reviewAll = reviewAll;
        OnPropertyChanged(nameof(ReviewWhenUnsure));
        OnPropertyChanged(nameof(ReviewEverything));
        ReviewNote = "Counting what needs review…";
        await review.SetReviewAllAsync(reviewAll);
        ReviewNote = "";
    }
}

/// <summary>Settings > Start over: a development aid, shown only with --dev, and last in the list so it isn't chosen by accident.</summary>
public sealed partial class StartOverSectionViewModel(IAppLifetime lifetime, IUserPrompts prompts) : SettingsSectionViewModel
{
    public override SettingsSection Section => SettingsSection.StartOver;
    public override string Label => "Start over";

    /// <summary>Deletes everything Bibliotaph stores and restarts, after asking.</summary>
    [RelayCommand]
    void StartOver()
    {
        if (prompts.Confirm(
                "Bibliotaph will forget your library folders, its index, covers, settings, remembered PDF passwords, AI keys and its web library connection, " +
                "then restart as if newly installed.\n\nYour books and other files are not touched.",
                "Start over?", PromptKind.Warning, okByDefault: false))
            lifetime.StartOver();
    }
}

/// <summary>A book with a remembered password, in Settings, Passwords. Only its hash and title: never the password.</summary>
public sealed record PasswordRow(string ContentHash, string Title);

/// <summary>
/// Settings > Passwords: the books whose password was remembered in Windows Credential Manager, each with Forget, and
/// Forget all. Forgetting one also forgets the copy kept for this sitting, so the next open asks again; text already
/// read stays searchable until Forget its text.
/// </summary>
public sealed partial class PasswordsSectionViewModel(IPasswordVault vault, UnlockedPasswords unlocked, IndexQueries queries,
    IUserPrompts prompts, ILogger<PasswordsSectionViewModel> log) : SettingsSectionViewModel
{
    public override SettingsSection Section => SettingsSection.Passwords;
    public override string Label => "Passwords";

    public ObservableCollection<PasswordRow> Rows { get; } = [];

    [ObservableProperty]
    public partial bool HasRows { get; private set; }

    [ObservableProperty]
    public partial bool IsLoaded { get; private set; }

    public override async Task LoadAsync()
    {
        try
        {
            var hashes = await Task.Run(vault.List);
            var titles = await Task.Run(() => queries.GetTitlesByHashAsync(hashes));
            Rows.Clear();
            foreach (var row in hashes
                .Select(h => new PasswordRow(h, titles.TryGetValue(h, out var title) ? title : "A book not in your library now"))
                .OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase))
                Rows.Add(row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Listing remembered passwords failed");
        }
        HasRows = Rows.Count > 0;
        IsLoaded = true;
    }

    [RelayCommand]
    void Forget(PasswordRow row)
    {
        vault.Forget(row.ContentHash);
        unlocked.Forget(row.ContentHash);
        Rows.Remove(row);
        HasRows = Rows.Count > 0;
    }

    [RelayCommand]
    void ForgetAll()
    {
        if (Rows.Count == 0) return;
        var confirmed = prompts.Confirm(
            $"Bibliotaph will forget {(Rows.Count == 1 ? "the remembered password" : $"all {Rows.Count:N0} remembered passwords")} and ask again the next time you open {(Rows.Count == 1 ? "the book" : "each book")}.\n\nYour files are not touched.",
            "Forget all passwords?", PromptKind.Question, okByDefault: false);
        if (!confirmed) return;
        var count = vault.ForgetAll();
        foreach (var row in Rows) unlocked.Forget(row.ContentHash);
        log.LogInformation("Forgot {Count} remembered passwords", count);
        Rows.Clear();
        HasRows = false;
    }
}
