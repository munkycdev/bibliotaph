using Bibliotaph.Catalog;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Core;
using Bibliotaph.Core.Metadata;
using Bibliotaph.Index;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bibliotaph.Presentation.ViewModels;

public sealed record InspectorFact(string Label, string Value);

/// <summary>
/// Where a document's file is, and whether it can be read now. The first place carries the book's Reprocess button
/// beside its Show in File Explorer: copies are one book, so reprocessing one covers them all. For a file inside a ZIP,
/// File Explorer selects the ZIP (<see cref="ExplorerPath"/>). A file that has gone missing offers its last location
/// instead: the folder it was in, or the nearest one above it that is still there. A file in the web library or in
/// connected storage (<see cref="IsWeb"/>) is on no disk here, so it has nothing to show.
/// </summary>
public sealed record InspectorLocation(string Path, string State, bool ShowsReprocess = false, string? ExplorerPath = null, bool IsMissing = false,
    bool IsWeb = false)
{
    public bool HasState => State.Length > 0;

    public bool CanShowInExplorer => !IsWeb;

    public string ShowLabel => IsMissing ? "Show last location" : "Show in File Explorer";
}

public sealed record InspectorStage(string Name, string Status);

/// <summary>
/// One file of the book in the inspector's Copies list: "Current copy" or "Copy", or an earlier version whose file
/// has gone, with its pages and where it is.
/// </summary>
public sealed record InspectorCopy(long DocumentId, string Heading, string Detail, string? Path, bool IsCurrent, string? ExplorerPath = null,
    bool IsWeb = false)
{
    public bool HasPath => Path is not null;

    public bool CanShowInExplorer => HasPath && !IsWeb;

    public bool CanMakeCurrent => !IsCurrent;
}

/// <summary>
/// The inspector: a document's metadata, with where each value came from and the user's corrections (Details), then
/// what Bibliotaph knows from its file (pages, capabilities, where it is, how far indexing got). Reprocess reads the
/// file again; the processing list follows its stages as they run.
/// </summary>
public sealed partial class InspectorViewModel : ObservableObject, IMetadataEditor
{
    readonly MetadataService _metadata;
    readonly LibraryQueries _queries;
    readonly IJobControl _indexing;
    readonly IStageCatalog _stages;
    readonly CopiesService _copies;
    readonly PackService _packs;
    readonly ElsewhereService _elsewhere;
    readonly CorrectionService? _corrections;
    readonly ChosenCovers? _chosen;
    readonly IFilePicker _files;
    readonly IUserPrompts _prompts;
    readonly IDesktopShell _shell;
    /// <summary>The metadata as last shown, so a correction can be compared with what the field held before it.</summary>
    EffectiveMetadata _shown = EffectiveMetadata.Empty;
    /// <summary>The user changed or kept a value since Catalogued wrong… opened the editor.</summary>
    bool _decided;
    bool _refreshing;
    bool _refreshAgain;

    InspectorViewModel(LibraryItemViewModel item, DocumentDetails? details, IReadOnlyList<InspectorLocation> locations, IReadOnlyList<CopyDetails> copies,
        IReadOnlyList<PackImageViewModel> images, MetadataService metadata, LibraryQueries queries, IJobControl indexing, IStageCatalog stages,
        CopiesService copiesService, PackService packs, ElsewhereService elsewhere, IFilePicker files, IUserPrompts prompts, IDesktopShell shell,
        CorrectionService? corrections, ChosenCovers? chosen, Microsoft.Extensions.Logging.ILogger log, WebShelfCache? shelf, LookupLinks? links)
    {
        PartUndo = new UndoSlot(log);
        SourceUndo = new UndoSlot(log);
        _links = links;
        _files = files;
        _prompts = prompts;
        _shell = shell;
        _elsewhere = elsewhere;
        _chosen = chosen;
        _corrections = corrections;
        Item = item;
        _metadata = metadata;
        _queries = queries;
        _indexing = indexing;
        _stages = stages;
        _copies = copiesService;
        _packs = packs;
        Locations = locations;
        Copies = copies.Count < 2 ? [] : [.. copies.Select(c => ToCopy(c, shelf))];
        PackImages = images;
        ShowProcessing(details?.Entry ?? item.Entry, details);
    }

