using System.Collections.ObjectModel;
using System.Globalization;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Catalog;
using Bibliotaph.Core;
using Bibliotaph.Index;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Bibliotaph.Presentation.ViewModels;

/// <summary>A library folder, with what it holds and how much of it is searchable. Updated in place as indexing runs.</summary>
public sealed partial class LibraryFolderItem(long id, string path, bool isWeb = false) : ObservableObject
{
    public long Id { get; } = id;

    /// <summary>Where the folder is; it changes when the folder is pointed to its new place.</summary>
    [ObservableProperty]
    public partial string Path { get; set; } = path;

    /// <summary>A folder in the web library, read through bibliotaph.munkyc.dev rather than from a disk here.</summary>
    public bool IsWeb { get; } = isWeb;

    /// <summary>The folder can't be read right now, so it offers Point to its new place.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPointToNewPlace))]
    public partial bool IsOffline { get; set; }

    /// <summary>A web library folder moves on the web, and comes back here with its list of files.</summary>
    public bool CanPointToNewPlace => IsOffline && !IsWeb;

    /// <summary>Why the folder picked as its new place wasn't taken; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string Problem { get; set; } = "";

    public bool HasProblem => Problem.Length > 0;

    [ObservableProperty]
    public partial string Detail { get; set; } = "";
}

/// <summary>A folder the user picked, shown with what it holds before it joins the library.</summary>
public sealed partial class PendingFolder(string path, string? shown = null) : ObservableObject
{
    public string Path { get; } = path;

    /// <summary>Where it is as the user knows it: a Windows path as it is, a folder in storage by its account and folders.</summary>
    public string Shown { get; } = shown ?? path;

    [ObservableProperty]
    public partial string Detail { get; set; } = "Looking at what's inside…";

    [ObservableProperty]
    public partial bool CanAdd { get; set; }
}

/// <summary>
/// A folder rule the user answered in Needs review: "Fey Court → system Pathfinder", switched on or off here as a
/// folder label is.
/// </summary>
public sealed partial class FolderRuleItem(FolderRuleInfo rule, string meaning, Func<FolderRuleItem, bool, Task> setEnabled) : ObservableObject
{
    public FolderRuleInfo Rule { get; } = rule;

    public string Folder => FolderRuleText.FolderName(Rule);

    /// <summary>"system Pathfinder 2e".</summary>
    public string Meaning { get; } = meaning;

    public string Detail { get; } = FolderRuleText.FullPath(rule);

    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = rule.State == FolderRuleState.On;

    partial void OnIsEnabledChanged(bool value) => _ = setEnabled(this, value);
}

