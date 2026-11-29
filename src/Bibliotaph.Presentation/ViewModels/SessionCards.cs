using Bibliotaph.Core;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Index;
using Bibliotaph.Catalog;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Bibliotaph.Presentation.ViewModels;

/// <summary>A session pack's card, on the Sessions page and Home: its title, date, item count and the covers of its first two books.</summary>
public sealed class SessionCardViewModel(SessionPackInfo pack, string? dateLabel, string countLabel, IReadOnlyList<LibraryItemViewModel> covers, bool isPast)
{
    public SessionPackInfo Pack { get; } = pack;

    public long Id => Pack.Id;

    public string Title => Pack.Title;

    /// <summary>"Saturday, 17 October 2026", or "No date".</summary>
    public string DateLabel { get; } = dateLabel ?? "No date";

    public string CountLabel { get; } = countLabel;

    /// <summary>Its date has passed: it lists under Earlier.</summary>
    public bool IsPast { get; } = isPast;

    public IReadOnlyList<LibraryItemViewModel> Covers { get; } = covers;

    public bool HasCovers => Covers.Count > 0;

    public LibraryItemViewModel? FirstCover => Covers.Count > 0 ? Covers[0] : null;

    public LibraryItemViewModel? SecondCover => Covers.Count > 1 ? Covers[1] : null;

    public bool HasSecondCover => Covers.Count > 1;
}

/// <summary>A section's heading in a pack, with its actions.</summary>
public sealed partial class SessionSectionRow(SessionSectionInfo section) : ObservableObject
{
    public SessionSectionInfo Section { get; } = section;

    public long Id => Section.Id;

    public string Name => Section.Name;

    /// <summary>It holds music or ambience, so its heading offers Play this section's sound.</summary>
    [ObservableProperty]
    public partial bool HasSound { get; set; }

    public string PlayLabel => $"Play this section's sound: {Name}";
}

/// <summary>
/// One item in a pack: its number, the book's cover and title, the game master's label and note, which pages, and,
/// worked out when the pack is shown, how it opens. An item that can't open stays, dimmed, saying why.
/// </summary>
public sealed partial class SessionItemRow(SessionItemInfo item, int number, string bookTitle, LibraryItemViewModel? cover, SessionItemTarget target) : ObservableObject
{
    public SessionItemInfo Item { get; } = item;

    public long Id => Item.Id;

    /// <summary>"01".</summary>
    public string Number { get; } = BinderText.Number(number);

    public string BookTitle { get; } = bookTitle;

    public LibraryItemViewModel? Cover { get; } = cover;

    public SessionItemTarget Target { get; } = target;

    /// <summary>
    /// Where it opens online, in the online reader: the page added with Add this page, or the page of a whole book
    /// owned only online. Null for an item that opens a file.
    /// </summary>
    public string? OnlineLink { get; init; }

    /// <summary>The book's own page online, which the online reader keeps to (its site); <see cref="OnlineLink"/> when it has none.</summary>
    public string? BookLink { get; init; }

    /// <summary>"D&amp;D Beyond", where <see cref="OnlineLink"/> is.</summary>
    public string? OnlinePlace { get; init; }

    public bool OpensOnline => OnlineLink is not null;

    /// <summary>The label as shown and edited; blank shows the book's title.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(AccessibleName))]
    public partial string Label { get; set; } = item.Label ?? "";

    [ObservableProperty]
    public partial string Note { get; set; } = item.Note ?? "";

    /// <summary>How it sounds: music, a loop or once. Null for an item that isn't a sound.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundName), nameof(SoundAction), nameof(PlaysAsMusic), nameof(PlaysAsAmbience), nameof(PlaysOnce))]
    public partial SoundRole? Sound { get; set; } = BinderRows.Sound(item, cover?.Entry);

    /// <summary>The role chosen for it in this binder; null while it goes by its track's type and length.</summary>
    public SoundRole? ChosenSound { get; private set; } = item.PlayAs;

    public bool IsSound => Sound is not null;

    /// <summary>An album's tracks are always music; a track's role can be chosen.</summary>
    public bool CanChooseSound => IsSound && Cover?.Entry.IsAlbum != true;

    /// <summary>"Music", "Ambience", "One-shot"; empty for an item that isn't a sound.</summary>
    public string SoundName => Sound is { } role ? SoundRoles.Name(role) : "";

    /// <summary>What its own button does: "Loop as ambience", "Fade out this loop".</summary>
    public string SoundAction => Sound is { } role ? SoundRoles.Action(role, IsSounding) : "";

    public bool PlaysAsMusic
    {
        get => Sound == SoundRole.Music;
        set { if (value) Choose(SoundRole.Music); }
    }

    public bool PlaysAsAmbience
    {
        get => Sound == SoundRole.Ambience;
        set { if (value) Choose(SoundRole.Ambience); }
    }

    public bool PlaysOnce
    {
        get => Sound == SoundRole.OneShot;
        set { if (value) Choose(SoundRole.OneShot); }
    }