    /// <summary>A pack's files, images and PDFs, for its grid; empty for anything else.</summary>
    public IReadOnlyList<PackImageViewModel> PackImages { get; }

    public bool IsPack => Item.IsPack;

    /// <summary>A pack with PDFs among its images: it speaks of files, not images.</summary>
    bool HasPdfs => Item.HasPdfMembers || PackImages.Any(i => i.IsPdf);

    public string PackImagesHeading => DetailsText.PackFilesHeading(PackImages.Count, HasPdfs);

    /// <summary>The grid's name for screen readers.</summary>
    public string PackImagesName => HasPdfs ? "Files in the pack" : "Images in the pack";

    public string SplitPackLabel => DetailsText.SplitPackLabel(HasPdfs);

    public string SplitPackTip => DetailsText.SplitPackTip(HasPdfs);

    /// <summary>Raised after "Split into separate images" (or files), with the files that got their cards back.</summary>
    public event EventHandler<IReadOnlyList<EntryId>>? PackSplit;

    /// <summary>
    /// "Split into separate images", or "files" when PDFs are in the pack: every file gets its card back, and the
    /// folder isn't packed again.
    /// </summary>
    [RelayCommand]
    async Task SplitPack()
    {
        if (await Task.Run(() => _packs.SplitAsync(Item.EntryId)) is { } files) PackSplit?.Invoke(this, files);
    }

    /// <summary>One of the pack's files is its cover: "Use the mosaic" shows the mosaic again.</summary>
    public bool HasPackCover => PackImages.Any(i => i.IsCover);

    /// <summary>"Use as the pack's cover", from a file's menu in the grid: the card shows that file's cover in place of the mosaic.</summary>
    [RelayCommand]
    Task UsePackCover(PackImageViewModel image) => ShowPackCoverAsync(image);

    /// <summary>"Use the mosaic": the card shows the pack's first four files again.</summary>
    [RelayCommand]
    Task UseMosaic() => ShowPackCoverAsync(null);