/// <summary>
/// Settings > Library: the folders Bibliotaph reads from and what each holds, adding them after a preview, looking for
/// changes, and the folder rules answered in Needs review. Removing a folder keeps its catalog rows and the user's work.
/// </summary>
public sealed partial class LibrarySectionViewModel(
    SourceRootStore roots, LibraryStore library, IndexQueries queries, IndexingService indexing, LibraryActivity activity,
    LibraryFolders folders, FolderRules rules, VocabularyStore vocabularies, IFilePicker files, WebShelfCache shelf,
    StorageAccountsViewModel storage, Bibliotaph.Storage.Desktop.PcDrives drives, WebShelfSync webShelf, ILogger<LibrarySectionViewModel> log)
    : SettingsSectionViewModel
{
    public override SettingsSection Section => SettingsSection.Library;
    public override string Label => "Library";

    public ObservableCollection<LibraryFolderItem> Folders { get; } = [];

    public ObservableCollection<PendingFolder> Pending { get; } = [];

    /// <summary>The storage connected on this PC, above the folders, as the web has it.</summary>
    public StorageAccountsViewModel Storage { get; } = storage;

    /// <summary>The picker for a folder in connected storage, while it's open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPicking))]
    public partial StorageFolderPickerViewModel? Picker { get; set; }

    public bool IsPicking => Picker is not null;

    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    /// <summary>The folder rules the user answered in Needs review, each with its switch.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnsweredRules))]
    public partial IReadOnlyList<FolderRuleItem> AnsweredRules { get; set; } = [];

    public bool HasAnsweredRules => AnsweredRules.Count > 0;

    static readonly TimeSpan FolderRefresh = TimeSpan.FromSeconds(3);
    DateTime _foldersRefreshed;
    bool _refreshingFolders;

    public override async Task LoadAsync()
    {
        activity.Refreshed -= OnActivityRefreshed;
        activity.Refreshed += OnActivityRefreshed;
        Storage.Changed -= OnStorageChanged;
        Storage.Changed += OnStorageChanged;
        await Storage.LoadAsync();
        AddFromStorageCommand.NotifyCanExecuteChanged();
        await RefreshFoldersAsync();
        await LoadFolderRulesAsync();
        if (folders.TakePickRequest()) await AddFolder();
        if (folders.TakeStoragePickRequest()) AddFromStorage();
    }

    async void OnStorageChanged(object? sender, EventArgs e)
    {
        AddFromStorageCommand.NotifyCanExecuteChanged();
        await RefreshFoldersAsync();
    }

    async Task LoadFolderRulesAsync()
    {
        try
        {
            var answered = await Task.Run(() => rules.GetAnsweredAsync());
            var vocabulary = await Task.Run(() => vocabularies.GetAsync());
            AnsweredRules = [.. answered.Select(r => new FolderRuleItem(r, FolderRuleText.Describe(r, vocabulary), SetFolderRuleEnabledAsync))];
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Listing folder rules failed");
        }
    }

    /// <summary>
    /// Switching a rule re-reads the hints of the files in its folder. Switching one on switches off another rule
    /// there for the same one-value field, so the list is read again.
    /// </summary>
    async Task SetFolderRuleEnabledAsync(FolderRuleItem item, bool enabled)
    {
        try
        {
            await Task.Run(() => rules.SetAsync(item.Rule, enabled));
            await LoadFolderRulesAsync();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Switching folder rule {RuleId} failed", item.Rule.Id);
        }
    }

    public override void Unload()
    {
        activity.Refreshed -= OnActivityRefreshed;
        Storage.Changed -= OnStorageChanged;
        Storage.Leave();
    }

    async void OnActivityRefreshed(object? sender, EventArgs e)
    {
        // Activity refreshes often while indexing runs; per-folder counts needn't keep up with it.
        if (DateTime.UtcNow - _foldersRefreshed >= FolderRefresh) await RefreshFoldersAsync();
    }

    /// <summary>Brings the folder cards up to date in place, so a refresh doesn't take focus or scroll away.</summary>
    async Task RefreshFoldersAsync()
    {
        if (_refreshingFolders) return;
        _refreshingFolders = true;
        try
        {
            _foldersRefreshed = DateTime.UtcNow;
            var scans = indexing.Scans.ToDictionary(s => s.RootId);
            var current = await roots.ListAsync();
            foreach (var gone in Folders.Where(f => current.All(r => r.Id != f.Id)).ToList()) Folders.Remove(gone);
            for (var i = 0; i < current.Count; i++)
            {
                var root = current[i];
                var item = Folders.FirstOrDefault(f => f.Id == root.Id);
                if (item is null)
                    Folders.Insert(Math.Min(i, Folders.Count), item = new LibraryFolderItem(root.Id, shelf.Show(root.Path),
                        WebLibraryPaths.IsWebPath(root.Path) || Bibliotaph.Storage.StoragePath.IsStoragePath(root.Path)));
                var ids = await library.GetVisibleEntryIdsAsync(root.Id);
                var searchable = await queries.CountSearchableAsync(ids);
                item.Path = shelf.Show(root.Path);
                // Availability is kept in the catalog, so a folder offline before a restart says so before it is scanned again.
                item.IsOffline = root.Availability == SourceRootAvailability.Offline;
                item.Detail = Describe(root.AddedUtc, item.IsOffline, scans.GetValueOrDefault(root.Id), searchable, ids.Count);
            }
            HasFolders = Folders.Count > 0;
        }
        finally
        {
            _refreshingFolders = false;
        }
    }

    static string Describe(DateTime addedUtc, bool offline, RootScan? scan, long searchable, int documents)
    {
        var added = addedUtc.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
        if (offline || scan is { Reachable: false })
        {
            var why = scan?.Offline switch
            {
                OfflineReason.DifferentDisk => "Its drive holds a different disk right now.",
                OfflineReason.LooksEmpty => "It looks empty right now, so nothing in it is marked missing.",
                _ => "Can't be reached right now.",
            };
            return $"Added {added} · {why} Its books stay in your library.";
        }
        if (scan is null) return $"Added {added} · Waiting to be looked at";
        var state = documents == 0 ? "" : searchable >= documents ? "Up to date · " : $"{searchable:N0} of {documents:N0} searchable · ";
        return $"Added {added} · {state}{DescribeContents(scan.Summary!)}";
    }

    /// <summary>"488 PDFs, 12 e-books, 120 images, 24 audio files, 3 ZIPs · 30 online-only (12.4 GB to download) · 15 other files ignored".</summary>
    static string DescribeContents(ScanSummary summary)
    {
        var pdfs = summary.ByFormat.GetValueOrDefault(SourceFormats.Pdf);
        var ebooks = SourceFormats.Ebooks.Sum(f => summary.ByFormat.GetValueOrDefault(f));
        var audio = SourceFormats.Audio.Sum(f => summary.ByFormat.GetValueOrDefault(f));
        var images = summary.Indexable - pdfs - ebooks - audio;
        var parts = new List<string>
        {
            summary.Indexable + summary.Archives == 0 ? "No PDFs, e-books, images or audio"
                : string.Join(", ", new[] { Count(pdfs, "PDF", "PDFs"), Count(ebooks, "e-book", "e-books"), Count(images, "image", "images"), Count(audio, "audio file", "audio files"), Count(summary.Archives, "ZIP", "ZIPs") }
                    .Where(p => p.Length > 0)),
        };
        if (summary.OnlineOnly > 0) parts.Add($"{summary.OnlineOnly:N0} online-only ({LibraryActivity.Size(summary.OnlineOnlyBytes)} to download)");
        if (summary.Unsupported > 0) parts.Add($"{Count(summary.Unsupported, "other file", "other files")} ignored");
        if (summary.Inaccessible.Count > 0) parts.Add($"{Count(summary.Inaccessible.Count, "folder", "folders")} couldn't be opened");
        return string.Join(" · ", parts);
    }

    static string Count(long count, string one, string many) =>
        count == 0 ? "" : $"{count.ToString("N0", CultureInfo.CurrentCulture)} {LibraryActivity.Plural(count, one, many)}";

    [RelayCommand]
    async Task AddFolder()
    {
        foreach (var path in files.PickFolders("Add folders to your library"))
        {
            if (Pending.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
            var pending = new PendingFolder(path);
            Pending.Add(pending);
            var preview = await indexing.PreviewAsync(path);
            if (preview is null)
            {
                pending.Detail = "This folder can't be opened.";
                continue;
            }
            pending.Detail = DescribeContents(preview.Summary)
                + (preview.Summary.OnlineOnly > 0 ? ". Online-only files download as they are indexed; local files go first." : "");
            pending.CanAdd = true;
        }
    }

    bool CanAddFromStorage() => Storage.HasAccounts;

    /// <summary>Add from storage: the picker for a folder in storage connected on this PC, then the same preview as any folder.</summary>
    [RelayCommand(CanExecute = nameof(CanAddFromStorage))]
    void AddFromStorage()
    {
        if (!Storage.HasAccounts) return;
        Picker = new StorageFolderPickerViewModel([.. Storage.Accounts], drives, path =>
        {
            Picker = null;
            _ = PreviewAsync(path, shelf.Show(path));
        }, () => Picker = null, log);
        Picker.Start();
    }

    async Task PreviewAsync(string path, string shown)
    {
        if (Pending.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        var pending = new PendingFolder(path, shown);
        Pending.Add(pending);
        var preview = await Task.Run(() => indexing.PreviewAsync(path));
        if (preview is null)
        {
            pending.Detail = "This folder can't be opened.";
            return;
        }
        pending.Detail = $"{DescribeContents(preview.Summary)}. Each book is downloaded to be read, then its copy deleted.";
        pending.CanAdd = true;
    }

    [RelayCommand]
    async Task ConfirmAdd(PendingFolder pending)
    {
        Pending.Remove(pending);
        var root = await roots.AddAsync(pending.Path);
        if (Bibliotaph.Storage.StoragePath.IsStoragePath(root.Path)) ReadDirectlyAfterScanAsync(root.Id).FireAndForget();
        else indexing.RequestScan(root.Id);
        await RefreshFoldersAsync();
    }

    /// <summary>
    /// The web library's copy of a storage folder this PC now reads itself is left out once the PC's own has been
    /// looked through, so its books aren't missing in between.
    /// </summary>
    async Task ReadDirectlyAfterScanAsync(long rootId)
    {
        try
        {
            await indexing.ScanNowAsync([rootId]);
            await webShelf.ReapplyAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Looking through library folder {RootId} failed", rootId);
        }
    }

    /// <summary>
    /// Point to its new place, for a folder that moved for good: picked with the folder picker, then every book in it,
    /// and everything done with them, follows without its files being read again.
    /// </summary>
    [RelayCommand]
    async Task PointToNewPlace(LibraryFolderItem folder)
    {
        if (files.PickFolder($"Where is {System.IO.Path.GetFileName(folder.Path)} now?") is not { } path) return;
        try
        {
            folder.Problem = await indexing.RelocateRootAsync(folder.Id, path) switch
            {
                RootRelocation.NotFound => "That folder can't be opened.",
                RootRelocation.Overlaps => "That folder is another library folder, is inside one, or holds one.",
                RootRelocation.WasRemoved => "That folder was a library folder of its own before. Add a folder brings it back.",
                _ => "",
            };
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Pointing library folder {RootId} to its new place failed", folder.Id);
            folder.Problem = "That didn't work. Try again.";
        }
        await RefreshFoldersAsync();
    }

    [RelayCommand]
    void CancelAdd(PendingFolder pending) => Pending.Remove(pending);

    [RelayCommand]
    async Task Remove(LibraryFolderItem folder)
    {
        await roots.RemoveAsync(folder.Id);
        // A storage folder removed here brings back the web library's copy of it, if it has one.
        await webShelf.ReapplyAsync();
        await RefreshFoldersAsync();
        await LoadFolderRulesAsync();
    }

    [RelayCommand]
    void Rescan() => indexing.RequestScan();
}