    void Choose(SoundRole role)
    {
        if (!CanChooseSound || Sound == role) return;
        ChosenSound = role;
        Sound = role;
        SoundEdited?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>How loud it plays in this binder, from 0 to 100.</summary>
    [ObservableProperty]
    public partial double SoundVolume { get; set; } = item.Volume ?? 100;

    partial void OnSoundVolumeChanged(double value) => SoundEdited?.Invoke(this, EventArgs.Empty);

    /// <summary>It is the music playing, or one of the loops: the list marks it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundAction))]
    public partial bool IsSounding { get; set; }

    /// <summary>Raised when how it plays or how loud was changed, so the page saves them.</summary>
    public event EventHandler? SoundEdited;

    /// <summary>Raised when the label or note was changed, so the page saves them.</summary>
    public event EventHandler? Edited;

    partial void OnLabelChanged(string value) => Edited?.Invoke(this, EventArgs.Empty);

    partial void OnNoteChanged(string value) => Edited?.Invoke(this, EventArgs.Empty);

    /// <summary>Move to section: every other section, and before the first one.</summary>
    public IReadOnlyList<SectionMove> MoveTargets { get; set; } = [];

    public bool HasMoveTargets => MoveTargets.Count > 0;

    /// <summary>The label, or the book's title when there is none.</summary>
    public string Heading => BinderText.Heading(Label, BookTitle);

    /// <summary>The name being typed in a binder's list, before Enter saves it.</summary>
    [ObservableProperty]
    public partial bool IsRenaming { get; set; }

    [ObservableProperty]
    public partial string Draft { get; set; } = "";

    /// <summary>"The Drowned Abbey · p. 42–44", "… · Whole book", "… · Page on D&amp;D Beyond".</summary>
    public string Where => BinderText.Where(BookTitle, Item, OnlinePlace);

    /// <summary>For the reader's counter and the item's own line: "p. 42–44", "Whole book".</summary>
    public static string Pages(PageRange? range) => DetailsText.Pages(range);

    /// <summary>The item in hand in a binder's reader.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    public bool CanOpen => Target.CanOpen;

    /// <summary>Dimmed: its file can't be reached, or it's owned elsewhere with nowhere to open.</summary>
    public bool IsDimmed => !Target.CanOpen && !OpensOnline;

    /// <summary>The pages weren't found in the book as it is now: "This page changed: check it".</summary>
    public bool IsChanged => Target.State == SessionItemState.Changed;

    /// <summary>Why it can't open, or what opening it will do differently; null for an ordinary item.</summary>
    public string? Reason => BinderText.Reason(Target, OpensOnline, OnlinePlace);

    public bool HasReason => Reason is not null;

    public bool CanShowInFolder => Target.LastPath is not null;

    public string AccessibleName => $"{Number}. {Heading}, {Where}{(Reason is null ? "" : ". " + Reason)}";
}

/// <summary>A binder kept at hand, with its pages, as the At hand menu lists it.</summary>
public sealed record AtHandBinder(SessionPackInfo Pack, IReadOnlyList<SessionItemRow> Pages);

/// <summary>At hand's binders under one heading: for the systems of the binder in hand, for any system, or for others.</summary>
public sealed record AtHandGroup(string Heading, IReadOnlyList<AtHandBinder> Binders);

/// <summary>A page picked in the At hand menu: it opens in a reader window of its own.</summary>
public sealed record AtHandPage(string BinderTitle, SessionItemRow Row);

public static class SessionPackRows
{
    /// <summary>The pack's rows in order: items before any section, then each section's heading and items, numbered throughout.</summary>
    public static async Task<IReadOnlyList<object>> BuildAsync(SessionsService sessions, LibraryQueries queries, SessionPackContents contents)
    {
        var built = await Task.Run(() => BinderRows.BuildAsync(sessions, queries, contents));
        var rows = new List<object>();
        foreach (var line in built)
        {
            if (line.Section is { } section)
            {
                rows.Add(new SessionSectionRow(section));
                continue;
            }
            var item = line.Item!;
            var row = new SessionItemRow(item.Item, item.Number, item.BookTitle, item.Card is null ? null : new LibraryItemViewModel(item.Card), item.Target)
            {
                OnlineLink = item.OnlineLink,
                BookLink = item.BookLink,
                OnlinePlace = item.OnlinePlace,
            };
            row.MoveTargets = [.. BinderRows.MoveTargets(contents, item.Item).Select(m => new SectionMove(row, m.SectionId, m.Label))];
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>A page of a book owned online opens in the online reader, at that page.</summary>
    public static OnlineReaderRequest? OnlineRequest(SessionItemRow row) =>
        row is { OpensOnline: true, OnlineLink: { } link }
            ? new OnlineReaderRequest(row.Item.EntryId, row.BookTitle, row.BookLink ?? link) { Place = row.OnlinePlace, At = link }
            : null;

    /// <summary>
    /// What opens an item: its pages in the file it resolved to, keeping no reading position; a whole pack at its
    /// first file. Null when it can't open.
    /// </summary>
    public static async Task<ViewerRequest?> RequestAsync(SessionItemRow row, string packTitle, LibraryQueries queries)
    {
        if (!row.CanOpen || row.Target.DocumentId is not { } documentId) return null;
        if (row.Cover is { IsPack: true } pack && row.Item.Range is null)
            return ViewerRequest.ForPack(pack.EntryId, await Task.Run(() => queries.GetPackImagesAsync(pack.EntryId)), pack.Title);
        return new ViewerRequest(documentId, row.Heading, row.Target.FirstPage)
        {
            Format = row.Cover?.Entry.Format,
            SessionItem = new SessionItemOpen(row.Id, packTitle, row.Target.State, row.Reason, row.Target.FirstPage, row.Target.LastPage)
            {
                WholeBook = row.Item.Range is null,
            },
        };
    }
}