    async Task ShowPackCoverAsync(PackImageViewModel? cover)
    {
        if (!await Task.Run(() => _packs.UseCoverAsync(Item.EntryId, cover?.Image.MemberEntryId))) return;
        foreach (var image in PackImages) image.IsCover = image == cover;
        OnPropertyChanged(nameof(HasPackCover));
        MetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A book owned elsewhere: no file, so no Open, locations or processing, and Remove from library.
    /// </summary>
    public bool IsElsewhere => Item.IsElsewhere;

    public bool CanOpen => !IsElsewhere;

    public string FactsHeading => DetailsText.FactsHeading(Item.Entry);

    /// <summary>Raised after "Remove from library", with what Undo needs.</summary>
    public event EventHandler<RemovedEntry>? Removed;

    /// <summary>
    /// "Remove from library", for a book owned elsewhere only: a file's card goes when its file does.
    /// </summary>
    [RelayCommand]
    async Task RemoveFromLibrary()
    {
        if (await Task.Run(() => _elsewhere.RemoveAsync(Item.EntryId)) is { } removed) Removed?.Invoke(this, removed);
    }

    /// <summary>A book owned elsewhere can have a picture of the user's own as its cover.</summary>
    public bool CanChooseCover => IsElsewhere && _chosen is not null;

    /// <summary>The book shows a cover the user chose, which Remove the cover takes away.</summary>
    [ObservableProperty]
    public partial bool HasChosenCover { get; private set; }

    /// <summary>Why the picture picked can't be the cover.</summary>
    [ObservableProperty]
    public partial string? CoverProblem { get; private set; }

    /// <summary>"Choose a cover image…": a picture from anywhere, shrunk to cover size and kept by Bibliotaph.</summary>
    [RelayCommand]
    async Task ChooseCover()
    {
        if (_chosen is null) return;
        if (_files.OpenFile($"Choose a cover for {Item.Title}", ChosenCovers.FileFilter) is not { } path) return;
        CoverProblem = await Task.Run(() => _chosen.ChooseAsync(Item.EntryId, path));
        if (CoverProblem is not null) return;
        HasChosenCover = true;
        MetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    async Task RemoveCover()
    {
        if (_chosen is null) return;
        await Task.Run(() => _chosen.RemoveAsync(Item.EntryId));
        CoverProblem = null;
        HasChosenCover = false;
        MetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised after the user changed this document's metadata, so the library can show it.</summary>
    public event EventHandler? MetadataChanged;

    /// <summary>
    /// Raised after Make current or Not the same book, with the card to show next: this one, or the copy's own card
    /// once it has been split off.
    /// </summary>
    public event EventHandler<EntryId>? CopiesChanged;

    /// <summary>The book's files when it has more than one: which opens, the others, and earlier versions.</summary>
    public IReadOnlyList<InspectorCopy> Copies { get; }

    public bool HasCopies => Copies.Count > 0;

    public string CopiesHeading => DetailsText.CopiesHeading(Copies.Count);

    /// <summary>Opens this copy instead: its cover, page count and page hits become the card's. Nothing on disk changes.</summary>
    [RelayCommand]
    async Task MakeCurrent(InspectorCopy copy)
    {
        await Task.Run(() => _copies.MakeCurrentAsync(Item.EntryId, copy.DocumentId));
        CopiesChanged?.Invoke(this, Item.EntryId);
    }

    /// <summary>"Not the same book": the copy gets its own card again, and Bibliotaph won't join the two again.</summary>
    [RelayCommand]
    async Task NotSameBook(InspectorCopy copy)
    {
        var card = await Task.Run(() => _copies.NotSameBookAsync(Item.EntryId, copy.DocumentId));
        CopiesChanged?.Invoke(this, card ?? Item.EntryId);
    }

    [RelayCommand]
    void ShowCopyInExplorer(InspectorCopy copy)
    {
        if ((copy.ExplorerPath ?? copy.Path) is { } path) _shell.ShowInFolder(path);
    }

    /// <summary>A file in the web library or in storage connected here is on no disk of this PC's, so File Explorer can't show it.</summary>
    static bool OnNoDisk(string path) => WebLibraryPaths.IsWebPath(path) || Bibliotaph.Storage.StoragePath.IsStoragePath(path);

    static InspectorCopy ToCopy(CopyDetails details, WebShelfCache? shelf)
    {
        var copy = details.Copy;
        var location = details.Locations.FirstOrDefault(l => l.State != FileLocationState.Missing);
        var path = location?.FullPath;
        return new InspectorCopy(copy.DocumentId, DetailsText.CopyHeading(copy, path is not null), DetailsText.CopyDetail(copy),
            path is null ? null : shelf?.Show(path) ?? path, copy.IsCurrent, location?.ExplorerPath, path is not null && OnNoDisk(path));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleFields), nameof(HasHiddenFields), nameof(GlanceFields), nameof(InsideFields), nameof(PublicationFields),
        nameof(HasHiddenGlanceFields), nameof(HasHiddenInsideFields), nameof(HasHiddenPublicationFields), nameof(ShowsInside))]
    public partial IReadOnlyList<MetadataFieldViewModel> Fields { get; private set; } = [];

    /// <summary>Some of the book's details came from RPGGeek, which the details credit to BoardGameGeek.</summary>
    [ObservableProperty]
    public partial bool FromRpgGeek { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleFields), nameof(HasHiddenFields), nameof(MoreFieldsLabel), nameof(GlanceFields), nameof(InsideFields),
        nameof(PublicationFields), nameof(ShowsInside))]
    public partial bool ShowAllFields { get; set; }

    public IReadOnlyList<MetadataFieldViewModel> VisibleFields => [.. Fields.Where(f => ShowAllFields || f.IsKnown || f.IsPrimary)];

    public bool HasHiddenFields => Fields.Any(f => !f.IsKnown && !f.IsPrimary);

    // The fields in each of the sections that hold them, as DetailSections groups them; More fields shows in each that has some empty.
    public IReadOnlyList<MetadataFieldViewModel> GlanceFields => InSection(DetailSections.Glance);
    public IReadOnlyList<MetadataFieldViewModel> InsideFields => InSection(DetailSections.Inside);
    public IReadOnlyList<MetadataFieldViewModel> PublicationFields => InSection(DetailSections.Publication);
    public bool HasHiddenGlanceFields => HasHidden(DetailSections.Glance);
    public bool HasHiddenInsideFields => HasHidden(DetailSections.Inside);
    public bool HasHiddenPublicationFields => HasHidden(DetailSections.Publication);

    IReadOnlyList<MetadataFieldViewModel> InSection(string section) => [.. VisibleFields.Where(f => f.Section == section)];

    bool HasHidden(string section) => Fields.Any(f => f.Section == section && !f.IsKnown && !f.IsPrimary);

    /// <summary>What's inside shows once there is something in it: a field known or asked for, or a chapter the AI read.</summary>
    public bool ShowsInside => HasChapters || IsCorrecting || InsideFields.Count > 0;

    public string MoreFieldsLabel => ShowAllFields ? "Fewer fields" : "More fields";

    [RelayCommand]
    void ToggleAllFields() => ShowAllFields = !ShowAllFields;

    /// <summary>
    /// An adventure, marked in a file or typed as one: who it is written for matters as much as its levels, so Players
    /// shows even before anyone has said.
    /// </summary>
    bool IsAdventure(EffectiveMetadata metadata) => DetailsText.IsAdventure(Item.Entry, metadata);

    async Task ReloadMetadataAsync(bool changed)
    {
        var (metadata, vocabulary) = await _metadata.GetAsync(Item.EntryId);
        _shown = metadata;
        var open = Fields.Where(f => f.ShowEvidence).Select(f => f.Field).ToHashSet();
        var fields = DetailSections.InFieldOrder(metadata.Fields, f => f.Field, IsElsewhere);
        var adventure = IsAdventure(metadata);
        Fields = [.. fields.Select(f => new MetadataFieldViewModel(f, vocabulary, this,
            DetailsText.IsPrimary(f.Field, IsElsewhere, adventure))
        {
            Section = DetailSections.FieldSection(f.Field, IsElsewhere),
            ShowEvidence = open.Contains(f.Field),
            MarksGuesses = IsCorrecting,
        })];
        FromRpgGeek = metadata.Fields.Any(f => BookRecords.Shows(f, RpgGeekCatalogue.Source));
        // The record it uses fills the fields, so the two are read together.
        await ShowRpgGeekAsync();
        if (changed) MetadataChanged?.Invoke(this, EventArgs.Empty);
    }

    async Task<string?> IMetadataEditor.SaveAsync(MetadataField field, string typed)
    {
        var before = _shown[field];
        var problem = await Task.Run(() => _metadata.SetAsync(Item.EntryId, field, typed));
        if (problem is not null) return problem.Message;
        await ReloadMetadataAsync(changed: true);
        await CorrectedAsync(before);
        return null;
    }

    async Task IMetadataEditor.KeepAsync(MetadataField field)
    {
        await Task.Run(() => _metadata.ConfirmAsync(Item.EntryId, field));
        await ReloadMetadataAsync(changed: true);
        _decided = true;
    }

    async Task IMetadataEditor.RejectAsync(MetadataField field, string normalized)
    {
        var before = _shown[field];
        await Task.Run(() => _metadata.RejectAsync(Item.EntryId, field, normalized));
        await ReloadMetadataAsync(changed: true);
        await CorrectedAsync(before);
    }

    async Task IMetadataEditor.UseAsync(MetadataField field, string value)
    {
        var before = _shown[field];
        await Task.Run(() => _metadata.UseAsync(Item.EntryId, field, value));
        await ReloadMetadataAsync(changed: true);
        await CorrectedAsync(before);
    }

    async Task IMetadataEditor.ResetAsync(MetadataField field)
    {
        await Task.Run(() => _metadata.ResetAsync(Item.EntryId, field));
        await ReloadMetadataAsync(changed: true);
        _decided = true;
    }

    /// <summary>
    /// After a value was typed, chosen or rejected: the books from the same folder that showed what this one did are
    /// offered the same correction (<see cref="LookAlikes"/>). An offer stays until it is answered or a newer one replaces it.
    /// </summary>
    async Task CorrectedAsync(EffectiveField before)
    {
        _decided = true;
        if (_corrections is null) return;
        var after = _shown[before.Field];
        if (await Task.Run(() => _corrections.FindLookAlikesAsync(Item.EntryId, before, after)) is { } offer) LookAlikeOffer = offer;
    }

    // Easier corrections.

    /// <summary>
    /// Catalogued wrong…: the editor, with every field showing and the guesses marked and their evidence open, until Done
    /// or the details close. Left without a change or a kept value, the book gets a Needs review card that opens it again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsInside))]
    public partial bool IsCorrecting { get; private set; }

    /// <summary>The field sections Catalogued wrong… opened, folded again when it ends, as they were left.</summary>
    (bool Glance, bool Inside, bool Publication)? _foldedBeforeCorrecting;

    /// <summary>Opens the editor for Catalogued wrong…, from the card's menu or the button in the details.</summary>
    [RelayCommand]
    public void StartCorrecting()
    {
        _decided = false;
        IsCorrecting = true;
        IsNotesTab = false;
        ShowAllFields = true;
        if (Pane is { } pane)
        {
            _foldedBeforeCorrecting ??= (!pane.Glance, !pane.Inside, !pane.Publication);
            pane.Glance = pane.Inside = pane.Publication = true;
        }
        foreach (var field in Fields)
        {
            field.MarksGuesses = true;
            if (field.IsKnown && field.IsSuggested) field.ShowEvidence = true;
        }
    }

    /// <summary>Done, on the Catalogued wrong… banner.</summary>
    [RelayCommand]
    Task FinishCorrecting() => EndCorrectingAsync();

    /// <summary>
    /// Ends Catalogued wrong…, however the editor closed: with a correction made the book's card, if any, goes; with none,
    /// the book gets one. Raises <see cref="CorrectionEnded"/> with whether a card is left.
    /// </summary>
    public async Task EndCorrectingAsync()
    {
        if (!IsCorrecting) return;
        IsCorrecting = false;
        foreach (var field in Fields) field.MarksGuesses = false;
        if (Pane is { } pane && _foldedBeforeCorrecting is { } folded)
        {
            if (folded.Glance) pane.Glance = false;
            if (folded.Inside) pane.Inside = false;
            if (folded.Publication) pane.Publication = false;
        }
        _foldedBeforeCorrecting = null;
        if (_corrections is null) return;
        var unfinished = !_decided;
        if (unfinished) await Task.Run(() => _corrections.LeaveUnfinishedAsync(Item.EntryId));
        else await Task.Run(() => _corrections.FinishAsync(Item.EntryId));
        CorrectionEnded?.Invoke(this, unfinished);
    }

    /// <summary>Raised when Catalogued wrong… ends: true when the book was left with a Needs review card.</summary>
    public event EventHandler<bool>? CorrectionEnded;

    /// <summary>"Change 14 other books from “Fey Court” too?", after a correction that books from the same folder could use.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLookAlikeOffer), nameof(LookAlikeQuestion), nameof(LookAlikeDetail))]
    public partial LookAlikeOffer? LookAlikeOffer { get; private set; }

    public bool HasLookAlikeOffer => LookAlikeOffer is not null;

    public string LookAlikeQuestion => LookAlikeOffer is { } offer ? DetailsText.LookAlikeQuestion(offer) : "";

    public string LookAlikeDetail => LookAlikeOffer is { } offer ? DetailsText.LookAlikeDetail(offer) : "";

    /// <summary>Raised by Change them, with the offer for the Library to apply as a bulk edit.</summary>
    public event EventHandler<LookAlikeOffer>? LookAlikesAccepted;

    [RelayCommand]
    void AcceptLookAlikes()
    {
        if (LookAlikeOffer is not { } offer) return;
        LookAlikeOffer = null;
        LookAlikesAccepted?.Invoke(this, offer);
    }

    [RelayCommand]
    void DeclineLookAlikes() => LookAlikeOffer = null;

    /// <summary>A Get it from link: only an http or https address, and only once the user says yes.</summary>
    void IMetadataEditor.OpenLink(string url)
    {
        if (StoreLink.WebAddress(url) is not { } address) return;
        if (!WebLinkPrompt.ConfirmOpen(_prompts, address) || _shell.Open(address) is null) return;
        _prompts.Tell("Windows couldn't open that link.", "Open a web link", PromptKind.Warning);
    }

    public LibraryItemViewModel Item { get; }

    public string Title => Item.Title;

    /// <summary>The collections the book was added to, as chips with ×.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollections))]
    public partial IReadOnlyList<CollectionChip> Collections { get; private set; } = [];

    public bool HasCollections => Collections.Count > 0;

    public void ShowCollections(IReadOnlyList<CollectionChip> collections) => Collections = collections;

    public string Eyebrow => DetailsText.Eyebrow(Item.Entry, HasPdfs);

    [ObservableProperty]
    public partial IReadOnlyList<InspectorFact> Facts { get; private set; } = [];

    public IReadOnlyList<InspectorLocation> Locations { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStages), nameof(ShowsRead))]
    public partial IReadOnlyList<InspectorStage> Stages { get; private set; } = [];

    public bool HasStages => Stages.Count > 0;

    /// <summary>How it was read shows its indexing and what the last online lookup searched for, when there is either.</summary>
    public bool ShowsRead => HasStages || HasLookupFacts;

    /// <summary>
    /// True while any of the book's stages is waiting or running, as after Reprocess: the button reads
    /// "Reprocessing…" and is disabled until every stage has finished, failed or been blocked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReprocessLabel), nameof(CanReprocess))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCommand), nameof(ReprocessWithOcrCommand))]
    public partial bool IsReprocessing { get; private set; }

    public bool CanReprocess => !IsReprocessing;

    public string ReprocessLabel => IsReprocessing ? "Reprocessing…" : "Reprocess";

    /// <summary>The PDF's page count, for Reprocess with OCR on every page; 0 for an image or a PDF not yet opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOcrEveryPage))]
    public partial int PageCount { get; private set; }

    public bool CanOcrEveryPage => PageCount > 0;

    /// <summary>The pane's width and which sections are open, the same for every book's details. Set once the details load.</summary>
    [ObservableProperty]
    public partial DetailsPaneViewModel? Pane { get; set; }

    /// <summary>The Notes tab: the book's own note and its page notes. Set once the details load, as they open.</summary>
    [ObservableProperty]
    public partial EntryNotesViewModel? Notes { get; set; }

    /// <summary>The Notes tab is shown instead of the details.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetailsTab))]
    public partial bool IsNotesTab { get; set; }

    /// <summary>Whether the book is in the sidebar's Pinned group, kept current by the Library.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinLabel), nameof(PinAction))]
    public partial bool IsPinned { get; set; }

    public string PinLabel => IsPinned ? "Unpin" : "Pin";

    /// <summary>The pin button's tooltip and name.</summary>
    public string PinAction => IsPinned ? "Unpin from the sidebar and Home" : "Pin to the sidebar and Home";

    public bool IsDetailsTab { get => !IsNotesTab; set { if (value) IsNotesTab = false; } }

    public static async Task<InspectorViewModel> LoadAsync(LibraryItemViewModel item, LibraryQueries queries, LibraryStore library, MetadataService metadata,
        IJobControl indexing, IStageCatalog stages, CopiesService copies, PackService packs, ElsewhereService elsewhere,
        PartsService parts, IFilePicker files, IUserPrompts prompts, IDesktopShell shell, Microsoft.Extensions.Logging.ILogger log,
        CorrectionService? corrections = null, ChosenCovers? chosen = null, WebShelfCache? shelf = null, WebLibraryCopies? webCopies = null,
        LookupLinks? links = null, SourceBooksService? sourceBooks = null, OfflineKeeper? keeper = null)
    {
        DocumentSource? webSource = null;
        var details = await Task.Run(() => queries.GetDetailsAsync(item.EntryId));
        IReadOnlyList<InspectorLocation> locations;
        IReadOnlyList<CopyDetails> copyList = [];
        IReadOnlyList<PackImageViewModel> images = [];
        if (item.IsElsewhere) locations = [];
        else if (item.IsPack)
        {
            // A pack is where its folder or ZIP is; its files are listed below, each with its own file. Files added by
            // hand, or a pack made by hand, name the other folders they are in.
            var place = await Task.Run(() => packs.GetPlaceAsync(item.EntryId));
            var folders = await Task.Run(() => packs.GetFoldersAsync(item.EntryId));
            images = [.. (await Task.Run(() => queries.GetPackImagesAsync(item.EntryId)))
                .Select(i => new PackImageViewModel(i, isCover: i.MemberEntryId == item.Entry.CoverMember))];
            var pdfs = item.HasPdfMembers || images.Any(i => i.IsPdf);
            locations = [.. place is null ? [] : new[] { new InspectorLocation(place.FullPath, DetailsText.PackPlaceState(place)) },
                .. folders.Where(f => place is null || !string.Equals(f.FullPath, place.FullPath, StringComparison.OrdinalIgnoreCase))
                    .Select(f => new InspectorLocation(f.FullPath, DetailsText.PackFolderState(f, pdfs)))];
        }
        else
        {
            locations = [.. (await library.GetLocationsAsync(item.DocumentId))
                .Select((l, i) => new InspectorLocation(shelf?.Show(l.FullPath) ?? l.FullPath, LocationState(l), ShowsReprocess: i == 0, l.ExplorerPath,
                    IsMissing: l.State == FileLocationState.Missing && l.RootAvailability == SourceRootAvailability.Online, IsWeb: OnNoDisk(l.FullPath)))];
            // An adventure inside a file is in the file's copies; its file's details list them.
            if (!item.IsPart) copyList = await Task.Run(() => copies.GetAsync(item.EntryId));
            // Only a book that opens from the web library or connected storage, with no file of its own here, can be kept offline.
            if (webCopies is not null && locations.Any(l => l.IsWeb)
                && await library.GetSourceAsync(item.DocumentId) is { } source && webCopies.Holds(source, toRead: true))
                webSource = source;
        }
        var inspector = new InspectorViewModel(item, details, locations, copyList, images, metadata, queries, indexing, stages, copies, packs, elsewhere,
            files, prompts, shell, corrections, chosen, log, shelf, links);
        if (item.IsElsewhere && chosen is not null) inspector.HasChosenCover = await Task.Run(() => chosen.HasChosenAsync(item.EntryId));
        if (webSource is not null) await inspector.LoadOfflineAsync(webCopies!, webSource, keeper);
        await inspector.ReloadMetadataAsync(changed: false);
        await inspector.LoadPartsAsync(parts);
        if (sourceBooks is not null) await inspector.LoadSourceBooksAsync(sourceBooks);
        await inspector.LoadChaptersAsync(log);
        return inspector;
    }

    WebLibraryCopies? _webCopies;
    DocumentSource? _webSource;
    bool _showingKept;
    /// <summary>Why the book is kept for favorites or binders ("a favorite"), or null when it isn't.</summary>
    string? _keptBecause;

    /// <summary>The book opens from the web library or connected storage, with no file of its own here: it can be kept on this PC to read without a connection.</summary>
    public bool CanKeepOffline => _webSource is not null;

    /// <summary>"Keep offline on this PC": downloads the book now and keeps it, or lets it go with the other downloads.</summary>
    [ObservableProperty]
    public partial bool IsKeptOffline { get; set; }

    /// <summary>Whether the book's copy is on this PC, and for how long.</summary>
    [ObservableProperty]
    public partial string? OfflineText { get; private set; }

    /// <summary>A download for Keep offline is running; the box waits for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeKeptOffline))]
    public partial bool IsKeepingOffline { get; private set; }

    /// <summary>Kept for being a favorite or in a binder, the box stays ticked until neither is so.</summary>
    public bool CanChangeKeptOffline => !IsKeepingOffline && _keptBecause is null;

    async Task LoadOfflineAsync(WebLibraryCopies copies, DocumentSource source, OfflineKeeper? keeper)
    {
        (_webCopies, _webSource) = (copies, source);
        _keptBecause = keeper?.WhyKept(source.ContentHash) is { Length: > 0 } why && await copies.IsPreparedAsync(source.ContentHash) ? why : null;
        OnPropertyChanged(nameof(CanChangeKeptOffline));
        ShowKept(_keptBecause is not null || await copies.IsKeptAsync(source.ContentHash));
        OnPropertyChanged(nameof(CanKeepOffline));
    }

    partial void OnIsKeptOfflineChanged(bool value)
    {
        if (!_showingKept) KeepOfflineAsync(value).FireAndForget();
    }

    async Task KeepOfflineAsync(bool keep)
    {
        if (_webCopies is not { } copies || _webSource is not { } source) return;
        IsKeepingOffline = true;
        if (keep) OfflineText = "Downloading to this PC…";
        try
        {
            await Task.Run(() => copies.KeepAsync(source, keep));
            ShowKept(keep);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowKept(!keep);
            OfflineText = $"It couldn't be downloaded. {ex.Message}";
        }
        finally
        {
            IsKeepingOffline = false;
        }
    }

    void ShowKept(bool kept)
    {
        _showingKept = true;
        IsKeptOffline = kept;
        _showingKept = false;
        OfflineText = _keptBecause is { } why
            ? _webCopies!.Has(_webSource!.ContentHash) ? $"Kept on this PC because it's {why}, so it opens without a connection."
                : $"Kept on this PC because it's {why}; it's downloading in the background."
            : kept ? "Kept on this PC, so it opens without a connection."
            : _webCopies!.Has(_webSource!.ContentHash) ? "Downloaded to this PC for now. It's let go when the room for downloads is needed."
            : WebLibraryPaths.IsWebPath(_webSource.FullPath) ? "Downloaded from bibliotaph.munkyc.dev when you open it."
            : "Downloaded from your storage when you open it.";
    }

    /// <summary>
    /// Reads the file again: pages, text, cover and hints from names, and OCR of the pages that need it. Everything
    /// the user added stays. It also serves as a retry for a stage that failed or is blocked.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReprocess))]
    Task Reprocess() => StartReprocessAsync(ocrEveryPage: false);

    /// <summary>Reprocess, with every page read by OCR, for a weak text layer that passes the garbage check. Asks first.</summary>
    [RelayCommand(CanExecute = nameof(CanReprocess))]
    async Task ReprocessWithOcr()
    {
        if (PageCount == 0 || !Services.ReprocessPrompt.ConfirmOcrEveryPage(_prompts, Title, PageCount)) return;
        await StartReprocessAsync(ocrEveryPage: true);
    }

    async Task StartReprocessAsync(bool ocrEveryPage)
    {
        if (await Task.Run(() => _indexing.ReprocessAsync(Item.DocumentId, ocrEveryPage))) IsReprocessing = true;
        await RefreshAsync();
    }

    /// <summary>
    /// Reads again how far the book's processing has got, as each indexing refresh does, so the processing list and
    /// the Reprocess button follow its stages. A call made while one is reading runs again once it is done.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var wasProcessing = IsReprocessing;
                var details = await Task.Run(() => _queries.GetDetailsAsync(Item.EntryId));
                ShowProcessing(details?.Entry ?? Item.Entry, details);
                // Hints from names may have changed; a field being edited is left alone.
                if (wasProcessing && !IsReprocessing && !Fields.Any(f => f.IsEditing)) await ReloadMetadataAsync(changed: false);
            }
            while (_refreshAgain);
        }
        finally
        {
            _refreshing = false;
        }
    }

    void ShowProcessing(LibraryEntry entry, DocumentDetails? details)
    {
        var facts = BuildFacts(entry, details);
        if (!facts.SequenceEqual(Facts)) Facts = facts;
        // A pack's processing is its images', each read like any image.
        IReadOnlyList<InspectorStage> stages = details is null || entry.IsPack
            ? []
            : [.. details.Stages.Select(s => new InspectorStage(_stages.Find(s.Stage)?.Names.Label ?? s.Stage.ToString(), StatusText(s)))];
        if (!stages.SequenceEqual(Stages)) Stages = stages;
        IsReprocessing = DetailsText.IsReprocessing(entry, details);
        PageCount = SourceFormats.HasPages(entry.Format) ? entry.PageCount ?? 0 : 0;
    }

    /// <summary>
    /// Opens File Explorer with the file, or the ZIP it is in, selected; for a missing file, the folder it was last in,
    /// or the nearest one above it still there. Explorer only shows it; nothing is changed.
    /// </summary>
    [RelayCommand]
    void ShowInExplorer(InspectorLocation location)
    {
        var path = location.ExplorerPath ?? location.Path;
        if (!location.IsMissing)
        {
            _shell.ShowInFolder(path);
            return;
        }
        var folder = System.IO.Path.GetDirectoryName(path);
        while (folder is not null && !System.IO.Directory.Exists(folder)) folder = System.IO.Path.GetDirectoryName(folder);
        if (folder is not null) _shell.OpenFolder(folder);
    }

    static List<InspectorFact> BuildFacts(LibraryEntry entry, DocumentDetails? details) =>
        [.. DetailsText.Facts(entry, details).Select(f => new InspectorFact(f.Label, f.Value))];

    static string LocationState(DocumentLocation location) => DetailsText.LocationState(location);

    static string StatusText(StageState stage) => DetailsText.Progress(stage);
}

/// <summary>A collection the book in the details was added to: its chip opens it, and its × takes the book out.</summary>
public sealed record CollectionChip(long Id, string Name, string Path);
