using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Bibliotaph.App.Controls;
using Bibliotaph.Catalog;
using Bibliotaph.Classification;
using Bibliotaph.Core;
using Bibliotaph.Core.Metadata;
using Bibliotaph.Core.Search;
using Bibliotaph.Index;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Presentation.ViewModels;
using Bibliotaph.Processing;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Bibliotaph.App.Services;

/// <summary>
/// <c>Bibliotaph.exe --smoke-test --data-root &lt;folder&gt; [--smoke-files &lt;folder&gt;]</c>: opens the real window,
/// visits every route and every section of Settings in light and dark, fills a small made-up library and browses and
/// searches it in both themes, then exits 0, or 1 on any exception or binding error. With <c>--smoke-files</c>
/// (tests/fixtures/smoke), it also opens a real PDF from a search hit and reads it, and opens an image. CI runs it on
/// Windows so a broken resource or template fails the build instead of the first launch. It is not a substitute for
/// looking.
/// </summary>
static partial class SmokeTest
{
    public static async Task<int> RunAsync(IServiceProvider services, Window window, string? smokeFiles)
    {
        var bindingErrors = new BindingErrorListener();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        var navigation = services.GetRequiredService<INavigationService>();
        // Online readers and the in-app browser open only the made-up pages here, never a real site.
        services.GetRequiredService<OnlineBrowsers>().OnlyFiles = true;
        var failed = new List<string>();

        // A failed check is logged and the rest still run, so one CI round shows every broken check, not just the
        // first. The window is put back first: pop-outs and popups closed, navigation back at the start.
        async Task Check(string name, Func<Task> check)
        {
            try
            {
                await check();
                Log.Information("Smoke test: {Check}", name);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Smoke test failed: {Check}", name);
                failed.Add(name);
                services.GetRequiredService<ReaderWindows>().CloseAll();
                foreach (var other in Application.Current.Windows.OfType<Window>().Where(w => w != window).ToList()) other.Close();
                while (navigation.GoBack()) await Settle(window);
            }
        }

        try
        {
            if (window.Icon is null) throw new InvalidOperationException("The main window has no icon.");
            // Covers are encoded on indexing threads, so check the codec off the UI thread.
            await Task.Run(CheckImageCodec);
            await Check("the first-run tour on Home, at Add a folder, and skipped for good", () => ShowFirstRunTourAsync(services, window));
            var theme = services.GetRequiredService<ThemeService>();
            foreach (var preference in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                await theme.SetPreferenceAsync(preference);
                // Accessibility is audited in the first theme only: names, sizes and Tab order don't change with colour.
                var audit = preference == ThemePreference.Light;
                foreach (var route in Enum.GetValues<Route>())
                {
                    navigation.NavigateTo(route);
                    await Settle(window);
                    if (navigation.Current is SettingsViewModel settings) await ShowEachSectionAsync(window, settings, audit ? "with no books" : null);
                    else if (audit) await AuditAsync(window, $"{route} with no books");
                    Log.Information("Smoke test: {Route} rendered in {Theme}", route, preference);
                }
                while (navigation.GoBack()) await Settle(window);
            }

            await Check("the sidebar status opened Settings > Processing", () => OpenProcessingFromStatusAsync(services, window));
            await Check("a long sidebar status kept inside the sidebar, at most two lines", () => ShowLongStatusAsync(window));
            await Check("the password dialog's Make its text searchable tick, on to start with and locked on by Remember", () => ShowPasswordDialogAsync(window));
            await Check("an update ready to apply shown in the sidebar, never clicked", () => ShowUpdateReadyAsync(services, window));
            await Check("Settings > Start over listed only with --dev", () => ShowStartOverOnlyWithDevAsync(services, window));
            await Check("the About popup's licence for every package that ships", () => ShowPackageLicencesAsync(window));

            // Every later check needs the library, so a failure here ends the run.
            await SeedLibraryAsync(services);
            (long Pdf, long Image)? real = smokeFiles is null ? null : await SeedRealFilesAsync(services, smokeFiles);
            var books = real is null ? 5 : 7;
            foreach (var preference in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                await theme.SetPreferenceAsync(preference);
                await Check($"library browsed and searched in {preference}", () => BrowseLibraryAsync(services, window, books));
                await Check($"a book's copies in {preference}", () => ShowCopiesAsync(window, services, books));
                await Check($"a search built from the search guide in {preference}", () => UseSearchGuideAsync(services, window, books));
                await Check($"Needs review and the vocabulary worked through in {preference}",
                    () => ReviewAsync(services, window, decide: preference == ThemePreference.Light));
                await Check($"Settings worked through with a library in {preference}", () => ShowSettingsAsync(services, window));
                await Check($"the About popup in {preference}", () => ShowAboutAsync(services, window));
                await Check($"Settings > AI, built in and with no model server, in {preference}", () => ShowAiSettingsAsync(services, window));
                await Check($"Settings > AI's Scan whole books switch in {preference}", () => ToggleScanWholeBooksAsync(services, window));
                await Check($"the AI reading page during a stand-in reading in {preference}", () => ShowAiReadingAsync(services, window));
                if (real is not { } files) continue;
                await Check($"a PDF read in {preference}", () => ReadBookAsync(services, window, files.Pdf));
                await Check($"a PDF popped out in {preference}", () => PopOutAsync(services, window, files.Pdf));
                await Check($"an image viewed in {preference}", () => ViewImageAsync(services, window, files.Image));
            }
            await Check("a suggestion's book opened in a window beside Needs review at its evidence's page, the same window showing the next card's book, and a new one once it was closed",
                () => OpenReviewInWindowAsync(services, window));
            await Check("every route drawn in the Windows contrast theme's colours", () => ShowContrastAsync(services, window));
            await Check("the Keyboard shortcuts popup, from Ctrl+/ and from the Settings link", () => ShowShortcutsAsync(services, window));
            await Check("the sidebar collapsed to its icons and expanded again", () => CollapseSidebarAsync(window));
            await Check("the tour shown again from Settings > Preferences, every step of its Books chapter with a spotlight, Back, and Done",
                () => ReplayTourAsync(services, window));
            await Check("Ask with AI off saying it needs AI, its link to Settings > AI, and the search box searching as before",
                () => PlainSearchWithoutAiAsync(services, window, books));
            await Check("a book marked a favorite, shown in Favorites, found by favorite:yes and unmarked", () => UseFavoritesAsync(services, window, books));
            await Check("the Summary page opened from Home, its books, a folder's bar and the books not opened yet each opening the Library at them",
                () => ShowSummaryAsync(services, window, books));
            await Check("the Library's order picked for browsing and for a search, each kept on a new Library page and in the settings",
                () => RememberSortAsync(services, window, books));
            await Check("a collection made with a sub-collection, books added and found in it, pinned, renamed, deleted and brought back",
                () => UseCollectionsAsync(services, window, books));
            await Check("a search saved and pinned, unpinned and pinned again, updated with Undo, opened from Home, renamed from the sidebar, and deleted with Undo",
                () => UseSmartViewsAsync(services, window, books));
            await Check("a book pinned from its menu, unpinned in its details, pinned again and unpinned from the sidebar", () => UsePinsAsync(services, window, books));
            await Check("a book owned elsewhere added, found by where it is owned, given a D&D Beyond link it opens with its site's icon on its badge, given a cover of its own, removed and brought back with it, the cover removed, and one offered a file already in the library",
                () => AddElsewhereAsync(services, window, books));
            await Check("right-click > Catalogued wrong… opened the details with the guesses marked, Done without a change left a Needs review card whose Fix it opened them again, and the correction was offered to a look-alike, made with Change them and undone",
                () => CorrectBooksAsync(services, window, books));
            await Check("a folder of three books proposed as a collection in Needs review, made with Accept and undone",
                () => MakeFolderCollectionAsync(services, window, books));
            await Check("a download checked against the library, file by file, without adding it", () => CheckDownloadAsync(services, window, books, smokeFiles));
            await Check("an online library's page read in Bibliotaph's browser, previewed, imported with its links, and undone", () => ImportOnlineLibraryAsync(services, window, books));
            await Check("a book read online in the online reader, its note kept, popped out and brought back", () => ReadOnlineBookAsync(services, window));
            await Check("the model pilot in Settings > AI and its blind review page", () => RunPilotAsync(services, window));
            await Check("a new version's place that needs a look listed in Needs review, its page used from the card and undone, with a binder open in a window following it",
                () => ReviewRevisionAsync(services, window));
            await Check("a page note found a page on in the copy a book opens now, listed in the details at its page there",
                () => ListMovedPageNoteAsync(services, window));
            await Check("two cards ticked and joined as one book with Same book, opening the file chosen, and taken apart again with Undo",
                () => JoinAsOneBookAsync(services, window, books));
            if (real is { } reprocessed)
            {
                await Check("a PDF opened again where it was left, and listed on Home", () => ResumeBookAsync(services, window, reprocessed.Pdf));
                await Check("a book's note written in the details and found by search, and a page note added in the reader, deleted with Undo, listed in the details and found by search",
                    () => UseNotesAsync(services, window, reprocessed.Pdf));
                await Check("the reader's page thumbnails shown, drawn, marking the page in view and the page with a note, and going to a page by click and by Enter",
                    () => UseThumbnailStripAsync(services, window, reprocessed.Pdf));
                await Check("a session made, pages added from the reader, reordered, opened at their pages without moving the book's place, run, and deleted with Undo",
                    () => UseSessionPacksAsync(services, window, reprocessed.Pdf));
                await Check("a binder kept at hand listed under At hand, and one of its pages opened in a window from another binder's At hand",
                    () => UseAtHandBinderAsync(services, window, reprocessed.Pdf));
                await Check("a PDF reprocessed from its file and found throughout", () => ReprocessBookAsync(services, window, reprocessed.Pdf));
                await Check("a bookmark indexed as its own adventure from the reader: its card, its page found under it, read as the adventure, removed and brought back",
                    () => UsePartsAsync(services, window, reprocessed.Pdf));
                await Check("a proposal of a file's adventures in Needs review: Not split and Undo, edited, accepted as one card, undone, and kept as one book",
                    () => ReviewPartProposalAsync(services, window, reprocessed.Pdf));
                await Check("a PDF opened from Ask this book in its details and asked a question: the answer streamed with its citations checked and opening the page with the quotation marked, the page found by meaning on asking again, and Ask hidden with AI off",
                    () => AskBookAsync(services, window, reprocessed.Pdf));
                await Check("a question to the whole library from Ask in the top bar, answered with a citation naming the book and page that opens the book at that page",
                    () => AskLibraryAsync(services, window, reprocessed.Pdf));
                await Check("a PDF inside a ZIP indexed, read and shown in the inspector", () => ReadZippedBookAsync(services, window, smokeFiles!));
                await Check("an EPUB indexed and read in the e-book reader: Find, the page box, the contents and zoom", () => ReadEbookAsync(services, window));
                await Check("a Kindle book (AZW3) indexed and read in the e-book reader: Find and the contents", () => ReadKindleBookAsync(services, window));
                await Check("a binder's next page in another book opened ahead of time with its page drawn, and shown from it by Next",
                    () => ReadAheadAcrossBooksAsync(services, window, reprocessed.Pdf));
                await Check("a ZIP of images packed, stepped through, split, packed again and found by an image's name", () => UsePackAsync(services, window));
                await Check("a smaller ZIP of images proposed in Needs review, packed, undone and kept separate", () => ProposePackAsync(services, window));
                await Check("two images kept separate made a pack with Pack together, a third added, the pack merged into the tokens' pack, and Undo",
                    () => PackTogetherAsync(services, window));
                await Check("a PDF and an image made a pack of files with Pack together, the PDF's page found under the pack, and split into separate files",
                    () => PackFilesTogetherAsync(services, window));
                await Check("a locked PDF and one with DRM marked on their cards, in their details and in Needs review; the protected one opened in another app; the locked one unlocked without Remember, Copy off, and searchable",
                    () => UseProtectedBooksAsync(services, window));
                await Check("a book's text forgotten from its card's menu, no longer found, and read again", () => ForgetAndReadAgainAsync(services, window));
                await Check("a remembered password listed in Settings > Passwords and forgotten there", () => ForgetPasswordAsync(services, window));
                await Check("Settings > Devices offering Connect on a PC not connected", () => ShowDevicesAsync(services, window));
                await Check("a connected PC listing the web library's book and finding it by search without downloading it, downloading it to open, keeping it offline, and letting its folder go on Disconnect",
                    () => ShowWebLibraryBooksAsync(services, window));
                await Check("WebDAV connected in Settings > Library, a folder in it picked from the Library's Add menu and added, its book downloaded, read and found by search, opened and kept offline, then removed and disconnected",
                    () => ConnectStorageAsync(services, window));
                await Check("an index page with no links of its own: its printed page numbers followed as links, with Back",
                    () => FollowPrintedPageNumbersAsync(services, window));
            }
            await Check("a backup saved from Settings > Backup and read back for restoring, its missing folder offered a new place, then cancelled",
                () => BackUpAndPreviewRestoreAsync(services, window));
            await Check("a store's download saved by the in-app browser into a downloads folder inside the library, listed in its window and read into the library, after a folder outside the library was refused",
                () => DownloadFromStoreAsync(services, window));
            // Last: the made-up library's books can't be read once its folder is found offline.
            await Check("a library folder that can't be reached: its books marked Offline, one opened to a prompt to plug in its drive, the sidebar and its Settings card saying so",
                () => ShowOfflineFolderAsync(services, window));
            await Check("every page and dialog visited names its controls, keeps them whole at the minimum window size and reaches them with Tab",
                ReportAccessibilityAsync);
            await theme.SetPreferenceAsync(ThemePreference.System);
            await Settle(window);
            if (Application.Current.Windows.Count != 1 || services.GetRequiredService<ReaderWindows>().Windows.Count > 0)
                throw new InvalidOperationException($"The smoke test left {Application.Current.Windows.Count - 1} other windows open.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Smoke test failed");
            return 1;
        }
        finally
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors);
            // A failed run leaves no pop-out behind either.
            services.GetRequiredService<ReaderWindows>().CloseAll();
        }

        if (bindingErrors.Errors.Count > 0)
        {
            foreach (var error in bindingErrors.Errors) Log.Error("Smoke test binding error: {Error}", error);
            return 1;
        }
        if (failed.Count > 0)
        {
            Log.Error("Smoke test failed {Count} checks: {Checks}", failed.Count, string.Join("; ", failed));
            return 1;
        }
        Log.Information("Smoke test passed");
        return 0;
    }

    /// <summary>
    /// A made-up library written straight to the catalog and index, so the Library has covers, a list, results and
    /// an inspector to draw. Its folder doesn't exist and indexing is paused, so nothing tries to read the files.
    /// </summary>
    static async Task SeedLibraryAsync(IServiceProvider services)
    {
        var indexing = services.GetRequiredService<IJobControl>();
        indexing.Pause(Lane.Index);
        indexing.Pause(Lane.Ocr);
        var root = await services.GetRequiredService<SourceRootStore>()
            .AddAsync(System.IO.Path.Combine(services.GetRequiredService<AppPaths>().Root, "smoke-library"));
        var library = services.GetRequiredService<LibraryStore>();
        var index = services.GetRequiredService<IndexStore>();
        (string Path, string Title, string[] Pages)[] books =
        [
            ("Setting/Gazetteer of the Marches.pdf", "Gazetteer of the Marches", ["Contents", "The red dragon sleeps beneath the mill.", "Goblins raid the tavern."]),
            ("Monsters/Dragon Lairs.pdf", "Dragon Lairs", ["A lich keeps a tavern ledger.", "Red dragon lair maps."]),
            ("D&D 5e/Adventures/Haunted Inn.pdf", "Haunted Inn", ["The inn is haunted; a secret door hides behind the bar."]),
            ("Handouts/Tavern Map.png", "Tavern Map", []),
            ("Scans/IMG_0042.pdf", "IMG_0042", ["A handout scanned from a box set."]),
        ];
        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // The scanner reports paths with the platform's separator.
        static string Relative(string path) => path.Replace('/', System.IO.Path.DirectorySeparatorChar);
        await library.ReconcileRootAsync(root.Id, [.. books.Select(b => new ScannedFile(Relative(b.Path), 1000, modified, false))]);
        var files = await library.NextUnhashedAsync(books.Length, includeOnlineOnly: true);
        var documents = new List<long>();
        var hashes = new Dictionary<long, string>();
        foreach (var file in files)
        {
            var book = books.Single(b => file.FullPath.EndsWith(Relative(b.Path), StringComparison.Ordinal));
            // Digits, so the made-up books never share a hash with the real fixtures (e and f).
            var hash = ContentHash.Parse(new string((char)('1' + Array.IndexOf(books, book)), ContentHash.HexLength));
            var (documentId, _) = await library.AttachHashAsync(file, hash) ?? throw new InvalidOperationException("A made-up file didn't attach.");
            documents.Add(documentId);
            hashes[documentId] = hash.Hex;
            var isImage = file.Format != SourceFormats.Pdf;
            await index.UpsertDocumentAsync(
                new DocRow
                {
                    DocumentId = documentId,
                    ContentHash = hash.Hex,
                    Format = file.Format,
                    DisplayTitle = book.Title,
                    PageCount = isImage ? null : book.Pages.Length,
                    WidthPx = isImage ? 1600 : null,
                    HeightPx = isImage ? 1200 : null,
                    FolderHint = System.IO.Path.GetDirectoryName(Relative(book.Path)),
                },
                [.. book.Pages.Select((_, i) => new PageRow(i, (i + 1).ToString(CultureInfo.InvariantCulture), 612, 792))], []);
            if (!isImage) await index.SetPageTextAsync(documentId, [.. book.Pages.Select((text, i) => new PageTextRow(i, text, "pdf", 1, false))]);
        }
        // Indexing is paused, so the hints from folder and file names are read here.
        var hints = services.GetRequiredService<MetadataHints>();
        foreach (var documentId in documents) await hints.ApplyAsync(documentId);

        // Something for Needs review besides the scan's missing title: a classifier that disagrees with a folder name,
        // and a type the vocabulary doesn't know yet.
        var metadata = services.GetRequiredService<MetadataStore>();
        var titles = await Task.WhenAll(documents.Select(async id => (Id: id, Title: await services.GetRequiredService<IndexQueries>().GetTitleAsync(id))));
        var lairs = titles.Single(t => t.Title == "Dragon Lairs").Id;
        var gazetteer = titles.Single(t => t.Title == "Gazetteer of the Marches").Id;
        var entries = await services.GetRequiredService<EntryStore>().GetEntriesAsync([lairs, gazetteer]);
        var (lairsEntry, gazetteerEntry) = (entries[lairs].EntryId, entries[gazetteer].EntryId);
        await metadata.AddSuggestionsAsync(lairsEntry, hashes[lairs],
            [new MetadataProposal(MetadataFields.Types, "rulebook", AssertionOrigin.Ai, "the rules for lairs", [1])]);
        var (heist, _) = await services.GetRequiredService<VocabularyStore>().ProposeTermAsync("type", "Heist kit");
        await metadata.AddSuggestionsAsync(gazetteerEntry, hashes[gazetteer],
            [new MetadataProposal(MetadataFields.Types, heist.Key, AssertionOrigin.Ai, "everything a heist needs")]);
        // A model has read the lairs, so its cover has the AI spark and the filter offers "Read by AI".
        await services.GetRequiredService<ClassificationStore>().RecordAsync(new RunRecord(lairsEntry, hashes[lairs], "ollama", "smoke-model",
            ClassifierPrompt.Version, ClassifierPrompt.SchemaVersion, [0], DateTime.UtcNow, ClassificationStore.Complete));
        await services.GetRequiredService<MetadataProjector>().ProjectAsync([lairsEntry, gazetteerEntry]);

        // A second file of the lairs in another folder, joined to its card as a copy, as Match joins one.
        const string BackupPath = "Backup/Dragon Lairs.pdf";
        var (_, lairsTitle, lairsPages) = books.Single(b => b.Title == "Dragon Lairs");
        await library.ReconcileRootAsync(root.Id, [.. books.Select(b => b.Path).Append(BackupPath).Select(p => new ScannedFile(Relative(p), 1000, modified, false))]);
        var backupFile = (await library.NextUnhashedAsync(1, includeOnlineOnly: true)).Single();
        var backupHash = ContentHash.Parse(new string((char)('1' + books.Length), ContentHash.HexLength));
        var (backup, _) = await library.AttachHashAsync(backupFile, backupHash) ?? throw new InvalidOperationException("The made-up copy didn't attach.");
        await index.UpsertDocumentAsync(
            new DocRow
            {
                DocumentId = backup,
                ContentHash = backupHash.Hex,
                Format = SourceFormats.Pdf,
                DisplayTitle = lairsTitle,
                PageCount = lairsPages.Length,
                FolderHint = "Backup",
            },
            [.. lairsPages.Select((_, i) => new PageRow(i, (i + 1).ToString(CultureInfo.InvariantCulture), 612, 792))], []);
        await index.SetPageTextAsync(backup, [.. lairsPages.Select((text, i) => new PageTextRow(i, text, "pdf", 1, false))]);
        await hints.ApplyAsync(backup);
        var entryStore = services.GetRequiredService<EntryStore>();
        var backupEntry = (await entryStore.GetEntryAsync(backup))!.EntryId;
        // The user had given the two cards different years, so the joined card has a "Copies disagree" card.
        await metadata.SetValuesAsync(lairsEntry, MetadataFields.Year, ["2019"]);
        await metadata.SetValuesAsync(backupEntry, MetadataFields.Year, ["2020"]);
        if (await entryStore.JoinAsCopyAsync(lairs, backup) is null) throw new InvalidOperationException("The made-up copy didn't join the lairs.");
        await services.GetRequiredService<MetadataProjector>().ProjectAsync([lairsEntry, backupEntry]);

        // And a "new version?" card, as Match proposes one for a file that shares most of a book's pages.
        var scan = titles.Single(t => t.Title == "IMG_0042").Id;
        var inn = titles.Single(t => t.Title == "Haunted Inn").Id;
        if (!await services.GetRequiredService<VersionStore>().ProposeAsync(scan, inn, VersionEvidence.SharedPages, 1, 1))
            throw new InvalidOperationException("The made-up new version wasn't proposed.");
    }

    /// <summary>
    /// Needs review's cards, the sidebar count, and Settings > Vocabulary. With <paramref name="decide"/>, it also
    /// accepts and undoes a conflict, rejects, undoes and adds a new term, types a title, narrows the page with Show, and
    /// splits One-shot out of Adventure; otherwise it only draws them (the decisions are made by then).
    /// </summary>
    static async Task ReviewAsync(IServiceProvider services, Window window, bool decide)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var activity = services.GetRequiredService<LibraryActivity>();
        activity.Invalidate();
        navigation.NavigateTo(Route.NeedsReview);
        var page = shell.CurrentPage as NeedsReviewViewModel ?? throw new InvalidOperationException("The Needs review route didn't open Needs review.");
        await WaitUntilAsync(window, () => !page.IsLoading && page.Cards.Count > 0, () => "Needs review shows no cards.");
        await AuditAsync(window, "Needs review with cards");
        if (decide)
        {
            var nav = shell.NavItems.Single(n => n.Route == Route.NeedsReview);
            await WaitUntilAsync(window, () => activity.SuggestionCount == page.Remaining && nav.Count == activity.ReviewCount.ToString("N0", CultureInfo.CurrentCulture),
                () => $"The sidebar says {nav.Count} need review ({activity.SuggestionCount} suggestions); the page says {page.Remaining}.");

            var conflict = page.Cards.OfType<ReviewCardViewModel>().FirstOrDefault(c => c is { Kind: ReviewKind.Conflict, Title: "Dragon Lairs" })
                ?? throw new InvalidOperationException("The classifier's disagreement with the Monsters folder isn't a card.");
            if (conflict is not { CurrentText: "Rulebook", ProposedText: "Bestiary", HasEvidence: true } || !conflict.CurrentSource.Contains("page 2", StringComparison.Ordinal))
                throw new InvalidOperationException($"The conflict card shows {conflict.CurrentText} ({conflict.CurrentSource}) against {conflict.ProposedText} ({conflict.Evidence}).");
            await conflict.AcceptCommand.ExecuteAsync(null);
            if (!conflict.IsDone) throw new InvalidOperationException("Accept didn't decide the card.");
            await conflict.UndoCommand.ExecuteAsync(null);
            if (conflict.IsDone) throw new InvalidOperationException("Undo didn't bring the card back.");
            await Settle(window);

            var term = page.Cards.OfType<TermCardViewModel>().FirstOrDefault(c => c.Label == "Heist kit")
                ?? throw new InvalidOperationException("The new type isn't a card.");
            await term.RejectCommand.ExecuteAsync(null);
            await term.UndoCommand.ExecuteAsync(null);
            await term.AddCommand.ExecuteAsync(null);
            if (!term.IsDone) throw new InvalidOperationException("Adding the new type didn't decide its card.");

            var title = page.Cards.OfType<ReviewCardViewModel>().FirstOrDefault(c => c.Kind == ReviewKind.MissingTitle)
                ?? throw new InvalidOperationException("The scan's file name isn't a missing-title card.");
            title.EditCommand.Execute(null);
            await Settle(window);
            title.EditText = "Box Set Handout";
            await title.SaveCommand.ExecuteAsync(null);
            if (!title.IsDone) throw new InvalidOperationException($"Typing a title didn't decide its card: {title.Problem}");

            // Copies that disagree: keep this card's year, then undo, so the card is drawn again in Dark.
            var years = page.Cards.OfType<ReviewCardViewModel>().FirstOrDefault(c => c is { Kind: ReviewKind.CopiesDisagree, Title: "Dragon Lairs" })
                ?? throw new InvalidOperationException("The lairs' two years aren't a Copies disagree card.");
            if (years is not { CurrentText: "2019", ProposedText: "2020", CurrentLabel: "This card", SuggestedLabel: "The other copy" })
                throw new InvalidOperationException($"The Copies disagree card shows {years.CurrentText} against {years.ProposedText}.");
            await Settle(window);
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == years.RejectCommand), "Keep this card's");
            await WaitUntilAsync(window, () => years.IsDone, () => "Keep this card's didn't decide the Copies disagree card.");
            await years.UndoCommand.ExecuteAsync(null);

            // A new version: make it current, then undo, which gives the scan its own card back.
            var version = page.Cards.OfType<VersionCardViewModel>().FirstOrDefault()
                ?? throw new InvalidOperationException("The made-up new version isn't a card.");
            // Whichever of the two files is newer is the one proposed, so the card names either book.
            if (!version.Heading.StartsWith("Looks like a new version of ", StringComparison.Ordinal) || version.Item.Version.Evidence != VersionEvidence.SharedPages)
                throw new InvalidOperationException($"The new version card says {version.Heading} ({version.Evidence}).");
            await Settle(window);
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == version.MakeCurrentCommand), "This file is current");
            await WaitUntilAsync(window, () => version.IsDone, () => "This file is current didn't decide the new version card.");
            await version.UndoCommand.ExecuteAsync(null);
            if (version.IsDone) throw new InvalidOperationException("Undo didn't bring the new version card back.");

            // Show narrows the page to one kind of card, decided ones included so their Undo stays, and Everything brings the rest back.
            var newTerms = page.ShowChoices.FirstOrDefault(c => c.Name == "New terms") ?? throw new InvalidOperationException("Needs review's Show menu has no New terms.");
            page.Show = newTerms;
            await Settle(window);
            if (!page.Cards.Contains(term) || !page.Cards.All(c => c is TermCardViewModel))
                throw new InvalidOperationException($"Show New terms shows {string.Join(", ", page.Cards.Select(c => c.GetType().Name).Distinct())}.");
            await AuditAsync(window, "Needs review showing new terms");
            page.Show = page.ShowChoices[0];
            await Settle(window);
            if (!page.Cards.Contains(version) || !page.Cards.Contains(conflict)) throw new InvalidOperationException("Show Everything didn't bring every card back.");
        }
        page.IsFilesTab = true;
        await Settle(window);
        await AuditAsync(window, "Needs review's Files tab");
        page.IsSuggestionsTab = true;
        await Settle(window);

        var vocabulary = (VocabularyViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Vocabulary)).Selected;
        await WaitUntilAsync(window, () => vocabulary.Terms.Any(t => t.Label == "Adventure"), () => "The vocabulary doesn't list Adventure.");
        if (decide)
        {
            vocabulary.NewTerm = "One-shot";
            await vocabulary.AddTermCommand.ExecuteAsync(null);
            if (vocabulary.AddNote?.Contains("Adventure", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"Adding One-shot said {vocabulary.AddProblem ?? vocabulary.AddNote}, not that it took a name from Adventure.");
            var oneShot = vocabulary.Terms.Single(t => t.Label == "One-shot");
            oneShot.NewAlias = "one shots";
            await oneShot.AddAliasCommand.ExecuteAsync(null);
            await WaitUntilAsync(window, () => vocabulary.Terms.Any(t => t is { Label: "One-shot", IsEditing: true, HasAliases: true }),
                () => "One-shot didn't get its other name.");
        }
        vocabulary.Terms.First().EditCommand.Execute(null);
        await Settle(window);
        await AuditAsync(window, "Settings > Vocabulary with a term open");
        if (decide)
        {
            // Your tags: one is added, listed and opened for editing, then deleted, so it guesses nothing later steps see.
            vocabulary.Vocabularies.Single(v => v.Key == VocabularyViewModel.TagsKey).IsSelected = true;
            vocabulary.NewTagName = "Smoke signals";
            vocabulary.NewTagWords = "owlbear, old mill";
            await vocabulary.AddTagCommand.ExecuteAsync(null);
            await WaitUntilAsync(window, () => vocabulary.Tags.Any(t => t.Name == "Smoke signals"),
                () => $"Adding a tag said {vocabulary.AddProblem ?? vocabulary.AddNote}, and it isn't listed.");
            var tag = vocabulary.Tags.Single(t => t.Name == "Smoke signals");
            tag.EditCommand.Execute(null);
            await Settle(window);
            await AuditAsync(window, "Settings > Vocabulary's tags with a tag open");
            await tag.DeleteCommand.ExecuteAsync(null);
            await WaitUntilAsync(window, () => vocabulary.Tags.All(t => t.Name != "Smoke signals"), () => "Deleting the tag left it listed.");
            vocabulary.Vocabularies[2].IsSelected = true;
            await Settle(window);
        }
        while (shell.CurrentPage is not LibraryViewModel && navigation.GoBack()) await Settle(window);
    }

    /// <summary>The Library in covers and as a list, both search tabs, a query with a problem, and the inspector.</summary>
    static async Task BrowseLibraryAsync(IServiceProvider services, Window window, int books)
    {
        var search = services.GetRequiredService<SearchState>();
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        var page = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        // Queries run off the UI thread, so an idle dispatcher doesn't mean the results are in: wait for them.
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"The Library shows {page.Items.Count} books, not {books}.");

        page.Layout = LibraryLayout.List;
        page.Filters.ShowFilters = true;
        page.Filters.ShowMoreFilters = true;
        await Settle(window);
        await AuditAsync(window, "the Library as a list, with its filters");
        page.Filters.ShowMoreFilters = false;
        await EditMetadataAsync(window, page, books);
        await BulkEditAsync(window, page, search, books);

        search.Search("dragon");
        await WaitUntilAsync(window, () => page.IsSearching && page.Items.Count > 0 && !page.IsEmpty, () => "Searching for dragon found no documents.");
        await AuditAsync(window, "a search's books");
        page.Tab = ResultsTab.Pages;
        await WaitUntilAsync(window, () => page.Hits.Count > 0, () => "Searching for dragon found no pages.");
        await AuditAsync(window, "a search's pages");

        await page.OpenDetailsCommand.ExecuteAsync(page.Hits[0].Item);
        await Settle(window);
        if (page.Inspector is null) throw new InvalidOperationException("The inspector didn't open.");
        page.CloseDetailsCommand.Execute(null);

        // Fields find documents, which the Documents tab lists.
        page.Tab = ResultsTab.Documents;
        search.Search("system:5e type:adventure");
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }], () => "Searching by system and type didn't find the Haunted Inn.");

        search.Search("length:short tavern");
        await WaitUntilAsync(window, () => page.IssueText is not null, () => "A field that isn't searchable yet didn't say so.");

        search.Search("nothing-matches-this");
        await WaitUntilAsync(window, () => page.IsEmpty, () => "A search with no results didn't show the empty state.");
        await AuditAsync(window, "a search that finds nothing");

        // The search box's × ends the search; the box gets the text through SearchState like any search.
        var box = (TextBox)window.FindName("Search");
        var clear = box.Template.FindName("Clear", box) as Button ?? throw new InvalidOperationException("The search box has no clear button.");
        if (clear.Visibility != Visibility.Visible) throw new InvalidOperationException("The search box's × is hidden while it has text.");
        Click(clear, "clear search");
        await WaitUntilAsync(window, () => box.Text.Length == 0 && !search.IsSearching && clear.Visibility == Visibility.Collapsed,
            () => "The search box's × didn't clear the search.");
        page.Tab = ResultsTab.Documents;
        page.Layout = LibraryLayout.Grid;
        page.Filters.ShowFilters = false;
        await WaitUntilAsync(window, () => !page.IsSearching && page.Items.Count == books, () => $"Clearing the search didn't bring back all {books} books.");
        await AuditAsync(window, "the Library's covers");
    }

    /// <summary>
    /// A book in two files: "2 copies" in the list, the Copies filter, and the inspector's Copies section, where Make
    /// current switches which file opens and switches it back.
    /// </summary>
    static async Task ShowCopiesAsync(Window window, IServiceProvider services, int books)
    {
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        var page = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        page.Layout = LibraryLayout.List;
        page.Filters.ShowFilters = true;
        await WaitUntilAsync(window, () => page.Filters.ShowCopiesChoice && page.Items.Count == books,
            () => $"The Library shows {page.Items.Count} books and {(page.Filters.ShowCopiesChoice ? "the" : "no")} Copies filter.");

        page.Filters.CopiesChoice = page.Filters.CopiesChoices.Single(c => c.Value);
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Dragon Lairs", CopiesLabel: "2 copies" }],
            () => $"Filtering by copies shows {string.Join(", ", page.Items.Select(i => $"{i.Title} ({i.CopiesLabel})"))}.");
        // The filter shows as a chip, and counts on the Filters button and the folded More filters.
        if (page.Filters.ActiveFilters is not [{ Label: "Books with copies" }] || page.Filters.FiltersLabel != "Filters · 1" || page.Filters.MoreFiltersLabel != "More filters · 1")
            throw new InvalidOperationException($"The Copies filter shows as {string.Join(", ", page.Filters.ActiveFilters.Select(c => c.Label))}, {page.Filters.FiltersLabel}, {page.Filters.MoreFiltersLabel}.");
        var lairs = page.Items[0];
        await page.OpenDetailsCommand.ExecuteAsync(lairs);
        await WaitUntilAsync(window, () => page.Inspector is { Copies.Count: 2 }, () => "The inspector doesn't list the lairs' two copies.");
        page.Inspector!.Pane!.Copies = true;
        var first = page.Inspector!.Copies.Single(c => c.IsCurrent).DocumentId;

        foreach (var expected in new[] { "the backup", "the original" })
        {
            var inspector = page.Inspector!;
            var other = inspector.Copies.Single(c => !c.IsCurrent);
            await Settle(window);
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == inspector.MakeCurrentCommand && Equals(b.CommandParameter, other)), "Make current");
            await WaitUntilAsync(window, () => page.Inspector is { } next && next != inspector && next.Copies.Single(c => c.IsCurrent).DocumentId == other.DocumentId,
                () => $"Make current didn't make {expected} the copy that opens.");
        }
        if (page.Inspector!.Copies.Single(c => c.IsCurrent).DocumentId != first) throw new InvalidOperationException("The lairs don't open their first copy again.");
        await AuditAsync(window, "a book's details with two copies");

        page.CloseDetailsCommand.Execute(null);
        page.Filters.ShowFilters = false;
        await Settle(window);
        await AuditAsync(window, "the Library with a filter on, as a chip");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Filters.ActiveFilters[0].Clear && b.IsVisible), "the Copies chip's ×");
        page.Layout = LibraryLayout.Grid;
        await WaitUntilAsync(window, () => page.Items.Count == books && !page.Filters.HasActiveFilters && !page.Filters.CopiesChoice.Value,
            () => $"The Copies chip's × didn't bring back all {books} books.");
    }

    /// <summary>
    /// Metadata from folder names in the list and the filters, then the inspector's Details: edit a title, see it in the
    /// list, open the evidence, and reset it to the suggestion.
    /// </summary>
    static async Task EditMetadataAsync(Window window, LibraryViewModel page, int books)
    {
        await WaitUntilAsync(window, () => page.Items.Any(i => i is { Title: "Haunted Inn", SystemLabel: "D&D 5e", KindLabel: "Adventure" }),
            () => "The Haunted Inn's folders didn't make it a D&D 5e adventure.");
        await WaitUntilAsync(window, () => page.Filters.SystemChoices.Any(c => c.Value == "dnd"), () => "The game system filter doesn't offer D&D.");
        page.Filters.SystemChoice = page.Filters.SystemChoices.First(c => c.Value == "dnd");
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }], () => $"Filtering by D&D shows {page.Items.Count} books, not 1.");
        page.Filters.ClearFiltersCommand.Execute(null);
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"Clearing the filters didn't bring back all {books} books.");

        // The edition's type-ahead filter finds the 5th edition by another of its names; picking it makes a chip in the
        // box and above the results, whose × takes it off.
        var edition = page.Filters.ChipFilters.Single(b => b.Field == MetadataFields.Edition);
        await WaitUntilAsync(window, () => edition.IsOffered && page.Filters.ShowAboutFilters, () => "The Library offers no edition filter to type in.");
        edition.Text = "5e";
        await WaitUntilAsync(window, () => edition.Suggestions.Any(s => s.Value == "dnd-5e"), () => "Typing 5e in the edition filter didn't offer the 5th edition.");
        edition.PickCommand.Execute(edition.Suggestions.First(s => s.Value == "dnd-5e"));
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }] && edition.Chips.Count == 1 && page.Filters.ActiveFilters.Any(c => c.Label == "Edition: 5th edition"),
            () => $"Picking the 5th edition shows {page.Items.Count} books and the chips {string.Join(", ", page.Filters.ActiveFilters.Select(c => c.Label))}.");
        var editionChip = page.Filters.ActiveFilters.First(c => c.Label == "Edition: 5th edition");
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == editionChip.Clear && b.IsVisible), "the 5th edition chip's ×");
        await WaitUntilAsync(window, () => page.Items.Count == books && edition.Chips.Count == 0 && !page.Filters.HasActiveFilters,
            () => $"The 5th edition chip's × didn't bring back all {books} books.");

        await WaitUntilAsync(window, () => page.Filters.ShowAiChoice && page.Items.Any(i => i is { Title: "Dragon Lairs", IsAiRead: true }),
            () => "The book a model read isn't marked, or the filters don't offer the AI choice.");
        page.Filters.AiChoice = page.Filters.AiChoices.First(c => c.Value == AiFilter.Read);
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Dragon Lairs" }], () => $"Filtering by Read by AI shows {page.Items.Count} books, not 1.");
        // Alone in the list, its row is surely drawn (a long list draws only the rows in view), so its spark should show.
        await WaitUntilAsync(window, () => Descendants<Border>(window).Any(b => b.Name == "AiBadge" && b.IsVisible),
            () => $"The book read by AI has no spark on its cover ({Descendants<Border>(window).Count(b => b.Name == "AiBadge")} badges drawn, none visible).");
        page.Filters.ClearFiltersCommand.Execute(null);
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"Clearing the AI filter didn't bring back all {books} books.");

        await page.OpenDetailsCommand.ExecuteAsync(page.Items.First(i => i.Title == "Haunted Inn"));
        await Settle(window);
        var inspector = page.Inspector ?? throw new InvalidOperationException("The inspector didn't open.");
        MetadataFieldViewModel Field(MetadataField field) => inspector.Fields.First(f => f.Field == field);
        if (Field(MetadataFields.System) is not { IsSuggested: true, Display: "Dungeons & Dragons" })
            throw new InvalidOperationException($"The inspector's game system says {Field(MetadataFields.System).Display}, not a suggested Dungeons & Dragons.");
        Field(MetadataFields.System).ShowEvidence = true;
        inspector.ShowAllFields = true;
        await Settle(window);
        await AuditAsync(window, "a book's details, every field and its evidence showing");

        var title = Field(MetadataFields.Title);
        title.EditCommand.Execute(null);
        await Settle(window);
        title.EditText = "Haunted Inn Revised";
        await title.SaveCommand.ExecuteAsync(null);
        if (title.Problem is not null) throw new InvalidOperationException($"Saving a title said: {title.Problem}");
        await WaitUntilAsync(window, () => page.Items.Any(i => i.Title == "Haunted Inn Revised"), () => "The edited title didn't reach the list.");
        if (!Field(MetadataFields.Title).CanReset || !Field(MetadataFields.System).ShowEvidence)
            throw new InvalidOperationException("After saving, the title can't be reset or the evidence closed.");
        await Field(MetadataFields.Title).ResetCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => page.Items.Any(i => i.Title == "Haunted Inn"), () => "Resetting the title didn't bring back the suggestion.");

        // Players, typed the way a book says it, read back as a party size, kept by the Players filter, and reset.
        if (inspector.Fields.All(f => f.Field != MetadataFields.Styles) || inspector.Fields.All(f => f.Field != MetadataFields.Duration))
            throw new InvalidOperationException("The inspector has no Style or Duration field.");
        var players = Field(MetadataFields.Players);
        players.EditCommand.Execute(null);
        await Settle(window);
        players.EditText = "for 4 to 6 players";
        await players.SaveCommand.ExecuteAsync(null);
        if (players.Problem is not null) throw new InvalidOperationException($"Saving players said: {players.Problem}");
        await WaitUntilAsync(window, () => Field(MetadataFields.Players) is { Display: "4–6 players", IsSuggested: false },
            () => $"The players field says {Field(MetadataFields.Players).Display}, not 4–6 players.");
        await WaitUntilAsync(window, () => page.Items.Any(i => i is { Title: "Haunted Inn", PlayersLabel: "4–6 players" }),
            () => "The book's row in the list doesn't say 4–6 players.");
        page.Filters.PlayersChoice = page.Filters.PlayersChoices.First(c => c.Value == 5);
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }], () => $"Filtering by 5 players shows {page.Items.Count} books, not 1.");
        page.Filters.ClearFiltersCommand.Execute(null);
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"Clearing the players filter didn't bring back all {books} books.");
        await Field(MetadataFields.Players).ResetCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => !Field(MetadataFields.Players).IsKnown, () => "Resetting players didn't leave them unknown.");

        // Get it from: a link on its own is filed under the store whose site it is on, shows as a link that opens only
        // after asking, is kept by the store filter, and resets.
        const string StoreLinkText = "https://example-press.itch.io/haunted-inn";
        var store = Field(MetadataFields.GetItFrom);
        store.EditCommand.Execute(null);
        await Settle(window);
        store.EditText = StoreLinkText;
        await store.SaveCommand.ExecuteAsync(null);
        if (store.Problem is not null) throw new InvalidOperationException($"Saving Get it from said: {store.Problem}");
        await WaitUntilAsync(window, () => Field(MetadataFields.GetItFrom) is { Display: "itch.io", Links: [{ Url: StoreLinkText }] },
            () => $"Get it from says {Field(MetadataFields.GetItFrom).Display}, not itch.io with its link.");
        var link = Field(MetadataFields.GetItFrom).Links[0];
        if (link.LinkText != "example-press.itch.io/haunted-inn" || !Field(MetadataFields.GetItFrom).OpenLinkCommand.CanExecute(link))
            throw new InvalidOperationException($"The Get it from link reads {link.LinkText} or can't be opened.");
        await WaitUntilAsync(window, () => page.Filters.ShowStoreChoice && page.Filters.StoreChoices.Any(c => c.Value == "itch-io"), () => "The Library has no itch.io store filter.");
        page.Filters.StoreChoice = page.Filters.StoreChoices.First(c => c.Value == "itch-io");
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }], () => $"Filtering by itch.io shows {page.Items.Count} books, not 1.");
        page.Filters.ClearFiltersCommand.Execute(null);
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"Clearing the store filter didn't bring back all {books} books.");
        await Field(MetadataFields.GetItFrom).ResetCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => !Field(MetadataFields.GetItFrom).IsKnown, () => "Resetting Get it from didn't leave it empty.");
        page.CloseDetailsCommand.Execute(null);
        await Settle(window);
    }

    /// <summary>
    /// Select mode and bulk editing: Ctrl+A and Clear, then two made-up books ticked by clicking them in the list,
    /// drawn ticked in the covers too, and still ticked through a search that doesn't show them. Edit metadata files a
    /// name the vocabulary doesn't know as a new type (dropped again), adds a tag to both and shows the summary;
    /// applying finds both by tag:, and Undo finds neither.
    /// </summary>
    static async Task BulkEditAsync(Window window, LibraryViewModel page, SearchState search, int books)
    {
        var gazetteer = page.Items.First(i => i.Title == "Gazetteer of the Marches");
        var lairs = page.Items.First(i => i.Title == "Dragon Lairs");
        page.Selection.StartSelectingCommand.Execute(null);
        await Settle(window);
        page.Selection.SelectAllCommand.Execute(null);
        if (!page.Selection.Books.IsActive || page.Selection.Books.Count != books) throw new InvalidOperationException($"Ctrl+A ticked {page.Selection.Books.Count} books, not {books}.");
        page.Selection.ClearSelectionCommand.Execute(null);
        await page.ActivateCommand.ExecuteAsync(gazetteer);
        await page.ActivateCommand.ExecuteAsync(lairs);
        if (page.Inspector is not null || page.Selection.Books.Count != 2 || !gazetteer.IsSelected || !lairs.IsSelected)
            throw new InvalidOperationException($"Clicking two books in Select mode ticked {page.Selection.Books.Count} (details open: {page.Inspector is not null}).");
        page.Layout = LibraryLayout.Grid;
        await Settle(window);
        await AuditAsync(window, "Select mode in the covers, two books ticked");
        page.Layout = LibraryLayout.List;
        await Settle(window);

        // Gathered across searches: the ticks stay while the results don't show them.
        search.Search("system:5e type:adventure");
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }] && page.Selection is { Books.Count: 2, Books.NotShown: 2 },
            () => $"Searching while two books were ticked left {page.Selection.Books.Summary}.");

        await page.Selection.EditSelectedCommand.ExecuteAsync(null);
        var bulk = page.Selection.BulkEdit ?? throw new InvalidOperationException("Edit metadata didn't open the bulk editor.");
        await Settle(window);
        if (bulk.BookCount != 2 || bulk.Fields.Any(f => f.Field == MetadataFields.Title))
            throw new InvalidOperationException($"The bulk editor edits {bulk.BookCount} books, or offers the title.");
        await AuditAsync(window, "the bulk editor");
        var types = bulk.Fields.OfType<BulkChipsFieldViewModel>().Single(f => f.Field == MetadataFields.Types);
        types.AddText = "Heist almanac";
        types.AddTypedCommand.Execute(null);
        var fresh = types.Chips.SingleOrDefault(c => c.IsNew) ?? throw new InvalidOperationException("A type the vocabulary doesn't know wasn't shown as new.");
        if (fresh is not { NewNote: "new type", IsAdding: true }) throw new InvalidOperationException($"The new type's chip says {fresh.NewNote}, {fresh.CountText}.");
        await Settle(window);
        fresh.RemoveCommand.Execute(null);
        if (types.HasChange) throw new InvalidOperationException("Dropping the new type left a change to Type.");
        var tags = bulk.Fields.OfType<BulkChipsFieldViewModel>().Single(f => f.Field == MetadataFields.Tags);
        tags.AddText = "Shelved";
        tags.AddTypedCommand.Execute(null);
        if (!bulk.ReviewCommand.CanExecute(null)) throw new InvalidOperationException("Adding a tag didn't let the edit be reviewed.");
        bulk.ReviewCommand.Execute(null);
        await Settle(window);
        await AuditAsync(window, "the bulk editor's summary");
        if (bulk.Summary is not [{ Field: "Your tags", HasWarning: false } line] || !line.Text.Contains("2 books", StringComparison.Ordinal))
            throw new InvalidOperationException($"The summary says {string.Join("; ", bulk.Summary.Select(l => $"{l.Field}: {l.Text}"))}.");

        await bulk.ApplyCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => page.Selection.BulkEdit is null && page.Selection.Undo.HasUndo, () => $"Applying the bulk edit didn't finish ({page.Selection.Undo.Message}).");
        if (page.Selection.Undo.Message != "Edited 2 books.") throw new InvalidOperationException($"The bulk edit says {page.Selection.Undo.Message}");
        if (page.Selection.Books is not { IsActive: true, HasAny: false }) throw new InvalidOperationException($"After the bulk edit, Select mode has {page.Selection.Books.Summary}.");
        search.Search("tag:shelved");
        await WaitUntilAsync(window, () => page.Items.Select(i => i.Title).Order(StringComparer.Ordinal).SequenceEqual(["Dragon Lairs", "Gazetteer of the Marches"]),
            () => $"Searching by the new tag found {string.Join(", ", page.Items.Select(i => i.Title))}.");

        await page.Selection.Undo.UndoCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => page.Selection.Undo.Message is null && !page.Selection.Undo.HasUndo && page.IsEmpty,
            () => $"After Undo, the tag still finds {page.Items.Count} books ({page.Selection.Undo.Message}).");
        search.Search("");
        page.Selection.StopSelectingCommand.Execute(null);
        await WaitUntilAsync(window, () => !page.Selection.Books.IsActive && !gazetteer.IsSelected && page.Items.Count == books,
            () => $"Done didn't leave Select mode with all {books} books showing.");
    }

    /// <summary>
    /// The synthetic PDF and PNG in tests/fixtures/smoke, added as a second folder and indexed by hand (indexing is
    /// paused), so the viewer has real files to open.
    /// </summary>
    static async Task<(long Pdf, long Image)> SeedRealFilesAsync(IServiceProvider services, string folder)
    {
        var root = await services.GetRequiredService<SourceRootStore>().AddAsync(folder);
        var library = services.GetRequiredService<LibraryStore>();
        var index = services.GetRequiredService<IndexStore>();
        string[] names = ["smoke-book.pdf", "smoke-map.png"];
        await library.ReconcileRootAsync(root.Id, [.. names.Select(name =>
        {
            var info = new System.IO.FileInfo(System.IO.Path.Combine(folder, name));
            if (!info.Exists) throw new InvalidOperationException($"The smoke fixture {name} is missing from {folder}.");
            return new ScannedFile(name, info.Length, info.LastWriteTimeUtc, false);
        })]);
        long pdf = 0, image = 0;
        foreach (var file in await library.NextUnhashedAsync(10, includeOnlineOnly: true))
        {
            var isPdf = file.Format == SourceFormats.Pdf;
            var hash = ContentHash.Parse(new string(isPdf ? 'e' : 'f', ContentHash.HexLength));
            var (documentId, _) = await library.AttachHashAsync(file, hash) ?? throw new InvalidOperationException("A smoke fixture didn't attach.");
            await index.UpsertDocumentAsync(
                new DocRow
                {
                    DocumentId = documentId,
                    ContentHash = hash.Hex,
                    Format = file.Format,
                    DisplayTitle = isPdf ? "Smoke Test Book" : "Smoke Test Map",
                    PageCount = isPdf ? 2 : null,
                    WidthPx = isPdf ? null : 320,
                    HeightPx = isPdf ? null : 200,
                },
                isPdf ? [new PageRow(0, "i", 612, 792), new PageRow(1, "1", 612, 792)] : [], []);
            if (isPdf)
            {
                await index.SetPageTextAsync(documentId,
                [
                    new PageTextRow(0, "Smoke Test Book This page is the front matter.", "pdf", 1, false),
                    new PageTextRow(1, "Chapter One The red dragon sleeps beneath the mill. A secret door hides behind the bar.", "pdf", 1, false),
                ]);
                pdf = documentId;
            }
            else image = documentId;
        }
        if (pdf == 0 || image == 0) throw new InvalidOperationException("The smoke fixtures weren't both added.");
        // Indexing is paused, so their cards are listed here, as Probe would list them.
        var entries = await services.GetRequiredService<EntryStore>().GetEntriesAsync([pdf, image]);
        await services.GetRequiredService<MetadataProjector>().ProjectAsync([.. entries.Values.Select(e => e.EntryId)]);
        return (pdf, image);
    }

    /// <summary>
    /// Opens the PDF from a search hit: it must open at the hit's page with the word marked, draw the page, select
    /// its text, find in the book, follow a bookmark at Fit page, draw tiles at 300%, and go Back to the results.
    /// </summary>
    static async Task ReadBookAsync(IServiceProvider services, Window window, long documentId)
    {
        var search = services.GetRequiredService<SearchState>();
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        search.Search("dragon");
        library.Tab = ResultsTab.Pages;
        PageHitViewModel? hit = null;
        await WaitUntilAsync(window, () => (hit = library.Hits.SelectMany(h => h.Pages).FirstOrDefault(p => p.Hit.DocumentId == documentId)) is not null,
            () => "Searching for dragon didn't find the smoke PDF's page.");

        library.OpenPageCommand.Execute(hit);
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open page didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf || viewer.Mode == ViewerMode.Problem, () => $"The PDF didn't open (still {viewer.Mode}).");
        if (!viewer.IsPdf) throw new InvalidOperationException($"The PDF didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        if (viewer.Find.Highlights.Items.Count == 0) throw new InvalidOperationException("The search's word wasn't marked on the page.");

        var pages = FindChild<Bibliotaph.Viewer.PdfPagesView>(window) ?? throw new InvalidOperationException("The viewer has no page surface.");
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 1 && pages.PageModels[1] is { Image: not null, IsPreview: false },
            () => $"Page 1 wasn't drawn at full quality (page in view {pages.CurrentPageIndex}).");
        if (viewer.PageEntry != "1" || !pages.PositionText.Contains("PDF page 2 of 2", StringComparison.Ordinal))
            throw new InvalidOperationException($"The page box says {viewer.PageEntry} and the footer {pages.PositionText}.");

        await pages.SelectAllOnCurrentPageAsync();
        if (!pages.HasSelection) throw new InvalidOperationException("Select all found no text on the page.");

        viewer.Find.Query = "mill";
        await viewer.Find.FindCommand.ExecuteAsync(null);
        if (!viewer.Find.Status.StartsWith("1 of ", StringComparison.Ordinal)) throw new InvalidOperationException($"Find said {viewer.Find.Status}.");

        viewer.PageEntry = "i";
        viewer.GoToPageCommand.Execute(null);
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 0, () => "Going to page i didn't show the first page.");

        // A link in the book, as on an index page, goes to its page and offers the way back.
        viewer.FollowLink(new Bibliotaph.Core.Reading.PageLink(default, 1, null, null));
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 1 && viewer is { HasLinkBack: true, LinkBackLabel: "Back to page i" } && Shown(window, "BackFromLink"),
            () => $"Following a link left the page in view at {pages.CurrentPageIndex}, offering “{viewer.LinkBackLabel}”.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "BackFromLink"), "Back to page i");
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 0 && !viewer.HasLinkBack, () => "Back to page i didn't return to the first page.");

        if (viewer.Outline is not [{ Title: "Front matter", Page: "i" }, { Title: "Chapter One", Page: "1" } chapter])
            throw new InvalidOperationException($"The contents panel shows {viewer.Outline.Count} bookmarks, not the fixture's two.");
        viewer.Zoom = Bibliotaph.Viewer.PdfPagesView.FitPage;
        viewer.OpenOutlineEntryCommand.Execute(chapter);
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 1, () => "The Chapter One bookmark didn't go to its page.");
        viewer.PageEntry = "i";
        viewer.GoToPageCommand.Execute(null);
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 0, () => "Going back to page i at Fit page didn't show the first page.");

        viewer.Zoom = 3;
        await WaitUntilAsync(window, () => pages.PageModels[pages.CurrentPageIndex].Tiles.Count > 0, () => "No tiles were drawn at 300%.");
        viewer.Zoom = 0;

        // Zoom in and out step from the fitted size, as the + and - buttons and Ctrl+plus and Ctrl+minus do; Ctrl+0 fits again.
        await Settle(window);
        NavigationCommands.IncreaseZoom.Execute(null, pages);
        var zoomedIn = viewer.Zoom;
        if (zoomedIn <= 0) throw new InvalidOperationException($"Zoom in from Fit width left the zoom at {zoomedIn}.");
        NavigationCommands.DecreaseZoom.Execute(null, pages);
        if (viewer.Zoom <= 0 || viewer.Zoom >= zoomedIn) throw new InvalidOperationException($"Zoom out from {zoomedIn:P0} gave {viewer.Zoom}.");
        viewer.ResetZoomCommand.Execute(null);
        if (viewer.Zoom != Bibliotaph.Viewer.PdfPagesView.FitWidth) throw new InvalidOperationException($"Ctrl+0 left the zoom at {viewer.Zoom}.");
        // Last, as the window's size moves the pages: a PDF with its contents panel and a word found.
        await AuditAsync(window, "a PDF in the reader");

        navigation.GoBack();
        await Settle(window);
        if (shell.CurrentPage is not LibraryViewModel) throw new InvalidOperationException("Back didn't return to the Library.");
        search.Search("");
        library.Tab = ResultsTab.Documents;
        await Settle(window);
    }

    /// <summary>Opens the PNG from the inspector, then a book whose file isn't there, which must say so.</summary>
    static async Task ViewImageAsync(IServiceProvider services, Window window, long documentId)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library isn't showing.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke image isn't in the Library.");

        library.OpenBookCommand.Execute(library.Items.First(i => i.DocumentId == documentId));
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsImage || viewer.Mode == ViewerMode.Problem, () => $"The image didn't open (still {viewer.Mode}).");
        if (viewer.Image is not System.Windows.Media.ImageSource { Width: > 0 }) throw new InvalidOperationException($"The image didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        viewer.Zoom = 2;
        await Settle(window);
        await AuditAsync(window, "an image in the reader");
        // The breadcrumb's Library goes back to the Library as it was, not a new one.
        shell.OpenSectionCommand.Execute(null);
        await Settle(window);
        if (!ReferenceEquals(shell.CurrentPage, library)) throw new InvalidOperationException("The Library breadcrumb didn't return to the Library.");

        // The made-up books' folder doesn't exist, so opening one shows why it can't be read.
        library.OpenBookCommand.Execute(library.Items.First(i => i.Title == "Tavern Map"));
        viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.Mode == ViewerMode.Problem, () => $"A missing file didn't show a problem (it shows {viewer.Mode}).");
        await AuditAsync(window, "the reader with a book it can't open");
        navigation.GoBack();
        await Settle(window);
    }

    /// <summary>
    /// A card's window button opens its book in a pop-out at the page its evidence is on, while Needs review stays in the
    /// main window to be decided. Another card's book shows in that same window, and once it is closed the next opens a
    /// new one. The made-up books have no file, so only where each opens is checked, not what it draws.
    /// </summary>
    static async Task OpenReviewInWindowAsync(IServiceProvider services, Window window)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var readers = services.GetRequiredService<ReaderWindows>();
        services.GetRequiredService<LibraryActivity>().Invalidate();
        navigation.NavigateTo(Route.NeedsReview);
        var page = shell.CurrentPage as NeedsReviewViewModel ?? throw new InvalidOperationException("The Needs review route didn't open Needs review.");
        await WaitUntilAsync(window, () => !page.IsLoading && page.Cards.Count > 0, () => "Needs review shows no cards.");
        var conflict = page.Cards.OfType<ReviewCardViewModel>().FirstOrDefault(c => c is { Kind: ReviewKind.Conflict, Title: "Dragon Lairs", IsDone: false })
            ?? throw new InvalidOperationException("The classifier's disagreement with the Monsters folder isn't a card.");
        var other = page.Cards.OfType<ReviewCardViewModel>().FirstOrDefault(c => c.Item.DocumentId != conflict.Item.DocumentId)
            ?? throw new InvalidOperationException("No card is about another book.");
        static int EvidencePage(ReviewCardViewModel card) => card.Item.Issue.Evidence is { Pages.Count: > 0 } claim ? claim.Pages[0] : 0;
        await Settle(window);

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == conflict.OpenInWindowCommand), "Open Dragon Lairs in a window");
        await WaitUntilAsync(window, () => readers.Windows.Count == 1, () => $"The window button opened {readers.Windows.Count} windows, not one.");
        var popOut = readers.Windows[0];
        var reader = popOut.Model as ViewerViewModel ?? throw new InvalidOperationException("The window doesn't show a reader.");
        if (!ReferenceEquals(shell.CurrentPage, page)) throw new InvalidOperationException($"Opening a card's book in a window took the main window to {shell.CurrentPage?.Title}.");
        if (popOut.Owner is not null || !reader.IsPoppedOut || popOut.Title != "Dragon Lairs" || reader.Here()?.PageIndex != EvidencePage(conflict))
            throw new InvalidOperationException($"The window shows “{popOut.Title}” at page index {reader.Here()?.PageIndex}, not Dragon Lairs at {EvidencePage(conflict)}.");
        if (conflict.IsDone) throw new InvalidOperationException("Opening the book decided its card.");

        await other.OpenInWindowCommand.ExecuteAsync(null);
        if (readers.Windows is not [var same] || !ReferenceEquals(same, popOut) || !ReferenceEquals(same.Model, reader))
            throw new InvalidOperationException($"Another card's book opened {readers.Windows.Count} windows instead of showing in the one open.");
        await WaitUntilAsync(window, () => popOut.Title == other.Item.Title && reader.Here()?.PageIndex == EvidencePage(other),
            () => $"The window shows “{popOut.Title}” at page index {reader.Here()?.PageIndex}, not {other.Item.Title} at {EvidencePage(other)}.");

        popOut.Close();
        await WaitUntilAsync(window, () => readers.Windows.Count == 0, () => "The review window didn't close.");
        await conflict.OpenInWindowCommand.ExecuteAsync(null);
        if (readers.Windows is not [var fresh] || ReferenceEquals(fresh.Model, reader))
            throw new InvalidOperationException("Once its window was closed, a card's book didn't open in a new one.");
        readers.CloseAll();
        await WaitUntilAsync(window, () => readers.Windows.Count == 0 && Application.Current.Windows.Count == 1,
            () => $"Closing the review window left {Application.Current.Windows.Count - 1} windows.");
        Log.Information("Smoke test: a suggestion's book opened in a window beside Needs review");
    }

    /// <summary>
    /// Pops the PDF out of the main reader: the main window goes Back, and the pop-out, a top-level window with no
    /// owner, draws page 1 at full quality at the same zoom on a viewer worker of its own. Return to main window
    /// brings the book back at the same page and gives the worker back. Then the same book opens straight into two
    /// new windows from the Library: Ctrl+W's command closes one, and what closing the main window runs closes the rest.
    /// </summary>
    static async Task PopOutAsync(IServiceProvider services, Window window, long documentId)
    {
        const double Zoom = 1.25;
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var readers = services.GetRequiredService<ReaderWindows>();
        var workers = services.GetRequiredService<Bibliotaph.Pdf.Host.PdfWorkerPool>();
        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke PDF isn't in the Library.");
        var book = library.Items.First(i => i.DocumentId == documentId);

        library.OpenBookCommand.Execute(book);
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf || viewer.Mode == ViewerMode.Problem, () => $"The PDF didn't open (still {viewer.Mode}).");
        if (!viewer.IsPdf) throw new InvalidOperationException($"The PDF didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        viewer.Zoom = Zoom;
        viewer.PageEntry = "1";
        viewer.GoToPageCommand.Execute(null);
        await WaitUntilAsync(window, () => viewer.CurrentPageIndex == 1, () => "Going to page 1 didn't show it before popping out.");

        await viewer.PopOutCommand.ExecuteAsync(null);
        if (shell.CurrentPage is not LibraryViewModel) throw new InvalidOperationException("Popping out didn't take the main window Back to the Library.");
        if (readers.Windows is not [var popOut]) throw new InvalidOperationException($"Pop out opened {readers.Windows.Count} windows, not one.");
        var reader = (ViewerViewModel)popOut.Model;
        if (popOut.Owner is not null || !popOut.ShowInTaskbar || popOut.Title != book.Title || !reader.IsPoppedOut || reader.Zoom != Zoom)
            throw new InvalidOperationException($"The pop-out is “{popOut.Title}” at {reader.Zoom}, owned: {popOut.Owner is not null}.");
        await WaitUntilAsync(popOut, () => reader.IsPdf || reader.Mode == ViewerMode.Problem, () => $"The pop-out's PDF didn't open (still {reader.Mode}).");
        if (!reader.IsPdf) throw new InvalidOperationException($"The pop-out's PDF didn't open: {reader.EmptyTitle} {reader.EmptyMessage}");
        var popPages = FindChild<Bibliotaph.Viewer.PdfPagesView>(popOut) ?? throw new InvalidOperationException("The pop-out has no page surface.");
        await WaitUntilAsync(popOut, () => popPages.CurrentPageIndex == 1 && popPages.PageModels[1] is { Image: not null, IsPreview: false },
            () => $"The pop-out didn't draw page 1 at full quality (page in view {popPages.CurrentPageIndex}).");
        // The main window's readers keep theirs; the pop-out has its own, so neither waits on the other.
        if (workers.ViewerWorkerCount != 2) throw new InvalidOperationException($"{workers.ViewerWorkerCount} viewer workers run with one pop-out, not 2.");

        reader.ReturnToMainWindowCommand.Execute(null);
        await WaitUntilAsync(window, () => readers.Windows.Count == 0 && shell.CurrentPage is ViewerViewModel { IsPdf: true },
            () => "Return to main window didn't close the pop-out and open the book in the main window.");
        var returned = (ViewerViewModel)shell.CurrentPage!;
        if (returned.IsPoppedOut || returned.Zoom != Zoom) throw new InvalidOperationException($"The returned book is at zoom {returned.Zoom}.");
        await WaitUntilAsync(window, () => FindChild<Bibliotaph.Viewer.PdfPagesView>(window) is { CurrentPageIndex: 1 } pages
                && pages.PageModels[1] is { Image: not null, IsPreview: false },
            () => "The returned book didn't draw page 1 in the main window.");
        await WaitUntilAsync(window, () => workers.ViewerWorkerCount == 1, () => "Closing the pop-out didn't stop its viewer worker.");
        navigation.GoBack();
        await Settle(window);
        if (!ReferenceEquals(shell.CurrentPage, library)) throw new InvalidOperationException("Back didn't return to the Library.");

        // The same book twice, straight from the Library, as from its card's menu.
        await library.OpenBookInNewWindowCommand.ExecuteAsync(book);
        await library.OpenBookInNewWindowCommand.ExecuteAsync(book);
        if (readers.Windows is not [var first, var second]) throw new InvalidOperationException($"{readers.Windows.Count} windows opened, not two.");
        await WaitUntilAsync(second, () => first.Model is ViewerViewModel { IsPdf: true } && second.Model is ViewerViewModel { IsPdf: true },
            () => "The book didn't open in both new windows.");
        await AuditAsync(second, "a pop-out reader");
        if (workers.ViewerWorkerCount != 3) throw new InvalidOperationException($"{workers.ViewerWorkerCount} viewer workers run with two pop-outs, not 3.");
        System.Windows.Input.ApplicationCommands.Close.Execute(null, first);
        await WaitUntilAsync(window, () => readers.Windows is [var left] && ReferenceEquals(left, second), () => "Ctrl+W's command didn't close the pop-out.");
        readers.CloseAll();
        await WaitUntilAsync(window, () => readers.Windows.Count == 0 && Application.Current.Windows.Count == 1 && workers.ViewerWorkerCount == 1,
            () => $"Closing every pop-out left {Application.Current.Windows.Count - 1} windows and {workers.ViewerWorkerCount} viewer workers.");
        Log.Information("Smoke test: a PDF popped out, returned, and opened in two new windows");
    }

    /// <summary>
    /// Reprocess from the inspector, on the smoke PDF whose index rows were written by hand: indexing resumes and runs
    /// it through every stage from the real file. It must stay findable by "dragon" all along, and afterwards also by
    /// "midnight", which only the file's text has.
    /// </summary>
    static async Task ReprocessBookAsync(IServiceProvider services, Window window, long documentId)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var queries = services.GetRequiredService<LibraryQueries>();
        var libraryStore = services.GetRequiredService<LibraryStore>();
        async Task<bool> FoundAsync(string words)
        {
            var filter = new LibraryFilter(await libraryStore.GetVisibleEntryIdsAsync());
            var hits = await Task.Run(() => queries.SearchPagesAsync(SearchPlan.From(SearchQuery.Parse(words)), filter));
            return hits.Entries.Any(d => d.Entry.DocumentId == documentId);
        }
        if (await FoundAsync("midnight")) throw new InvalidOperationException("The smoke PDF was found by a word only its file has before it was reprocessed.");

        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke PDF isn't in the Library.");
        await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == documentId));
        await Settle(window);
        var inspector = library.Inspector ?? throw new InvalidOperationException("The inspector didn't open.");
        if (!inspector.ReprocessCommand.CanExecute(null) || !inspector.CanOcrEveryPage || inspector.ReprocessLabel != "Reprocess")
            throw new InvalidOperationException($"Reprocess isn't offered (it says {inspector.ReprocessLabel}).");

        var indexing = services.GetRequiredService<IJobControl>();
        indexing.Resume(Lane.Index);
        indexing.Resume(Lane.Ocr);
        await inspector.ReprocessCommand.ExecuteAsync(null);

        // Polled, not waited for: the PDF worker starts and every stage runs, which can take a while on a slow machine.
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
        while (inspector.IsReprocessing || inspector.Stages.Count < 4)
        {
            if (!await FoundAsync("dragon")) throw new InvalidOperationException("The smoke PDF dropped out of search while it was reprocessed.");
            if (Stopwatch.GetTimestamp() > deadline)
                throw new InvalidOperationException($"Reprocessing didn't finish: {string.Join("; ", inspector.Stages.Select(s => $"{s.Name} {s.Status}"))}.");
            await Settle(window);
            await Task.Delay(100);
        }
        if (inspector.Stages.FirstOrDefault(s => s.Name is "Opening" or "Reading text" && s.Status != "Done") is { } stuck)
            throw new InvalidOperationException($"Reprocessing ended with {stuck.Name}: {stuck.Status}.");
        if (!inspector.ReprocessCommand.CanExecute(null)) throw new InvalidOperationException("Reprocess stayed disabled after every stage finished.");
        if (!await FoundAsync("dragon") || !await FoundAsync("midnight"))
            throw new InvalidOperationException("After reprocessing, the smoke PDF isn't found by the words on its page.");

        // And through the search box, as a person would look.
        library.CloseDetailsCommand.Execute(null);
        search.Search("midnight");
        library.Tab = ResultsTab.Pages;
        await WaitUntilAsync(window, () => library.Hits.Any(h => h.Item.DocumentId == documentId),
            () => "Searching for midnight didn't find the reprocessed PDF's page.");
        search.Search("");
        library.Tab = ResultsTab.Documents;
        await Settle(window);
    }

    /// <summary>
    /// A library folder holding a ZIP with the smoke PDF inside (its bytes changed, so it is a book of its own): with
    /// indexing running since Reprocess, the real pipeline reads it from the ZIP, the reader opens it from the extract
    /// cache, and the inspector says it is inside a ZIP. Nothing is written beside the ZIP.
    /// </summary>
    static async Task ReadZippedBookAsync(IServiceProvider services, Window window, string smokeFiles)
    {
        const string Title = "Smoke Zipped Book";
        // Left for the system's temp cleaning: the app may not delete folders.
        var folder = System.IO.Directory.CreateTempSubdirectory("bibliotaph-smoke-zip-").FullName;
        var zipPath = System.IO.Path.Combine(folder, "Smoke Bundle.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        await using (var member = zip.CreateEntry($"Smoke Bundle/{Title}.pdf").Open())
        {
            await member.WriteAsync(await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(smokeFiles, "smoke-book.pdf")));
            await member.WriteAsync("\n% a zipped copy\n"u8.ToArray());
        }
        var root = await services.GetRequiredService<SourceRootStore>().AddAsync(folder);
        services.GetRequiredService<IJobControl>().RequestScan(root.Id);

        var queries = services.GetRequiredService<LibraryQueries>();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
        LibraryEntry? book = null;
        while ((book = (await Task.Run(() => queries.ListAsync(new LibraryFilter()))).FirstOrDefault(e => e.Title == Title)) is not { Searchable: true })
        {
            if (Stopwatch.GetTimestamp() > deadline) throw new InvalidOperationException($"The PDF inside the ZIP wasn't indexed ({(book is null ? "no card" : "not searchable")}).");
            await Settle(window);
            await Task.Delay(200);
        }

        var shell = services.GetRequiredService<ShellViewModel>();
        services.GetRequiredService<ReaderWindows>().OpenInMainWindow(new ViewerRequest(book.DocumentId, Title, 0));
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("The zipped PDF didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf || viewer.Mode == ViewerMode.Problem, () => $"The zipped PDF didn't open (still {viewer.Mode}).");
        if (!viewer.IsPdf) throw new InvalidOperationException($"The zipped PDF didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        var pages = FindChild<Bibliotaph.Viewer.PdfPagesView>(window) ?? throw new InvalidOperationException("The viewer has no page surface.");
        await WaitUntilAsync(window, () => pages.PageModels.Count == 2 && pages.PageModels[0] is { Image: not null },
            () => "The zipped PDF's first page wasn't drawn.");
        var navigation = services.GetRequiredService<INavigationService>();
        navigation.GoBack();
        await Settle(window);

        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == book.DocumentId), () => "The zipped PDF isn't in the Library.");
        await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == book.DocumentId));
        await WaitUntilAsync(window, () => library.Inspector is { Locations.Count: > 0 }, () => "The inspector didn't list where the zipped PDF is.");
        if (library.Inspector!.Locations[0] is not { State: "Inside a ZIP" } location || location.ExplorerPath != zipPath)
            throw new InvalidOperationException($"The inspector shows {library.Inspector.Locations[0]} for the zipped PDF.");
        library.CloseDetailsCommand.Execute(null);
        await Settle(window);

        var files = System.IO.Directory.GetFiles(folder, "*", System.IO.SearchOption.AllDirectories);
        if (files is not [var only] || only != zipPath) throw new InvalidOperationException($"The ZIP's folder holds {files.Length} files, not just the ZIP.");
    }

    /// <summary>
    /// A book whose index page is plain text (<see cref="SmokePdfs.Indexed"/>), read from a ZIP by the real pipeline:
    /// the index's printed page numbers become links to the pages labelled with them, saying where they go, a page
    /// without an index gets none, and following one goes there and offers the way back.
    /// </summary>
    static async Task FollowPrintedPageNumbersAsync(IServiceProvider services, Window window)
    {
        const string Title = SmokePdfs.IndexedTitle;
        // Left for the system's temp cleaning: the app may not delete folders, and may only write ZIPs.
        var folder = System.IO.Directory.CreateTempSubdirectory("bibliotaph-smoke-index-").FullName;
        using (var zip = System.IO.Compression.ZipFile.Open(System.IO.Path.Combine(folder, "Smoke Index.zip"), System.IO.Compression.ZipArchiveMode.Create))
        await using (var member = zip.CreateEntry($"Smoke Index/{Title}.pdf").Open())
        {
            await member.WriteAsync(SmokePdfs.Indexed());
        }
        var root = await services.GetRequiredService<SourceRootStore>().AddAsync(folder);
        services.GetRequiredService<IJobControl>().RequestScan(root.Id);

        var queries = services.GetRequiredService<LibraryQueries>();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
        LibraryEntry? book = null;
        while ((book = (await Task.Run(() => queries.ListAsync(new LibraryFilter()))).FirstOrDefault(e => e.Title == Title)) is not { Searchable: true })
        {
            if (Stopwatch.GetTimestamp() > deadline) throw new InvalidOperationException($"The index book wasn't indexed ({(book is null ? "no card" : "not searchable")}).");
            await Settle(window);
            await Task.Delay(200);
        }

        var shell = services.GetRequiredService<ShellViewModel>();
        services.GetRequiredService<ReaderWindows>().OpenInMainWindow(new ViewerRequest(book.DocumentId, Title, SmokePdfs.IndexPage));
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("The index book didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf || viewer.Mode == ViewerMode.Problem, () => $"The index book didn't open (still {viewer.Mode}).");
        if (!viewer.IsPdf) throw new InvalidOperationException($"The index book didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        var pages = FindChild<Bibliotaph.Viewer.PdfPagesView>(window) ?? throw new InvalidOperationException("The viewer has no page surface.");
        await WaitUntilAsync(window, () => pages.PageModels.Count == 4 && pages.CurrentPageIndex == SmokePdfs.IndexPage,
            () => $"The index book opened at page {pages.CurrentPageIndex} of {pages.PageModels.Count}, not at its index.");

        // One link per entry's number, each to the page with that printed number (here PDF page n is printed page n).
        var links = await pages.LinksOf(pages.PageModels[SmokePdfs.IndexPage]);
        if (!links.Select(l => (l.Printed, l.PageIndex)).SequenceEqual(SmokePdfs.IndexEntries.Select(e => ((int?)e.Page, e.Page))))
            throw new InvalidOperationException($"The index page's links are {string.Join(", ", links.Select(l => $"{l.Printed} to {l.PageIndex}"))}.");
        var dragons = links[1];
        if (pages.TipFor(dragons) != "Go to page 2") throw new InvalidOperationException($"The Dragons link says “{pages.TipFor(dragons)}”.");
        if (dragons.Box.IsEmpty) throw new InvalidOperationException("The Dragons link has no box to click.");
        if ((await pages.LinksOf(pages.PageModels[1])) is { Count: > 0 } stray)
            throw new InvalidOperationException($"A page without an index got {stray.Count} links.");

        viewer.FollowLink(dragons);
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == 2 && viewer is { HasLinkBack: true, LinkBackLabel: "Back to page 3" } && Shown(window, "BackFromLink"),
            () => $"Following the Dragons link left the page in view at {pages.CurrentPageIndex}, offering “{viewer.LinkBackLabel}”.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "BackFromLink"), "Back to page 3");
        await WaitUntilAsync(window, () => pages.CurrentPageIndex == SmokePdfs.IndexPage && !viewer.HasLinkBack, () => "Back to page 3 didn't return to the index.");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    /// <summary>
    /// Image packs: twenty token images in a ZIP become one card with a mosaic; its inspector lists them, one opens in
    /// the viewer, which steps to the next and makes it the pack's cover, until Use the mosaic in the details; Split
    /// gives them their cards back and Undo packs them again; searching for one image's name finds the pack, which
    /// opens at that image.
    /// </summary>
    static async Task UsePackAsync(IServiceProvider services, Window window)
    {
        const string Name = "Smoke Tokens";
        // Left for the system's temp cleaning: the app may not delete folders.
        // In a ZIP, which counts as one folder however it is laid out, since the app may only write ZIPs.
        var folder = System.IO.Directory.CreateTempSubdirectory("bibliotaph-smoke-pack-").FullName;
        var tokens = System.IO.Path.Combine(folder, $"{Name}.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(tokens, System.IO.Compression.ZipArchiveMode.Create))
            for (var i = 1; i <= PackStore.AutomaticMinimum; i++)
            {
                await using var member = zip.CreateEntry($"{(i % 2 == 0 ? "Even" : "Odd")}/Token {i}.png").Open();
                await member.WriteAsync(TokenPng(i));
            }
        var root = await services.GetRequiredService<SourceRootStore>().AddAsync(folder);
        services.GetRequiredService<IJobControl>().RequestScan(root.Id);

        var queries = services.GetRequiredService<LibraryQueries>();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
        LibraryEntry? pack = null;
        while ((pack = (await Task.Run(() => queries.ListAsync(new LibraryFilter(Kind: KindFilter.Packs)))).FirstOrDefault(e => e.Title == Name))
            is not { Members: PackStore.AutomaticMinimum, MosaicCovers.Count: 4 })
        {
            if (Stopwatch.GetTimestamp() > deadline)
                throw new InvalidOperationException($"The ZIP of images wasn't packed ({(pack is null ? "no pack card" : $"{pack.Members} images, {pack.MosaicCovers.Count} covers")}).");
            await Settle(window);
            await Task.Delay(200);
        }

        var shell = services.GetRequiredService<ShellViewModel>();
        var navigation = services.GetRequiredService<INavigationService>();
        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        // The Library may already have been open, listed before the covers were all made: list it again.
        await library.RefreshAsync();
        await WaitUntilAsync(window, () => library.Items.Any(i => i.EntryId == pack.EntryId && i is { IsPack: true, SizeLabel: "20 images", Mosaic.Count: 4 }),
            () => library.Items.FirstOrDefault(i => i.EntryId == pack.EntryId) is { } shown
                ? $"The pack's card shows {shown.SizeLabel} and {shown.Mosaic.Count} covers."
                : "The pack isn't in the Library.");
        var card = library.Items.First(i => i.EntryId == pack.EntryId);
        if (library.Items.Any(i => i.Folder.Contains(Name, StringComparison.Ordinal) && !i.IsPack)) throw new InvalidOperationException("A packed image still has a card of its own.");

        await library.OpenDetailsCommand.ExecuteAsync(card);
        await WaitUntilAsync(window, () => library.Inspector is { IsPack: true, PackImages.Count: PackStore.AutomaticMinimum },
            () => $"The pack's inspector didn't list its images ({library.Inspector?.PackImages.Count}).");
        var inspector = library.Inspector!;
        if (inspector.Locations is not [{ Path: var where }] || where != tokens) throw new InvalidOperationException($"The pack's inspector says it is in {string.Join(", ", inspector.Locations)}.");
        var second = inspector.PackImages[1];
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == library.OpenPackImageCommand && b.CommandParameter == second), "Token 2");
        await WaitUntilAsync(window, () => shell.CurrentPage is ViewerViewModel { IsImage: true }, () => "The pack's image didn't open in the viewer.");
        var viewer = (ViewerViewModel)shell.CurrentPage!;
        if (viewer.PackPosition != "2 of 20" || viewer.Title != "Token 2") throw new InvalidOperationException($"The viewer shows {viewer.Title}, {viewer.PackPosition}.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == viewer.NextImageCommand), "Next image");
        await WaitUntilAsync(window, () => viewer is { PackPosition: "3 of 20", IsImage: true, Image: not null }, () => $"Next image didn't step ({viewer.PackPosition}, {viewer.Mode}).");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == viewer.UseAsPackCoverCommand), "Use this image as the pack's cover");
        await WaitUntilAsync(window, () => viewer.Notice == "This image is the pack's cover now.", () => $"Using the image as the pack's cover said {viewer.Notice}.");
        navigation.GoBack();
        await Settle(window);

        library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("Back didn't return to the Library.");
        // The card shows the chosen image in place of its mosaic; its details mark it, and Use the mosaic undoes it.
        await library.RefreshAsync();
        await WaitUntilAsync(window, () => library.Items.Any(i => i.EntryId == pack.EntryId && i is { ShowsMosaic: false, CoverName: not null }),
            () => "The pack's card didn't show the image chosen as its cover.");
        await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.EntryId == pack.EntryId));
        await WaitUntilAsync(window, () => library.Inspector is { IsPack: true, HasPackCover: true } chosen && chosen.PackImages[2].IsCover,
            () => "The pack's details don't mark Token 3 as its cover.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == library.Inspector!.UseMosaicCommand), "Use the mosaic");
        await WaitUntilAsync(window, () => library.Inspector is { HasPackCover: false } && library.Items.Any(i => i.EntryId == pack.EntryId && i is { ShowsMosaic: true, Mosaic.Count: 4 }),
            () => "Use the mosaic didn't bring the pack's mosaic back.");
        if (library.Inspector is not { IsPack: true }) await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.EntryId == pack.EntryId));
        await WaitUntilAsync(window, () => library.Inspector is { IsPack: true }, () => "The pack's inspector didn't open again.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == library.Inspector!.SplitPackCommand), "Split into separate images");
        await WaitUntilAsync(window, () => library.Selection.Undo is { HasUndo: true, Message: { } split } && split.StartsWith("Split ", StringComparison.Ordinal)
            && library.Items.Count(i => i.Folder.Contains(Name, StringComparison.Ordinal)) == PackStore.AutomaticMinimum
            && library.Items.All(i => i.EntryId != pack.EntryId), () => "Split didn't give the images their cards back.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == library.Selection.Undo.UndoCommand), "Undo the split");
        await WaitUntilAsync(window, () => !library.Selection.Undo.HasUndo && library.Items.Any(i => i.EntryId == pack.EntryId)
            && !library.Items.Any(i => i.Folder.Contains(Name, StringComparison.Ordinal) && !i.IsPack), () => "Undo didn't pack the images again.");

        var search = services.GetRequiredService<SearchState>();
        search.Search("\"Token 7\"");
        await WaitUntilAsync(window, () => library.IsSearching && library.Items.Any(i => i.EntryId == pack.EntryId && i.Meta == "Token 7.png"),
            () => $"Searching for Token 7 found {string.Join(", ", library.Items.Select(i => $"{i.Title} ({i.Meta})"))}.");
        await library.OpenBookCommand.ExecuteAsync(library.Items.First(i => i.EntryId == pack.EntryId));
        await WaitUntilAsync(window, () => shell.CurrentPage is ViewerViewModel { IsImage: true, PackPosition: "7 of 20" },
            () => "Opening the pack found by Token 7 didn't open that image.");
        navigation.GoBack();
        await Settle(window);
        search.Search("");
        await Settle(window);
    }

    /// <summary>
    /// Offline folders: the made-up library's folder was never on disk, so a scan finds it offline. Its books stay in
    /// the Library, marked Offline; opening one shows the reader's prompt to plug in the drive, naming the folder,
    /// whose Try again looks at it again; the sidebar says one folder is offline; and its card in Settings says it
    /// can't be reached and offers Point to its new place, which no folder that can be reached does. The picker isn't
    /// opened.
    /// </summary>
    /// <summary>
    /// Settings > Backup: Back up now's work saves a ZIP of the catalog and its manifest, without the search index
    /// unless asked; choosing that ZIP for restoring reads it back and lists the made-up library's folder, which isn't
    /// on disk, as Not found with Point to its new place; Cancel puts the section back and drops what was read. The
    /// file dialogs and the restart aren't driven: the section's own methods do what follows them.
    /// </summary>
    static async Task BackUpAndPreviewRestoreAsync(IServiceProvider services, Window window)
    {
        var paths = services.GetRequiredService<AppPaths>();
        var section = (BackupSectionViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Backup)).Selected;
        await WaitUntilAsync(window, () => Shown(window, "BackUpNow") && Shown(window, "ChooseBackup") && !Shown(window, "RestoreAndRestart"),
            () => "Settings > Backup doesn't show Back up now and Choose a backup, or already offers to restore.");

        var backup = System.IO.Path.Combine(paths.Root, "smoke-backup.zip");
        await section.BackUpToAsync(backup);
        if (section.BackupNote?.StartsWith("Saved smoke-backup.zip (", StringComparison.Ordinal) != true || !System.IO.File.Exists(backup))
            throw new InvalidOperationException($"Back up now says \"{section.BackupNote}\", not that it saved smoke-backup.zip.");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(backup))
        {
            var names = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
            if (!names.SequenceEqual(["catalog.db", "manifest.json"]))
                throw new InvalidOperationException($"The backup holds {string.Join(", ", names)}, not just catalog.db and manifest.json.");
        }

        await section.PreviewRestoreAsync(backup);
        if (section.RestoreProblem is { } problem) throw new InvalidOperationException($"The backup just saved can't be restored: {problem}");
        if (section.RestoreSummary?.StartsWith("Made ", StringComparison.Ordinal) != true || !section.HasPreview)
            throw new InvalidOperationException($"Choosing the backup says \"{section.RestoreSummary}\", not what it holds.");
        var missing = section.RestoreFolders.SingleOrDefault(f => System.IO.Path.GetFileName(f.Path) == "smoke-library")
            ?? throw new InvalidOperationException("The backup's folders don't include the made-up library's.");
        if (missing.Found || !missing.Status.StartsWith("Not found", StringComparison.Ordinal))
            throw new InvalidOperationException($"The made-up library's folder, which isn't on disk, reads \"{missing.Status}\".");
        await WaitUntilAsync(window, () => Shown(window, "PointRestoredFolder") && Shown(window, "RestoreAndRestart"),
            () => "The backup's missing folder has no Point to its new place, or there is no Restore and restart.");
        await AuditAsync(window, "Settings > Backup with a backup read for restoring");

        Click(Descendants<Button>(window).SingleOrDefault(b => b.Name == "CancelRestore"), "Cancel restoring");
        await WaitUntilAsync(window, () => !section.HasPreview && section.RestoreFolders.Count == 0 && !Shown(window, "RestoreAndRestart")
                && !System.IO.Directory.Exists(PendingRestore.StagingFolder(paths)),
            () => "Cancel didn't put Settings > Backup back, or left the backup it read for restoring.");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    static async Task ShowOfflineFolderAsync(IServiceProvider services, Window window)
    {
        var smoke = (await services.GetRequiredService<SourceRootStore>().ListAsync())
            .Single(r => System.IO.Path.GetFileName(r.Path) == "smoke-library");
        var inFolder = (await services.GetRequiredService<LibraryStore>().GetVisibleEntryIdsAsync(smoke.Id)).ToHashSet();
        var activity = services.GetRequiredService<LibraryActivity>();
        services.GetRequiredService<IJobControl>().RequestScan(smoke.Id);
        await WaitUntilAsync(window, () => activity.OfflineText == "1 folder offline" && window.FindName("OfflineFolders") is TextBlock { IsVisible: true },
            () => $"The sidebar says \"{activity.OfflineText}\", not that one folder is offline.");

        services.GetRequiredService<SearchState>().Search("");
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        navigation.NavigateTo(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await library.RefreshAsync();
        await WaitUntilAsync(window, () => library.Items.Any(i => inFolder.Contains(i.EntryId) && i is { IsAway: true, AvailabilityLabel: "Offline" }),
            () => "The offline folder's books aren't marked Offline in the Library.");

        // Opening one says to plug the drive in, naming the folder; Try again looks at the folder and, still offline, says so again.
        var away = library.Items.First(i => inFolder.Contains(i.EntryId) && i.IsAway);
        library.OpenBookCommand.Execute(away);
        await WaitUntilAsync(window, () => shell.CurrentPage is ViewerViewModel { Mode: ViewerMode.Problem }, () => "Opening an offline book didn't show the reader's prompt.");
        var viewer = (ViewerViewModel)shell.CurrentPage!;
        if (!viewer.EmptyMessage.Contains("smoke-library", StringComparison.Ordinal) || viewer.EmptyActionText != "Try again" || viewer.EmptySecondaryText is not null)
            throw new InvalidOperationException($"The offline book's prompt says \"{viewer.EmptyTitle} {viewer.EmptyMessage}\" [{viewer.EmptyActionText}], not to plug in its folder's drive.");
        await AuditAsync(window, "the reader's prompt for a book whose folder is offline");
        var asked = viewer.EmptyCommand;
        await WaitUntilAsync(window, () => Descendants<Button>(window).Any(b => b.Command == asked && b.IsVisible && b.IsEnabled), () => "The prompt has no Try again.");
        Click(Descendants<Button>(window).First(b => b.Command == asked && b.IsVisible), "Try again");
        await WaitUntilAsync(window, () => viewer is { Mode: ViewerMode.Problem } && viewer.EmptyCommand != asked && viewer.EmptyMessage.Contains("smoke-library", StringComparison.Ordinal),
            () => $"Try again on a folder still offline shows {viewer.Mode}: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        navigation.GoBack();
        await WaitUntilAsync(window, () => ReferenceEquals(shell.CurrentPage, library), () => "Back didn't return from the reader to the Library.");

        library.ManageFoldersCommand.Execute(null);
        var settings = await ExpectSettingsAsync(window, shell, SettingsSection.Library, "The Library's Manage folders");
        var section = (LibrarySectionViewModel)settings.Selected;
        await WaitUntilAsync(window, () => section.Folders.Any(f => f.Id == smoke.Id && f.IsOffline && f.Detail.Contains("Can't be reached right now", StringComparison.Ordinal)),
            () => $"Settings says of the offline folder: {section.Folders.FirstOrDefault(f => f.Id == smoke.Id)?.Detail}");
        await WaitUntilAsync(window, () => Shown(window, "PointToNewPlace"), () => "The offline folder's card has no Point to its new place.");
        var offered = Descendants<Button>(window).Count(b => b.Name == "PointToNewPlace" && b.IsVisible);
        if (offered != 1) throw new InvalidOperationException($"{offered} folder cards offer Point to its new place, not just the offline one.");
        navigation.GoBack();
        await Settle(window);
    }

    /// <summary>
    /// Pack proposals: six images in a ZIP are too few to pack by themselves, so Needs review asks. Make a pack makes
    /// them one card, Undo asks again, and Keep separate answers for good.
    /// </summary>
    static async Task ProposePackAsync(IServiceProvider services, Window window)
    {
        const string Name = "Smoke Handouts";
        // Left for the system's temp cleaning, as the tokens' ZIP is.
        var folder = System.IO.Directory.CreateTempSubdirectory("bibliotaph-smoke-proposal-").FullName;
        using (var zip = System.IO.Compression.ZipFile.Open(System.IO.Path.Combine(folder, $"{Name}.zip"), System.IO.Compression.ZipArchiveMode.Create))
            for (var i = 1; i <= 6; i++)
            {
                await using var member = zip.CreateEntry($"Handout {i}.png").Open();
                await member.WriteAsync(TokenPng(PackStore.AutomaticMinimum + i));
            }
        var root = await services.GetRequiredService<SourceRootStore>().AddAsync(folder);
        services.GetRequiredService<IJobControl>().RequestScan(root.Id);

        var packs = services.GetRequiredService<PackService>();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
        while (!(await packs.GetProposalsAsync()).Any(p => p.Name == Name))
        {
            if (Stopwatch.GetTimestamp() > deadline) throw new InvalidOperationException("The ZIP of six images wasn't proposed as a pack.");
            await Settle(window);
            await Task.Delay(200);
        }

        var shell = services.GetRequiredService<ShellViewModel>();
        services.GetRequiredService<INavigationService>().NavigateTo(Route.NeedsReview);
        var page = shell.CurrentPage as NeedsReviewViewModel ?? throw new InvalidOperationException("The Needs review route didn't open Needs review.");
        await page.ReloadCommand.ExecuteAsync(null);
        var card = page.Cards.OfType<PackCardViewModel>().FirstOrDefault(c => c.Title == Name)
            ?? throw new InvalidOperationException("The proposal isn't a card in Needs review.");
        if (card.Heading != "Make these 6 images one card?") throw new InvalidOperationException($"The proposal asks \"{card.Heading}\".");
        await Settle(window);

        var queries = services.GetRequiredService<LibraryQueries>();
        async Task<LibraryEntry?> PackAsync() =>
            (await Task.Run(() => queries.ListAsync(new LibraryFilter(Kind: KindFilter.Packs)))).FirstOrDefault(e => e.Title == Name);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == card.MakePackCommand), "Make a pack");
        await WaitUntilAsync(window, () => card.IsDone, () => "Make a pack didn't decide the card.");
        if (await PackAsync() is not { Members: 6 }) throw new InvalidOperationException("Make a pack didn't make the six images one card.");
        await card.UndoCommand.ExecuteAsync(null);
        if (card.IsDone || await PackAsync() is not null) throw new InvalidOperationException("Undo didn't take the pack apart and ask again.");
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == card.KeepSeparateCommand), "Keep separate");
        await WaitUntilAsync(window, () => card.IsDone, () => "Keep separate didn't decide the card.");
        if ((await packs.GetProposalsAsync()).Any(p => p.Name == Name)) throw new InvalidOperationException("Keep separate left the proposal waiting.");
    }

    /// <summary>
    /// Pack together, with the handouts Keep separate left as cards of their own: two make a pack, renamed in the
    /// dialog; a third joins it; the pack merges into the tokens' pack, the older one; Undo puts it back, and a split
    /// at the end leaves the handouts as they were.
    /// </summary>
    static async Task PackTogetherAsync(IServiceProvider services, Window window)
    {
        const string Name = "Smoke Hand Pack";
        var shell = services.GetRequiredService<ShellViewModel>();
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        var page = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await page.RefreshAsync();
        // Cards are found by file: the handouts' cards are all titled "Handout", and earlier checks rename the inn.
        var paths = await services.GetRequiredService<LibraryStore>().GetRelativePathsAsync();
        long DocumentOf(string name) => paths.First(p => p.RelativePath.EndsWith(name, StringComparison.Ordinal)).DocumentId;
        long[] handouts = [.. Enumerable.Range(1, 6).Select(n => DocumentOf($"Handout {n}.png"))];
        // A pack's card shows its first image's document, so only cards that aren't packs are the handouts' own.
        int FreeHandouts() => page.Items.Count(i => !i.IsPack && handouts.Contains(i.DocumentId));
        LibraryItemViewModel Handout(int n) => page.Items.First(i => !i.IsPack && i.DocumentId == handouts[n - 1]);
        LibraryItemViewModel Card(string title) => page.Items.First(i => i.Title == title);
        await WaitUntilAsync(window, () => FreeHandouts() == 6 && page.Items.Any(i => i.Title == "Smoke Tokens"),
            () => $"The Library doesn't show the six handouts and the tokens' pack ({string.Join(", ", page.Items.Select(i => i.Title))}).");
        var tokens = Card("Smoke Tokens").EntryId;

        async Task<PackTogetherDialogViewModel> OpenAsync(params LibraryItemViewModel[] cards)
        {
            page.Selection.StartSelectingCommand.Execute(null);
            page.Selection.ClearSelectionCommand.Execute(null);
            foreach (var card in cards) await page.ActivateCommand.ExecuteAsync(card);
            await Settle(window);
            if (!page.Selection.CanPackSelected || Descendants<Button>(window).FirstOrDefault(b => b.Name == "PackSelected") is not { IsVisible: true } button)
                throw new InvalidOperationException($"Pack together isn't offered for {string.Join(", ", cards.Select(c => c.Title))}.");
            Click(button, "Pack together");
            await WaitUntilAsync(window, () => page.Selection.PackDialog is not null, () => "Pack together didn't open its dialog.");
            return page.Selection.PackDialog!;
        }

        async Task PackAsync(PackTogetherDialogViewModel dialog, string message)
        {
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == dialog.PackCommand), "Pack together");
            await WaitUntilAsync(window, () => page.Selection.PackDialog is null && page.Selection.Undo.HasUndo, () => $"Packing didn't finish ({dialog.Problem}).");
            if (page.Selection.Undo.Message != message) throw new InvalidOperationException($"Pack together says “{page.Selection.Undo.Message}”, not “{message}”.");
        }

        // A PDF can go in a pack with images, but a pack isn't a copy of a book.
        var innId = DocumentOf("Haunted Inn.pdf");
        var inn = page.Items.Single(i => i.DocumentId == innId);
        page.Selection.StartSelectingCommand.Execute(null);
        await page.ActivateCommand.ExecuteAsync(Handout(1));
        await page.ActivateCommand.ExecuteAsync(inn);
        if (!page.Selection.CanPackSelected) throw new InvalidOperationException("Pack together isn't offered for a PDF and an image.");
        await page.ActivateCommand.ExecuteAsync(inn);
        await page.ActivateCommand.ExecuteAsync(Card("Smoke Tokens"));
        if (page.Selection.CanJoinSelected) throw new InvalidOperationException("Same book is offered for a pack.");

        var dialog = await OpenAsync(Handout(1), Handout(2));
        if (dialog.Heading != "Make a pack of 2 images" || dialog.Name != "Smoke Handouts")
            throw new InvalidOperationException($"The dialog says “{dialog.Heading}”, named “{dialog.Name}”.");
        dialog.Name = Name;
        await Settle(window);
        await AuditAsync(window, "the Pack together dialog");
        await PackAsync(dialog, $"Made a pack of 2 images: {Name}.");
        await WaitUntilAsync(window, () => page.Items.Any(i => i is { Title: Name, IsPack: true, SizeLabel: "2 images" }),
            () => $"The new pack isn't in the Library ({string.Join(", ", page.Items.Select(i => $"{i.Title} ({i.SizeLabel})"))}).");
        var hand = Card(Name).EntryId;

        dialog = await OpenAsync(Card(Name), Handout(3));
        if (dialog.Heading != $"Add 1 image to {Name}") throw new InvalidOperationException($"The dialog says “{dialog.Heading}”.");
        await PackAsync(dialog, $"Added 1 image to {Name}.");
        await WaitUntilAsync(window, () => page.Items.Any(i => i.EntryId == hand && i.SizeLabel == "3 images"), () => "The third handout didn't join the pack.");
        await page.OpenDetailsCommand.ExecuteAsync(Card(Name));
        await WaitUntilAsync(window, () => page.Inspector is { IsPack: true, PackImages.Count: 3 }, () => "The hand-made pack's details don't list its three images.");
        if (page.Inspector!.Locations is not [{ State: "3 of its images are in this ZIP" }])
            throw new InvalidOperationException($"The hand-made pack's details say {string.Join(", ", page.Inspector.Locations.Select(l => l.State))}.");
        page.CloseDetailsCommand.Execute(null);

        dialog = await OpenAsync(Card(Name), Card("Smoke Tokens"));
        if (dialog.Heading != "Merge 2 packs" || dialog.Name != "Smoke Tokens") throw new InvalidOperationException($"The dialog says “{dialog.Heading}”, named “{dialog.Name}”.");
        await PackAsync(dialog, "Merged 2 packs into Smoke Tokens.");
        await WaitUntilAsync(window, () => page.Items.Any(i => i.EntryId == tokens && i.SizeLabel == "23 images") && page.Items.All(i => i.EntryId != hand),
            () => "The hand-made pack didn't merge into the tokens' pack.");

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Selection.Undo.UndoCommand), "Undo Pack together");
        await WaitUntilAsync(window, () => !page.Selection.Undo.HasUndo && page.Items.Any(i => i.EntryId == hand && i.SizeLabel == "3 images")
            && page.Items.Any(i => i.EntryId == tokens && i.SizeLabel == "20 images"), () => "Undo didn't bring the hand-made pack back.");

        page.Selection.StopSelectingCommand.Execute(null);
        if (await services.GetRequiredService<PackService>().SplitAsync(hand) is not { Count: 3 }) throw new InvalidOperationException("The hand-made pack didn't split.");
        await page.RefreshAsync();
        await WaitUntilAsync(window, () => FreeHandouts() == 6,
            () => "Splitting the hand-made pack didn't give the handouts their cards back.");
    }

    /// <summary>
    /// A session item made in the lairs' other copy, whose page wasn't found in the copy the book opens now, is a "new
    /// version" card in Needs review; Use this page on the card checks it, and Undo puts it back, while the binder,
    /// popped out into a window, follows each change without being opened again. The session is deleted at the end, so
    /// later checks see the library as it was. What was found is seeded, since the made-up books have no pages to
    /// fingerprint.
    /// </summary>
    static async Task ReviewRevisionAsync(IServiceProvider services, Window window)
    {
        var lairs = (await services.GetRequiredService<LibraryQueries>().ListAsync(new LibraryFilter())).Single(e => e.Title == "Dragon Lairs");
        var copies = await services.GetRequiredService<EntryStore>().GetCopiesAsync(lairs.EntryId);
        var current = copies.Single(c => c.IsCurrent).DocumentId;
        var other = copies.First(c => !c.IsCurrent).DocumentId;
        var sessions = services.GetRequiredService<SessionsService>();
        var windows = services.GetRequiredService<ReaderWindows>();
        var pack = await sessions.CreateAsync("Smoke revision");
        try
        {
            await sessions.AddPagesAsync(pack.Id, other, 1, 1, "Lair maps");
            var range = (await sessions.GetAsync(pack.Id))!.Items.Single().Range!;
            await services.GetRequiredService<PageRefStore>().SaveChecksAsync([(range.RefId, new PageRefCheck(PageCheck.NeedsLook, current, 1, 1))]);
            var places = services.GetRequiredService<PagePlaces>();
            if (await places.CountRevisionsAsync() != 1) throw new InvalidOperationException("The place that needs a look isn't counted for Needs review.");

            // The binder stays open in a window of its own, at the item: the file its pages were added from, while they need a look.
            var shell = services.GetRequiredService<ShellViewModel>();
            var binders = services.GetRequiredService<SessionPages>();
            binders.Open(pack.Id);
            await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true, Current: not null } open && open.PackId == pack.Id,
                () => "The binder didn't open at its item.");
            await binders.PopOutAsync((SessionReaderViewModel)shell.CurrentPage!);
            // Popping out hosts a new reader for the binder in its own window; that one is followed from here on.
            SessionReaderViewModel? Popped() => windows.Windows.Select(w => w.Model).OfType<SessionReaderViewModel>().FirstOrDefault(r => r.PackId == pack.Id);
            await WaitUntilAsync(window, () => Popped() is { IsLoaded: true, Current.Target: { State: SessionItemState.Original } open } && open.DocumentId == other,
                () => Popped() is { } popped
                    ? $"The popped-out binder's item opens {popped.Current?.Target.State} in document {popped.Current?.Target.DocumentId}, not the file its pages were added from ({other})."
                    : "The binder didn't pop out into a window of its own.");
            var binder = Popped()!;

            services.GetRequiredService<INavigationService>().NavigateTo(Route.NeedsReview);
            var page = shell.CurrentPage as NeedsReviewViewModel ?? throw new InvalidOperationException("The Needs review route didn't open Needs review.");
            await page.ReloadCommand.ExecuteAsync(null);
            var card = page.Cards.OfType<RevisionCardViewModel>().SingleOrDefault(c => c.Title == "Dragon Lairs")
                ?? throw new InvalidOperationException("The new version isn't a card in Needs review.");
            const string Heading = "New version of Dragon Lairs: 0 places found their page, 1 needs a look";
            if (card.Heading != Heading) throw new InvalidOperationException($"The new version's card says \"{card.Heading}\".");
            var row = card.Rows.Single();
            await WaitUntilAsync(window, () => Shown(window, "UsePlace"), () => "The card's place has no Use this page.");
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UsePlace" && b.Command == row.UseCommand), "Use this page");
            await WaitUntilAsync(window, () => card.IsDone && card.DoneText == "Every place in the new version of Dragon Lairs is checked.",
                () => "Use this page didn't check the card's only place.");
            if (await places.CountRevisionsAsync() != 0) throw new InvalidOperationException("A checked new version is still counted for Needs review.");
            if ((await sessions.GetAsync(pack.Id))!.Items.Single().Range is not { DocumentId: var used, Check.Outcome: PageCheck.Checked } || used != current)
                throw new InvalidOperationException("Use this page didn't point the item at the copy the book opens.");
            // The open binder follows without being opened again: its item opens at the page taken, in the copy the book opens.
            await WaitUntilAsync(window, () => binder.Current is { Target: { State: SessionItemState.Ready } open } && open.DocumentId == current,
                () => $"The open binder's item still opens {binder.Current?.Target.State} in document {binder.Current?.Target.DocumentId} after Use this page.");

            await card.UndoCommand.ExecuteAsync(null);
            await WaitUntilAsync(window, () => !card.IsDone && row.CanUse && card.Heading == Heading, () => "Undo didn't put the place back to be checked.");
            if (await places.CountRevisionsAsync() != 1) throw new InvalidOperationException("Undo didn't bring the new version back to Needs review.");
            await WaitUntilAsync(window, () => binder.Current is { Target: { State: SessionItemState.Original } open } && open.DocumentId == other,
                () => "The open binder's item didn't go back to the file its pages were added from after Undo.");
        }
        finally
        {
            windows.CloseAll();
            await sessions.DeleteAsync(pack.Id);
        }
        if (await services.GetRequiredService<PagePlaces>().CountRevisionsAsync() != 0)
            throw new InvalidOperationException("Deleting the session left its place in Needs review.");
    }

    /// <summary>
    /// A page note made in the lairs' other copy, whose page was found a page on in the copy the book opens now, is
    /// listed in the details' Notes tab at its page there, not the page it was made on. What was found is seeded, as in
    /// <see cref="ReviewRevisionAsync"/>; the note is deleted at the end, so later checks see the book as it was.
    /// </summary>
    static async Task ListMovedPageNoteAsync(IServiceProvider services, Window window)
    {
        // The lairs are the only book with two files; earlier checks may have renamed it.
        var lairs = (await services.GetRequiredService<LibraryQueries>().ListAsync(new LibraryFilter(OnlyWithCopies: true))).Single();
        var copies = await services.GetRequiredService<EntryStore>().GetCopiesAsync(lairs.EntryId);
        var current = copies.Single(c => c.IsCurrent).DocumentId;
        var other = copies.First(c => !c.IsCurrent).DocumentId;
        var notes = services.GetRequiredService<NotesService>();
        var note = await notes.AddPageNoteAsync(other, 0, 0, "The ledger names every lair.")
            ?? throw new InvalidOperationException("The page note on the lairs' other copy wasn't saved.");
        try
        {
            if (note.Range.FirstLabel != "1") throw new InvalidOperationException($"The note on the other copy's first page is on p. {note.Range.FirstLabel}.");
            await services.GetRequiredService<PageRefStore>().SaveChecksAsync([(note.Range.RefId, new PageRefCheck(PageCheck.Found, current, 1, 1))]);

            var shell = services.GetRequiredService<ShellViewModel>();
            services.GetRequiredService<SearchState>().Search("");
            shell.NavigateCommand.Execute(Route.Library);
            var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
            await WaitUntilAsync(window, () => library.Items.Any(i => i.EntryId == lairs.EntryId), () => "The lairs aren't in the Library.");
            await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.EntryId == lairs.EntryId));
            await WaitUntilAsync(window, () => library.Inspector?.Notes is { HasPageNotes: true }, () => "The details didn't load the lairs' page note.");
            var tab = Descendants<RadioButton>(window).FirstOrDefault(r => r.Name == "NotesTab");
            if (tab is not { IsVisible: true, IsEnabled: true }) throw new InvalidOperationException("The details don't show a Notes tab.");
            tab.IsChecked = true;
            await WaitUntilAsync(window, () => library.Inspector?.Notes?.PageNotes is [{ Pages: "p. 2", Place.State: PagePlaceState.OtherCopy }]
                    && Descendants<ItemsControl>(window).Any(i => i.Name == "BookPageNotes" && i.IsVisible && i.Items.Count == 1)
                    && Descendants<TextBlock>(window).Any(t => t.Text == "p. 2" && t.IsVisible),
                () => $"The details list the note at {library.Inspector?.Notes?.PageNotes.FirstOrDefault()?.Pages ?? "no page"}, not p. 2, where the book opens it.");
            library.Inspector!.IsNotesTab = false;
            library.CloseDetailsCommand.Execute(null);
            await Settle(window);
        }
        finally
        {
            await notes.DeletePageNoteAsync(note.Id);
        }
    }

    /// <summary>
    /// Owned elsewhere: the Library's "Add a book I own elsewhere" dialog makes a card with no file, whose inspector
    /// opens with Also own first and nothing to open; own:print finds it; Remove takes it away and Undo brings it back.
    /// The book is removed again at the end, so later checks see the library as it was.
    /// </summary>
    /// <summary>
    /// The details' heart marks a book; its cover shows the heart; the sidebar's Favorites opens the Library scoped to
    /// it, with a chip whose × shows the whole library; favorite:yes finds it; Home offers the way in; and the card
    /// menu's command unmarks it, leaving Favorites empty.
    /// </summary>
    static async Task ShowSummaryAsync(IServiceProvider services, Window window, int books)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var navigation = services.GetRequiredService<INavigationService>();
        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("The Home route didn't open Home.");
        var count = SummaryText.Plural(books, "book", "books");
        await WaitUntilAsync(window, () => home.TotalsText.StartsWith(count + ",", StringComparison.Ordinal),
            () => $"Home's line reads “{home.TotalsText}”, not {count}.");
        home.OpenSummaryCommand.Execute(null);
        await Settle(window);
        var page = shell.CurrentPage as SummaryViewModel ?? throw new InvalidOperationException("Home's link didn't open Summary.");
        await WaitUntilAsync(window, () => page.Page is { HasBooks: true, Folders.Bars.Count: > 0 } shown && shown.BooksText == count,
            () => $"Summary says “{page.Page?.BooksText}”, not {count}, or lists no folder.");
        if (!shell.NavItems.Single(n => n.Route == Route.Summary).IsActive) throw new InvalidOperationException("The sidebar doesn't mark Summary as the page shown.");
        await AuditAsync(window, "Summary");

        page.OpenCommand.Execute(SummaryPage.Everything);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { Items.Count: var shown } && shown == books && search.Text.Length == 0,
            () => "The hero line's count didn't open the whole Library.");
        navigation.GoBack();
        await Settle(window);

        var folder = page.Page!.Folders!.Bars[0];
        page.OpenCommand.Execute(folder.Link);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel library && library.Filters.FolderChoice.Value?.RootId == folder.Link!.Filter!.Folder
                && library.Items.Count.ToString("N0", CultureInfo.InvariantCulture) == folder.Count.Split(' ')[0],
            () => $"The bar for {folder.Label} didn't open the Library at its {folder.Count}.");
        navigation.GoBack();
        await Settle(window);

        page.OpenCommand.Execute(SummaryPage.NeverOpened);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel && search.Text == "opened:no",
            () => $"The books still waiting opened the Library searching “{search.Text}”.");
        search.Search("");
        navigation.GoBack();
        await Settle(window);
        navigation.GoBack();
        await Settle(window);
    }

    static async Task UseFavoritesAsync(IServiceProvider services, Window window, int books)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        shell.NavigateCommand.Execute(Route.Library);
        var page = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"The Library shows {page.Items.Count} books, not {books}.");
        var book = page.Items.First(i => !i.IsFavorite);

        await page.OpenDetailsCommand.ExecuteAsync(book);
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "FavoriteBook"), "details' heart");
        await WaitUntilAsync(window, () => book.IsFavorite && page.Items.Single(i => i.EntryId == book.EntryId).Entry.Favorite,
            () => "The details' heart didn't mark the book as a favorite in the index.");
        page.CloseDetailsCommand.Execute(null);
        await WaitUntilAsync(window, () => Descendants<Button>(window).Any(b => b.Name == "Heart" && b.IsVisible && ReferenceEquals(b.CommandParameter, book)),
            () => "The favorite's cover doesn't show its heart.");

        // A new library starts with Favorites pinned.
        var pins = Descendants<ItemsControl>(window).FirstOrDefault(i => i.Name == "Pinned");
        Click(pins is null ? null : Descendants<Button>(pins).FirstOrDefault(), "Favorites in the sidebar");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { Scope: not null, Items: [var only] } && only.EntryId == book.EntryId,
            () => "Favorites in the sidebar didn't open the Library with just the favorite.");
        var scoped = (LibraryViewModel)shell.CurrentPage!;
        if (scoped.Heading != "Favorites" || !shell.Pinned[0].IsActive || shell.NavItems.Single(n => n.Route == Route.Library).IsActive)
            throw new InvalidOperationException($"Favorites reads “{scoped.Heading}”, and the sidebar doesn't mark Favorites as the page shown.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "ClearScope"), "scope chip's ×");
        await WaitUntilAsync(window, () => !scoped.HasScope && scoped.Items.Count == books && shell.NavItems.Single(n => n.Route == Route.Library).IsActive,
            () => "The scope chip's × didn't show the whole library.");

        search.Search("favorite:yes");
        await WaitUntilAsync(window, () => scoped.IsSearching && scoped.Items is [var found] && found.EntryId == book.EntryId,
            () => "favorite:yes didn't find just the favorite.");
        search.Search("");
        await WaitUntilAsync(window, () => !scoped.IsSearching && scoped.Items.Count == books, () => "Clearing the search didn't bring the library back.");

        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        await WaitUntilAsync(window, () => home.HasBooks && home.RecentlyAdded.Count > 0 && home.Pins.Items is [{ Target.Kind: PinKind.Favorites }],
            () => "Home doesn't show the library and its Favorites pin.");
        await WaitUntilAsync(window, () => Descendants<Button>(window).Any(b => b.Name == "HomePin" && b.IsVisible), () => "Home's Favorites pin isn't showing.");
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "HomePin" && b.IsVisible), "Favorites pinned on Home");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { Scope: not null, Items.Count: 1 }, () => "Favorites on Home didn't open Favorites.");
        var fromHome = (LibraryViewModel)shell.CurrentPage!;

        // The card menu's command, as right-click > Remove from favorites runs it.
        BookCommands.ToggleFavorite.Execute(fromHome.Items[0], FindChild<Views.LibraryView>(window));
        await WaitUntilAsync(window, () => fromHome.IsEmpty && fromHome.EmptyTitle == LibraryScope.Favorites.EmptyTitle,
            () => "Unmarking the only favorite didn't leave Favorites empty.");
        shell.NavigateCommand.Execute(Route.Library);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { Scope: null } whole && whole.Items.Count == books && whole.Items.All(i => !i.IsFavorite),
            () => "The library didn't go back to how it was.");
    }

    /// <summary>
    /// A search and a filter saved, which is pinned in the sidebar and marked there; Unpin and Pin on its page; a
    /// changed filter offers Update saved search, whose Undo puts it back; its pin on Home opens it with its search and
    /// filter; the sidebar's Rename… renames it; Delete removes it and its pin with Undo, and it is deleted again at
    /// the end.
    /// </summary>
    static async Task UseSmartViewsAsync(IServiceProvider services, Window window, int books)
    {
        const string Query = "system:5e type:adventure";
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var views = services.GetRequiredService<SmartViewDirectory>();
        shell.NavigateCommand.Execute(Route.Library);
        var page = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await WaitUntilAsync(window, () => page.Items.Count == books && !page.SmartViews.CanSaveView, () => "The whole library offers Save view.");

        search.Search(Query);
        page.Filters.KindChoice = page.Filters.KindChoices.Single(c => c.Value == KindFilter.Books);
        await WaitUntilAsync(window, () => page.Items is [{ Title: "Haunted Inn" }] && page.SmartViews.CanSaveView, () => "The search and filter didn't offer Save view.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveView"), "Save view");
        await WaitUntilAsync(window, () => page.SmartViews.ViewDialog is not null && Shown(window, "SaveViewButton"), () => "Save view didn't ask for a name.");
        page.SmartViews.ViewDialog!.Name = "Haunted places";
        await AuditAsync(window, "the Save view dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveViewButton"), "the dialog's Save");
        await WaitUntilAsync(window, () => page.SmartViews.ActiveView is { Name: "Haunted places" } && shell.Pinned is [_, { Label: "Haunted places", IsActive: true }]
                && page.SmartViews.ViewUndo.Message is not null && !page.SmartViews.IsViewChanged,
            () => "Saving didn't make the page the saved search, pin it in the sidebar and mark it there.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PinView"), "Unpin the saved search");
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1 && page.PinLabel == "Pin" && page.SmartViews.IsView, () => "Unpin didn't take the search out of the sidebar.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PinView"), "Pin the saved search");
        await WaitUntilAsync(window, () => shell.Pinned is [_, { Label: "Haunted places", IsActive: true }] && page.PinLabel == "Unpin",
            () => "Pin didn't put the search back in the sidebar, marked.");

        // Unpinned, it is still in the Saved searches list, which pins it again.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PinView"), "Unpin the saved search");
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1 && page.PinLabel == "Pin", () => "Unpin didn't take the search out of the sidebar.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SavedSearches"), "Saved searches");
        var list = FindChild<Views.LibraryView>(window)?.SavedSearchesPopup ?? throw new InvalidOperationException("The Library has no Saved searches list.");
        await WaitUntilAsync(window, () => list.IsOpen && list.Child is { IsVisible: true } && page.SmartViews.SavedSearches is [{ Name: "Haunted places", IsPinned: false }],
            () => "Saved searches didn't list the unpinned search.");
        await Settle(window);
        Click(Descendants<Button>(list.Child).FirstOrDefault(b => b.Name == "PinSavedSearch"), "the list's Pin");
        await WaitUntilAsync(window, () => shell.Pinned is [_, { Label: "Haunted places", IsActive: true }] && page.SmartViews.SavedSearches is [{ IsPinned: true }] && list.IsOpen,
            () => "The list's Pin didn't put the search back in the sidebar.");
        page.SmartViews.IsSavedSearchesOpen = false;
        var viewId = page.SmartViews.ActiveView!.Id;
        var saved = SmartViewDefinition.Parse(views.Find(viewId)!.Definition);
        if (saved.Query != Query || saved.Kind != KindFilter.Books) throw new InvalidOperationException($"The view keeps “{saved.Query}” and {saved.Kind}.");

        // A changed filter offers Update view; its Undo puts the view back as it was.
        page.Filters.KindChoice = page.Filters.KindChoices[0];
        await WaitUntilAsync(window, () => page.SmartViews.IsViewChanged && Shown(window, "UpdateView"), () => "Changing the filter didn't offer Update view.");
        await AuditAsync(window, "a saved search that was changed");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UpdateView"), "Update view");
        await WaitUntilAsync(window, () => !page.SmartViews.IsViewChanged && SmartViewDefinition.Parse(views.Find(viewId)!.Definition).Kind == KindFilter.All && page.SmartViews.ViewUndo.HasUndo
                && Shown(window, "UndoView"),
            () => "Update view didn't keep the change in the view.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoView"), "Undo the update");
        await WaitUntilAsync(window, () => SmartViewDefinition.Parse(views.Find(viewId)!.Definition).Kind == KindFilter.Books && page.SmartViews.IsViewChanged,
            () => "Undo didn't put the view back.");

        // Leaving the view: the sidebar's Library is the whole library again, without the view's search.
        shell.NavigateCommand.Execute(Route.Library);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { SmartViews.ActiveView: null, Scope: null } whole && whole.Items.Count == books
                && search.Text.Length == 0,
            () => "The sidebar's Library didn't show the whole library after the view.");
        var whole = (LibraryViewModel)shell.CurrentPage!;
        whole.Filters.KindChoice = whole.Filters.KindChoices[0];

        // Its pin on Home opens it with its search and filter.
        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        // Home draws its pins after they load, so the button is waited for until it shows, not only the pin.
        await WaitUntilAsync(window, () => home.Pins.Items is [_, { Label: "Haunted places" }]
                && Descendants<Button>(window).Any(b => b.Name == "HomePin" && Equals(b.Content, "Haunted places") && b.IsVisible),
            () => "Home doesn't show the saved search's pin.");
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "HomePin" && Equals(b.Content, "Haunted places") && b.IsVisible), "the saved search on Home");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { SmartViews.ActiveView.Name: "Haunted places", SmartViews.IsViewChanged: false, Items: [{ Title: "Haunted Inn" }] } shown
                && shown.Filters.KindChoice.Value == KindFilter.Books && search.Text == Query && shell.Pinned[1].IsActive,
            () => "The saved search on Home didn't open with its search and filter.");
        page = (LibraryViewModel)shell.CurrentPage!;

        // The sidebar's right-click Rename… asks on the view's page.
        await shell.RenameViewCommand.ExecuteAsync(shell.Pinned[1]);
        await WaitUntilAsync(window, () => page.SmartViews.ViewDialog is not null && Shown(window, "SaveViewButton"), () => "Rename… didn't ask for a name.");
        page.SmartViews.ViewDialog!.Name = "Haunted inns";
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveViewButton"), "the dialog's Save");
        await WaitUntilAsync(window, () => shell.Pinned is [_, { Label: "Haunted inns" }] && page.Heading == "Haunted inns" && Shown(window, "DeleteView"),
            () => "Rename didn't rename the search in the sidebar and on its page.");

        // Delete takes the view away, never a book; Undo brings it back.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "DeleteView"), "Delete the saved search");
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1 && !page.SmartViews.IsView && page.SmartViews.ViewUndo.HasUndo && page.Items.Count == 1 && Shown(window, "UndoView"),
            () => "Delete didn't take the search out of the sidebar and leave its books shown.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoView"), "Undo the delete");
        await WaitUntilAsync(window, () => shell.Pinned is [_, { Label: "Haunted inns" }] && page.SmartViews.IsView, () => "Undo didn't bring the search back, pinned.");
        await page.SmartViews.DeleteViewCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1 && views.All.Count == 0, () => "The search wasn't deleted at the end.");
        page.Filters.KindChoice = page.Filters.KindChoices[0];
        search.Search("");
        shell.NavigateCommand.Execute(Route.Library);
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { SmartViews.ActiveView: null } last && last.Items.Count == books,
            () => "The library didn't go back to how it was.");
    }

    /// <summary>
    /// A collection made on Collections, with a Maps collection inside it; books added from Select mode and from a
    /// card's menu, with Undo; the collection's page showing its books and its sub-collection's, and only its own with
    /// the switch; collection:"name"; the details' chips; Pin (on Home) and Rename; and Delete with Undo.
    /// </summary>
    static async Task UseCollectionsAsync(IServiceProvider services, Window window, int books)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var collections = services.GetRequiredService<CollectionsService>();
        shell.NavigateCommand.Execute(Route.Collections);
        var page = shell.CurrentPage as CollectionsViewModel ?? throw new InvalidOperationException("The Collections route didn't open Collections.");
        await WaitUntilAsync(window, () => page.IsLoaded && !page.HasCollections, () => "Collections didn't open empty.");

        // New collection: named in the dialog, then opened, empty.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "NewCollection"), "New collection");
        await WaitUntilAsync(window, () => page.Actions.Dialog is { IsNaming: true }, () => "New collection didn't ask for a name.");
        page.Actions.Dialog!.Name = "Winter campaign";
        await Settle(window);
        await AuditAsync(window, "the New collection dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveButton" && b.IsVisible), "Create");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { IsCollection: true, IsEmpty: true },
            () => "Create didn't open the new collection, empty.");
        var campaign = (LibraryViewModel)shell.CurrentPage!;
        if (campaign.Heading != "Winter campaign" || !shell.NavItems.Single(n => n.Route == Route.Collections).IsActive || shell.Section != "Collections")
            throw new InvalidOperationException($"The collection reads “{campaign.Heading}” under {shell.Section}, and the sidebar doesn't mark Collections.");
        var campaignId = campaign.Scope!.CollectionId!.Value;

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "NewSubCollection"), "the collection's New collection");
        await WaitUntilAsync(window, () => campaign.Collections.Dialog is { IsNaming: true }, () => "New collection in a collection didn't ask for a name.");
        campaign.Collections.Dialog!.Name = "Maps";
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveButton" && b.IsVisible), "Create");
        await WaitUntilAsync(window, () => campaign.SubCollections is [{ Name: "Maps" }], () => "The new collection didn't show inside the first.");
        var mapsId = campaign.SubCollections[0].Id;
        await AuditAsync(window, "a collection's page, with a collection inside");

        // Select mode in the whole library: two books into Maps, through the selection's own menu.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "ClearScope"), "scope chip's ×");
        await WaitUntilAsync(window, () => !campaign.HasScope && campaign.Items.Count == books, () => "The scope chip's × didn't show the whole library.");
        campaign.Selection.StartSelectingCommand.Execute(null);
        campaign.Selection.Books.Toggle(campaign.Items[0]);
        campaign.Selection.Books.Toggle(campaign.Items[1]);
        await Settle(window);
        var addSelected = Descendants<Button>(window).FirstOrDefault(b => b.Name == "AddSelectedToCollection");
        Click(addSelected, "Select mode's Add to collection");
        await WaitUntilAsync(window, () => addSelected!.ContextMenu is { IsOpen: true, Items.Count: >= 2 }, () => "Add to collection didn't open its menu of collections.");
        addSelected!.ContextMenu!.IsOpen = false;
        var toMaps = ((ICollectionChoices)campaign).MenuChoices.Single(c => c.CollectionId == mapsId);
        campaign.AddSelectedToCollectionCommand.Execute(new CollectionRequest(campaign, toMaps));
        await WaitUntilAsync(window, () => campaign.Collections.Undo.Message == "Added 2 books to Maps." && !campaign.Selection.Books.HasAny,
            () => $"Adding the selection said “{campaign.Collections.Undo.Message}” and left {campaign.Selection.Books.Summary}.");
        campaign.Selection.StopSelectingCommand.Execute(null);

        // A card's menu: a third book into the campaign itself, undone and done again.
        var third = campaign.Items[2];
        var toCampaign = ((ICollectionChoices)campaign).MenuChoices.Single(c => c.CollectionId == campaignId);
        BookCommands.AddToCollection.Execute(new CollectionRequest(third, toCampaign), FindChild<Views.LibraryView>(window));
        // The selection's "Added 2 books to Maps." is still shown with its Undo, so wait for this add's own note.
        await WaitUntilAsync(window, () => campaign.Collections.Undo is { HasUndo: true, Message: { } note } && note.StartsWith("Added ", StringComparison.Ordinal)
                && note.EndsWith(" to Winter campaign.", StringComparison.Ordinal),
            () => $"The card menu's Add to collection said “{campaign.Collections.Undo.Message}”.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoCollection"), "Undo");
        // Undo has finished once its note is gone and the collections have reloaded.
        await WaitUntilAsync(window, () => campaign.Collections.Undo is { Message: null, UndoCommand.IsRunning: false }, () => "Undo didn't finish.");
        campaign.AddToCollection(new CollectionRequest(third, toCampaign));
        await WaitUntilAsync(window, () => campaign.Collections.Undo.HasUndo, () => $"Adding the third book again said “{campaign.Collections.Undo.Message}”.");

        search.Search("collection:\"winter campaign\"");
        await WaitUntilAsync(window, () => campaign.IsSearching && campaign.Items.Count == 3, () => $"collection:\"winter campaign\" found {campaign.Items.Count} books, not 3.");
        search.Search("");
        await WaitUntilAsync(window, () => !campaign.IsSearching && campaign.Items.Count == books, () => "Clearing the search didn't bring the library back.");

        // The collection's card on Collections opens its page: its books and Maps', or only its own.
        shell.NavigateCommand.Execute(Route.Collections);
        page = shell.CurrentPage as CollectionsViewModel ?? throw new InvalidOperationException("Collections didn't open.");
        await WaitUntilAsync(window, () => page.Cards is [{ CountLabel: "3 books · 1 collection" }], () => "Collections doesn't show the campaign's card with its count.");
        await AuditAsync(window, "Collections with a collection");
        var cards = Descendants<ItemsControl>(window).FirstOrDefault(i => i.Name == "CollectionCards");
        Click(cards is null ? null : Descendants<Button>(cards).FirstOrDefault(b => b.Name == "Card"), "the campaign's card");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { IsCollection: true, Items.Count: 3, HasSubCollections: true },
            () => "The campaign's card didn't open its three books with Maps above them.");
        var opened = (LibraryViewModel)shell.CurrentPage!;
        opened.OnlyAddedHere = true;
        await WaitUntilAsync(window, () => opened.Items is [var own] && own.EntryId == third.EntryId, () => "Only books added here didn't leave just the third book.");
        opened.OnlyAddedHere = false;
        await WaitUntilAsync(window, () => opened.Items.Count == 3, () => "Turning the switch off didn't bring Maps' books back.");

        // The details list the collections the book was added to; a chip's × takes it out.
        await opened.OpenDetailsCommand.ExecuteAsync(opened.Items.Single(i => i.EntryId == third.EntryId));
        await WaitUntilAsync(window, () => opened.Inspector is { Collections: [{ Name: "Winter campaign" }] }, () => "The details don't list the book's collection.");
        var chips = Descendants<ItemsControl>(window).FirstOrDefault(i => i.Name == "BookCollections");
        Click(chips is null ? null : Descendants<Button>(chips).LastOrDefault(), "the chip's ×");
        await WaitUntilAsync(window, () => opened.Inspector is { HasCollections: false } && opened.Items.Count == 2, () => "The chip's × didn't take the book out.");
        opened.CloseDetailsCommand.Execute(null);

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PinCollection"), "Pin");
        await WaitUntilAsync(window, () => opened.PinLabel == "Unpin" && shell.Pinned is [_, { Label: "Winter campaign", IsActive: true }],
            () => "Pin didn't pin the collection in the sidebar, marked as the page shown.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "RenameCollection"), "Rename");
        await WaitUntilAsync(window, () => opened.Collections.Dialog is { IsNaming: true, Name: "Winter campaign" }, () => "Rename didn't ask for the new name.");
        opened.Collections.Dialog!.Name = "Spring campaign";
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveButton" && b.IsVisible), "Save");
        await WaitUntilAsync(window, () => opened.Heading == "Spring campaign" && shell.Title == "Spring campaign", () => $"Rename left the heading “{opened.Heading}”.");

        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        await WaitUntilAsync(window, () => home.Pins.Items is [_, { Label: "Spring campaign" }]
                && Descendants<Button>(window).Any(b => b.Name == "HomePin" && Equals(b.Content, "Spring campaign") && b.IsVisible),
            () => "Home doesn't show the pinned collection, renamed.");
        await AuditAsync(window, "Home with a pinned collection");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "HomePin" && Equals(b.Content, "Spring campaign") && b.IsVisible), "the pinned collection on Home");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { IsCollection: true, Heading: "Spring campaign" }, () => "The pin on Home didn't open the collection.");

        // Delete: Collections again, with Maps moved up and Undo bringing the campaign back around it.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "DeleteCollection"), "Delete");
        await WaitUntilAsync(window, () => shell.CurrentPage is CollectionsViewModel { Actions.Undo.HasUndo: true } c && c.Cards is [{ Name: "Maps" }],
            () => "Delete didn't go to Collections with Maps moved up and an Undo.");
        page = (CollectionsViewModel)shell.CurrentPage!;
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoCollection"), "Undo");
        await WaitUntilAsync(window, () => page.Cards is [{ Name: "Spring campaign", CountLabel: "2 books · 1 collection" }] && shell.Pinned is [_, { Label: "Spring campaign" }],
            () => "Undo didn't bring the campaign back around Maps, pinned.");

        // Leave the library as it was for the checks after this one.
        await collections.DeleteAsync(mapsId);
        await collections.DeleteAsync(campaignId);
        await WaitUntilAsync(window, () => !page.HasCollections && shell.Pinned.Count == 1, () => "The smoke test's collections and their pin didn't go.");
    }

    /// <summary>
    /// A book pinned from its menu shows in the sidebar by its title; Favorites moves below it with Alt+Down and back
    /// with Move up; the book's details offer Unpin, which takes it out; pinned again, the sidebar's Unpin takes it out
    /// too.
    /// </summary>
    static async Task UsePinsAsync(IServiceProvider services, Window window, int books)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        shell.NavigateCommand.Execute(Route.Library);
        var page = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await WaitUntilAsync(window, () => page.Items.Count == books && shell.Pinned.Count == 1, () => "The Library or the sidebar isn't as the checks left it.");
        var book = page.Items.First(i => !i.IsPack && !i.IsElsewhere);

        // The card menu's command, as right-click > Pin runs it.
        BookCommands.TogglePin.Execute(book, FindChild<Views.LibraryView>(window));
        await WaitUntilAsync(window, () => shell.Pinned is [_, { Target.Kind: PinKind.Entry } pin] && pin.Label == book.Title,
            () => "Pin didn't put the book in the sidebar under its title.");
        await AuditAsync(window, "the sidebar with a pinned book");

        // Alt+Down on Favorites moves it below the book, and its menu's Move up moves it back.
        await Settle(window);
        var favorites = Descendants<Button>(window).FirstOrDefault(b => b is { Name: "Pin", DataContext: PinnedItemViewModel { Target.Kind: PinKind.Favorites } })
            ?? throw new InvalidOperationException("There is no Favorites pin in the sidebar.");
        var altDown = favorites.InputBindings.OfType<KeyBinding>().FirstOrDefault(k => k is { Key: Key.Down, Modifiers: ModifierKeys.Alt })
            ?? throw new InvalidOperationException("The Favorites pin has no Alt+Down.");
        if (!altDown.Command.CanExecute(altDown.CommandParameter)) throw new InvalidOperationException("Alt+Down can't move Favorites down.");
        altDown.Command.Execute(altDown.CommandParameter);
        await WaitUntilAsync(window, () => shell.Pinned is [{ Target.Kind: PinKind.Entry }, { Target.Kind: PinKind.Favorites }],
            () => "Alt+Down didn't move Favorites below the book.");
        if (window.IsActive)
            await WaitUntilAsync(window, () => Keyboard.FocusedElement is Button { Name: "Pin", DataContext: PinnedItemViewModel { Target.Kind: PinKind.Favorites } },
                () => "The keyboard didn't stay on Favorites after it moved.");
        if (shell.MovePinDownCommand.CanExecute(shell.Pinned[1])) throw new InvalidOperationException("Move down is offered for the last pin.");
        await shell.MovePinUpCommand.ExecuteAsync(shell.Pinned[1]);
        await WaitUntilAsync(window, () => shell.Pinned is [{ Target.Kind: PinKind.Favorites }, { Target.Kind: PinKind.Entry }],
            () => "Move up didn't put Favorites back on top.");

        await page.OpenDetailsCommand.ExecuteAsync(book);
        await WaitUntilAsync(window, () => page.Inspector?.PinLabel == "Unpin" && Shown(window, "PinBook"), () => "The details don't offer Unpin for the pinned book.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PinBook"), "the details' Unpin");
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1 && page.Inspector?.PinLabel == "Pin", () => "The details' Unpin didn't take the book out of the sidebar.");
        page.CloseDetailsCommand.Execute(null);

        BookCommands.TogglePin.Execute(book, FindChild<Views.LibraryView>(window));
        await WaitUntilAsync(window, () => shell.Pinned.Count == 2, () => "Pin didn't pin the book again.");
        await shell.UnpinCommand.ExecuteAsync(shell.Pinned[1]);
        await WaitUntilAsync(window, () => shell.Pinned.Count == 1, () => "The sidebar's Unpin didn't take the book out.");
    }

    /// <summary>
    /// A PDF opened from the Library, left on its second page, opens there again next time; Home lists it under
    /// Recently opened; and a search hit still opens at its own page.
    /// </summary>
    /// <summary>
    /// The book's own note typed in the details' Notes tab and found by a word from it; a page note added in the reader
    /// with Note, shown in its notes panel, deleted with Undo, listed in the details and found by a word from it; then
    /// both cleared.
    /// </summary>
    static async Task UseNotesAsync(IServiceProvider services, Window window, long documentId)
    {
        const string Word = "quillwort";
        const string PageWord = "hornwrack";
        var shell = services.GetRequiredService<ShellViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var navigation = services.GetRequiredService<INavigationService>();
        var notes = services.GetRequiredService<NotesService>();
        var reading = services.GetRequiredService<ReadingService>();
        var kept = await reading.GetPositionAsync(documentId);
        shell.NavigateCommand.Execute(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke PDF isn't in the Library.");
        await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == documentId));
        await WaitUntilAsync(window, () => library.Inspector?.Notes is not null, () => "The details didn't load the book's notes.");
        var inspector = library.Inspector!;
        var entryId = inspector.Notes!.EntryId;

        var tab = Descendants<RadioButton>(window).FirstOrDefault(r => r.Name == "NotesTab");
        if (tab is not { IsVisible: true }) throw new InvalidOperationException("The details don't show a Notes tab.");
        tab.IsChecked = true;
        await WaitUntilAsync(window, () => inspector.IsNotesTab && Descendants<TextBox>(window).Any(t => t.Name == "EntryNote" && t.IsVisible),
            () => "The Notes tab didn't show the book's note.");
        await AuditAsync(window, "a book's details, Notes tab");
        Descendants<TextBox>(window).First(t => t.Name == "EntryNote").Text = $"Ask the {Word} gargoyle about the bell.";
        search.Search(Word);
        await WaitUntilAsync(window, () => library.Items is [{ } found] && found.DocumentId == documentId, () => $"Searching “{Word}” didn't find the book by its note.");
        search.Search("");

        // A page note, added in the reader on the page in view.
        await library.OpenBookCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == documentId));
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf && !viewer.Notes.HasNotes && Shown(window, "AddNote"), () => "The PDF didn't open, or it already has page notes.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "AddNote"), "the reader's Note");
        await WaitUntilAsync(window, () => viewer.Notes.Dialog is not null && Shown(window, "SaveNoteButton"), () => "Note didn't ask for the note.");
        viewer.Notes.Dialog!.Text = $"The bell rings at midnight in the {PageWord} tower.";
        await Settle(window);
        await AuditAsync(window, "the reader's page note dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveNoteButton"), "the dialog's Save note");
        await WaitUntilAsync(window, () => viewer.Notes.Dialog is null && viewer.Notes.Items is [{ Text: var saved }] && saved.Contains(PageWord, StringComparison.Ordinal) && viewer.NotesVisible
                && Descendants<ItemsControl>(window).Any(i => i.Name == "ReaderPageNotes" && i.IsVisible && i.Items.Count == 1),
            () => "Saving didn't show the note in the reader's notes panel.");

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "DeleteNote"), "Delete this note");
        await WaitUntilAsync(window, () => viewer.Notes.Items.Count == 0 && viewer.Notes.Undo.HasUndo && Shown(window, "UndoNote"), () => "Delete didn't take the note away with Undo.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoNote"), "Undo the delete");
        await WaitUntilAsync(window, () => viewer.Notes.Items.Count == 1, () => "Undo didn't bring the note back.");
        await AuditAsync(window, "the reader with its notes panel");
        navigation.GoBack();
        await Settle(window);

        // The details list the page note under the book's own.
        library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("Back didn't return to the Library.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The Library didn't show the smoke PDF again.");
        await library.OpenDetailsCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == documentId));
        await WaitUntilAsync(window, () => library.Inspector?.Notes is { HasPageNotes: true } shown && shown.Text.Contains(Word, StringComparison.Ordinal),
            () => "The details don't list the page note under the book's note.");

        // A word only the page note has finds the book too.
        library.Inspector!.IsNotesTab = false;
        library.CloseDetailsCommand.Execute(null);
        await Settle(window);
        search.Search(PageWord);
        await WaitUntilAsync(window, () => library.Items is [{ } byPage] && byPage.DocumentId == documentId, () => $"Searching “{PageWord}” didn't find the book by its page note.");
        search.Search("");

        // Clear both, so later checks see the book as it was.
        foreach (var note in await notes.GetPageNotesAsync(entryId)) await notes.DeletePageNoteAsync(note.Id);
        await notes.SetEntryNoteAsync(entryId, "");
        // The reader can settle on another page of the short smoke PDF as the notes panel changes its width; put the
        // book's kept place back for the session check that follows.
        await reading.SavePositionAsync(documentId, kept);
        search.Search(Word);
        await WaitUntilAsync(window, () => library.Items.Count == 0, () => "The cleared note still finds the book.");
        search.Search(PageWord);
        await WaitUntilAsync(window, () => library.Items.Count == 0, () => "The deleted page note still finds the book.");
        search.Search("");
    }

    static async Task ResumeBookAsync(IServiceProvider services, Window window, long documentId)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var navigation = services.GetRequiredService<INavigationService>();
        var reading = services.GetRequiredService<ReadingService>();
        shell.NavigateCommand.Execute(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke PDF isn't in the Library.");
        var book = library.Items.First(i => i.DocumentId == documentId);

        await library.OpenBookCommand.ExecuteAsync(book);
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf || viewer.Mode == ViewerMode.Problem, () => $"The PDF didn't open (still {viewer.Mode}).");
        if (!viewer.IsPdf) throw new InvalidOperationException($"The PDF didn't open: {viewer.EmptyTitle} {viewer.EmptyMessage}");
        viewer.PageEntry = "i";
        viewer.GoToPageCommand.Execute(null);
        await WaitUntilAsync(window, () => viewer.CurrentPageIndex == 0, () => "Going to page i didn't show the first page.");
        viewer.PageEntry = "1";
        viewer.GoToPageCommand.Execute(null);
        await WaitUntilAsync(window, () => viewer.CurrentPageIndex == 1, () => "Going to page 1 didn't show it.");
        await WaitUntilAsync(window, () => viewer.ToggleFavoriteCommand.CanExecute(null), () => "The reader's heart isn't ready.");
        navigation.GoBack();
        await Settle(window);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await reading.GetPositionAsync(documentId) != 1)
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Leaving the book didn't keep its page.");
            await Task.Delay(100);
        }

        await library.OpenBookCommand.ExecuteAsync(book);
        var again = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer again.");
        await WaitUntilAsync(window, () => again.IsPdf && again.CurrentPageIndex == 1 && again.Notice is { } notice && notice.Contains("where you left off", StringComparison.Ordinal),
            () => $"The book opened at page index {again.CurrentPageIndex}, not where it was left ({again.Notice}).");
        navigation.GoBack();
        await Settle(window);

        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        await WaitUntilAsync(window, () => home.HasRecentlyOpened && home.RecentlyOpened[0].DocumentId == documentId,
            () => "Home doesn't list the book first under Recently opened.");
        await AuditAsync(window, "Home with a book opened lately");
        var cover = Descendants<ItemsControl>(window).FirstOrDefault(i => i.Name == "RecentlyOpened") is { } row ? Descendants<Button>(row).FirstOrDefault(b => b.Name == "Card") : null;
        Click(cover, "Recently opened cover");
        await WaitUntilAsync(window, () => shell.CurrentPage is LibraryViewModel { Inspector.Item: var item } && item.DocumentId == documentId,
            () => "A cover on Home didn't open its details in the Library.");
        ((LibraryViewModel)shell.CurrentPage!).CloseDetailsCommand.Execute(null);
        navigation.GoBack();
        await Settle(window);
    }

    /// <summary>
    /// New session on Sessions makes a binder and opens it, empty. In the reader, Add pages… adds pages i to 1 with a
    /// label and Add page adds the page in view, called after its bookmark. Home shows the binder under Continue
    /// preparing, which opens its reader. Edit binder lists both items in order; Move down swaps them and keeps their
    /// labels; an item opens at its first page and leaves the book's kept place alone; Done goes back to the reader.
    /// There Next opens the second item at its first page, a page is renamed in the list (F2, Enter), Add this page
    /// adds the page in view after the item in hand with its name ready to type, and a change made elsewhere shows. Pop
    /// out moves the binder to a window of its own, which opening it again brings forward, and Return to main window
    /// brings it back at the same item. A section is added; Delete goes to Binders with Undo, which brings the binder
    /// back.
    /// </summary>
    static async Task UseSessionPacksAsync(IServiceProvider services, Window window, long documentId)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var navigation = services.GetRequiredService<INavigationService>();
        var reading = services.GetRequiredService<ReadingService>();
        var sessions = services.GetRequiredService<SessionsService>();
        var kept = await reading.GetPositionAsync(documentId);

        shell.NavigateCommand.Execute(Route.Sessions);
        var list = shell.CurrentPage as SessionsViewModel ?? throw new InvalidOperationException("The Sessions route didn't open Sessions.");
        await WaitUntilAsync(window, () => list.IsLoaded, () => "Sessions didn't load.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "NewSession" && b.IsVisible), "New session");
        await WaitUntilAsync(window, () => list.Actions.Dialog is { IsNaming: true, ShowsDate: true }, () => "New session didn't ask for a title and date.");
        list.Actions.Dialog!.Title = "The midnight bell";
        list.Actions.Dialog.DateText = DateOnly.FromDateTime(DateTime.Today.AddDays(7)).ToString("d", CultureInfo.CurrentCulture);
        await Settle(window);
        await AuditAsync(window, "the New session dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveSession" && b.IsVisible), "Create");
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true, HasItems: false, Pack.Title: "The midnight bell" },
            () => "Create didn't open the new binder, empty.");
        var packId = ((SessionReaderViewModel)shell.CurrentPage!).PackId;

        // The reader: Add pages… from Add to binder's menu, then the page in view to the binder the menu names.
        shell.NavigateCommand.Execute(Route.Library);
        var library = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open.");
        await WaitUntilAsync(window, () => library.Items.Any(i => i.DocumentId == documentId), () => "The smoke PDF isn't in the Library.");
        await library.OpenBookCommand.ExecuteAsync(library.Items.First(i => i.DocumentId == documentId));
        var viewer = shell.CurrentPage as ViewerViewModel ?? throw new InvalidOperationException("Open didn't open the viewer.");
        await WaitUntilAsync(window, () => viewer.IsPdf && viewer.CanAddToBinder, () => $"The PDF didn't open for Add to binder (still {viewer.Mode}).");
        var menuButton = Descendants<Button>(window).FirstOrDefault(b => b.Name == "AddToBinder");
        Click(menuButton, "Add to binder");
        await WaitUntilAsync(window, () => menuButton!.ContextMenu is { IsOpen: true, Items.Count: >= 3 }, () => "Add to binder's menu didn't list the binders and Add pages….");
        var toBinder = menuButton!.ContextMenu!.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Header, "The midnight bell"))
            ?? throw new InvalidOperationException("Add to binder's menu didn't name the binder.");
        menuButton.ContextMenu.IsOpen = false;
        await viewer.AddPagesCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => viewer.Sessions.Dialog is { IsPages: true, Pack: not null }, () => "Add pages… didn't ask which pages.");
        var dialog = viewer.Sessions.Dialog!;
        if (dialog.Pack!.Value != packId) throw new InvalidOperationException("Add pages… didn't offer the current session first.");
        dialog.From = "i";
        dialog.To = "1";
        dialog.Label = "Warehouse ambush";
        await Settle(window);
        await AuditAsync(window, "the reader's Add pages dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "AddPagesButton" && b.IsVisible), "Add");
        await WaitUntilAsync(window, () => viewer.Sessions is { Dialog: null, Undo: { HasUndo: true, Message: "Added Warehouse ambush to The midnight bell." } },
            () => $"Add pages… said “{viewer.Sessions.Undo.Message}”.");
        var pageInView = viewer.CurrentPageIndex;
        toBinder.Command.Execute(toBinder.CommandParameter);
        await WaitUntilAsync(window, () => viewer.Sessions.Undo.Message is { } note && note.StartsWith("Added page ", StringComparison.Ordinal),
            () => $"Add to binder said “{viewer.Sessions.Undo.Message}”.");
        navigation.GoBack();
        await Settle(window);

        // Current binder on Home opens the binder's reader; Edit binder lists both items in order, with their labels.
        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        await WaitUntilAsync(window, () => home.ContinuePreparing is { Title: "The midnight bell", CountLabel: "2 items" },
            () => "Home doesn't show the binder under Current binder.");
        var card = Descendants<ContentControl>(window).FirstOrDefault(c => c.Name == "ContinuePreparing");
        Click(card is null ? null : Descendants<Button>(card).FirstOrDefault(b => b.Name == "Card"), "Current binder's card");
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true, HasItems: true, Current: not null },
            () => "Current binder didn't open the binder's reader.");
        var reader = (SessionReaderViewModel)shell.CurrentPage!;
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "EditBinder"), "Edit binder");
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionPackViewModel { IsLoaded: true, HasItems: true }, () => "Edit binder didn't open the binder's list.");
        var pack = (SessionPackViewModel)shell.CurrentPage!;
        static IReadOnlyList<SessionItemRow> Items(SessionPackViewModel p) => [.. p.Rows.OfType<SessionItemRow>()];
        await WaitUntilAsync(window, () => Items(pack) is [{ Heading: "Warehouse ambush" } first, var second] && first.Where.EndsWith("p. i–1", StringComparison.Ordinal)
                && second.Item.Range is { IsSinglePage: true } range && range.FirstPdfPage == pageInView,
            () => $"The session lists {string.Join(", ", Items(pack).Select(i => $"{i.Heading} ({i.Where})"))}.");
        var rows = Descendants<Border>(window).Where(b => b.Name == "ItemRow").ToList();
        Click(rows.Count > 0 ? Descendants<Button>(rows[0]).FirstOrDefault(b => b.Name == "MoveItemDown") : null, "Move down");
        await WaitUntilAsync(window, () => Items(pack) is [{ Number: "01" } moved, { Heading: "Warehouse ambush", Number: "02" }] && moved.Heading != "Warehouse ambush",
            () => "Move down didn't swap the two items, keeping their labels.");
        await AuditAsync(window, "a session's page with two items");

        // Opening an item: its first page, and the book's kept place stays where it was.
        rows = [.. Descendants<Border>(window).Where(b => b.Name == "ItemRow")];
        Click(rows.Count > 1 ? Descendants<Button>(rows[1]).FirstOrDefault(b => b.Name == "OpenItem") : null, "Open Warehouse ambush");
        await WaitUntilAsync(window, () => shell.CurrentPage is ViewerViewModel { IsPdf: true, CurrentPageIndex: 0 }, () => "The item didn't open at page i.");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        navigation.GoBack();
        await Settle(window);
        if (await reading.GetPositionAsync(documentId) != kept) throw new InvalidOperationException("Opening a session item moved the book's kept place.");

        // Done goes back to the reader, still at the item in hand, which the move made the second; Previous and Next
        // follow the new order, each opening its item at its first page.
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionPackViewModel { IsLoaded: true, HasItems: true }, () => "Back didn't return to the binder's list.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "DoneEditing"), "Done");
        await WaitUntilAsync(window, () => shell.CurrentPage == reader && reader is { Current.Heading: "Warehouse ambush", Counter: "p. i–1 · 2 of 2", Viewer.IsPdf: true },
            () => $"Done didn't go back to the binder's reader at Warehouse ambush (showing {shell.CurrentPage?.GetType().Name}, at {reader.Current?.Heading}, "
                + $"{reader.Counter}, reader {reader.Viewer.Mode}).");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PreviousItem"), "Previous");
        await WaitUntilAsync(window, () => reader.Counter == "p. 1 · 1 of 2" && !reader.PreviousItemCommand.CanExecute(null),
            () => $"Previous didn't open the binder's first item ({reader.Counter}).");
        // The thumbnail strip marks the item's pages and only those; it has its pages even while it's hidden.
        await WaitUntilAsync(window, () => reader.Viewer.Strip.Pages is { Count: 2 } thumbnails && thumbnails.All(t => t.InItem == (t.Index == pageInView)),
            () => "The thumbnail strip doesn't mark just the first item's page.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "NextItem"), "Next");
        await WaitUntilAsync(window, () => reader is { Current.Heading: "Warehouse ambush", Viewer.CurrentPageIndex: 0, Counter: "p. i–1 · 2 of 2" }
                && !reader.NextItemCommand.CanExecute(null),
            () => $"Next didn't open Warehouse ambush at page i ({reader.Counter}, page index {reader.Viewer.CurrentPageIndex}).");
        await WaitUntilAsync(window, () => reader.Viewer.Strip.Pages is { Count: 2 } thumbnails && thumbnails.All(t => t.InItem),
            () => "The thumbnail strip doesn't mark both of Warehouse ambush's pages.");
        await AuditAsync(window, "a binder's reader");

        // Renaming the page in hand in the list: its name in a box with the keyboard, then Enter saves it.
        var ambush = reader.Current!;
        reader.RenameItemCommand.Execute(ambush);
        // Focus rather than keyboard focus: the window may not have the keyboard on a build machine.
        await WaitUntilAsync(window, () => Descendants<TextBox>(window).FirstOrDefault(t => t.Name == "RenameBox" && t.IsVisible) is { IsFocused: true, Text: "Warehouse ambush" },
            () => "Rename didn't put the page's name in a box to type over.");
        var renameBox = Descendants<TextBox>(window).First(t => t.Name == "RenameBox" && t.IsVisible);
        renameBox.Text = "Docks ambush";
        Press(renameBox, Key.Enter);
        await WaitUntilAsync(window, () => reader.Current is { Heading: "Docks ambush", IsRenaming: false }, () => "Enter didn't rename the page in the list.");
        for (var tries = 0; (await sessions.GetAsync(packId))?.Items.Any(i => i.Label == "Docks ambush") != true; tries++)
        {
            if (tries == 50) throw new InvalidOperationException("The page's new name wasn't saved.");
            await Task.Delay(100);
        }

        // Add this page, from the first item: the page in view goes right after it, with its name ready to type; Esc keeps it.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PreviousItem"), "Previous");
        await WaitUntilAsync(window, () => reader.Counter == "p. 1 · 1 of 2" && reader.Viewer.IsPdf, () => "Previous didn't go back to the first item.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "AddBinderPage"), "Add this page");
        await WaitUntilAsync(window, () => reader.Rows.OfType<SessionItemRow>().ToList() is [_, { IsRenaming: true } added, { Heading: "Docks ambush" }] && reader.Current == added,
            () => $"Add this page didn't add the page after the item in hand, ready to rename ({string.Join(", ", reader.Rows.OfType<SessionItemRow>().Select(i => i.Heading))}).");
        renameBox = Descendants<TextBox>(window).First(t => t.Name == "RenameBox" && t.IsVisible);
        Press(renameBox, Key.Escape);
        await WaitUntilAsync(window, () => reader.Current is { IsRenaming: false }, () => "Esc didn't close the name's box.");
        // A change made somewhere else shows in the reader's list: the added page is removed again.
        await sessions.RemoveItemsAsync([reader.Current!.Id]);
        await WaitUntilAsync(window, () => reader.Rows.OfType<SessionItemRow>().Count() == 2 && reader.Current is not null,
            () => "The binder's reader didn't show a page removed elsewhere.");

        // Pop out: the binder moves to a window of its own at the same item; opening it again brings that window forward.
        var windows = services.GetRequiredService<ReaderWindows>();
        var sessionPages = services.GetRequiredService<SessionPages>();
        var inHand = reader.Current!.Id;
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "PopOutBinder"), "Pop out");
        await WaitUntilAsync(window, () => shell.CurrentPage is not SessionReaderViewModel
                && windows.Windows.FirstOrDefault(w => w.Model is SessionReaderViewModel) is { Model: SessionReaderViewModel { IsPoppedOut: true, Current: { } current, Viewer.IsPdf: true } }
                && current.Id == inHand,
            () => "Pop out didn't move the binder to a window of its own at the same item.");
        var binderWindow = windows.Windows.First(w => w.Model is SessionReaderViewModel);
        var before = shell.CurrentPage;
        sessionPages.Open(packId);
        await Settle(window);
        if (shell.CurrentPage != before || windows.Windows.Count(w => w.Model is SessionReaderViewModel) != 1)
            throw new InvalidOperationException("Opening a popped-out binder opened it again instead of bringing its window forward.");
        Click(Descendants<Button>(binderWindow).FirstOrDefault(b => b.Name == "ReturnBinder"), "Return to main window");
        await WaitUntilAsync(window, () => !windows.Windows.Any(w => w.Model is SessionReaderViewModel)
                && shell.CurrentPage is SessionReaderViewModel { IsPoppedOut: false, Current: { } back, Viewer.IsPdf: true } && back.Id == inHand,
            () => "Return to main window didn't bring the binder back at the same item.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "EditBinder"), "Edit binder");

        // A section, then Delete with Undo.
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionPackViewModel { IsLoaded: true }, () => "Edit binder didn't open the binder's list.");
        pack = (SessionPackViewModel)shell.CurrentPage!;
        await pack.AddSuggestedSectionCommand.ExecuteAsync("Maps");
        await WaitUntilAsync(window, () => pack.Rows.OfType<SessionSectionRow>().Any(r => r.Name == "Maps"), () => "Add section didn't show the Maps heading.");
        // A change made somewhere else, as from another window, shows on the open page without leaving it.
        var elsewhere = Items(pack).First(i => i.Heading == "Docks ambush");
        await sessions.UpdateItemAsync(elsewhere.Id, "Harbour ambush", elsewhere.Note);
        await WaitUntilAsync(window, () => Items(pack).Any(i => i.Heading == "Harbour ambush"), () => "The open session didn't show a label changed elsewhere.");
        var prompts = services.GetRequiredService<SmokeUserPrompts>();
        var asked = prompts.Asked.Count;
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "DeleteSession"), "Delete");
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionsViewModel { Actions.Undo.HasUndo: true, HasSessions: false }, () => "Delete didn't go to Sessions with an Undo.");
        if (!prompts.Asked.Skip(asked).SequenceEqual([BinderText.DeleteHeading("The midnight bell")]))
            throw new InvalidOperationException("Delete didn't ask before deleting the binder.");
        list = (SessionsViewModel)shell.CurrentPage!;
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoSession" && b.IsVisible), "Undo");
        await WaitUntilAsync(window, () => list.Upcoming is [{ Title: "The midnight bell", CountLabel: "2 items" }], () => "Undo didn't bring the session back.");

        // The card's own menu deletes it too, asking first, and stays on Binders with Undo.
        var binderCard = list.Upcoming[0];
        var cardMenu = Descendants<ContentPresenter>(window).FirstOrDefault(c => ReferenceEquals(c.Content, binderCard) && c.ContextMenu is not null)?.ContextMenu
            ?? throw new InvalidOperationException("A binder's card had no menu.");
        if (!cardMenu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Delete binder…")))
            throw new InvalidOperationException("A binder's card menu had no Delete binder….");
        asked = prompts.Asked.Count;
        await list.DeleteSessionCommand.ExecuteAsync(binderCard);
        await WaitUntilAsync(window, () => shell.CurrentPage == list && list is { Actions.Undo.HasUndo: true, HasSessions: false },
            () => "Delete binder… on a card didn't take it off Binders with an Undo.");
        if (prompts.Asked.Count != asked + 1) throw new InvalidOperationException("Delete binder… on a card didn't ask first.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "UndoSession" && b.IsVisible), "Undo");
        await WaitUntilAsync(window, () => list.Upcoming is [{ Title: "The midnight bell", CountLabel: "2 items" }], () => "Undo didn't bring back the binder deleted from its card.");
        await AuditAsync(window, "Sessions with a session");

        // Leave the library as it was for the checks after this one.
        foreach (var left in await sessions.ListAsync()) await sessions.DeleteAsync(left.Id);
        await WaitUntilAsync(window, () => list.ShowEmpty, () => "The smoke test's session didn't go.");
    }

    /// <summary>
    /// A binder kept at hand: made from New binder with the box ticked and no date, listed under At hand, offered by At
    /// hand in another binder, whose pick opens in a reader window while the binder in hand stays put. Home keeps
    /// offering the game's binder to continue.
    /// </summary>
    static async Task UseAtHandBinderAsync(IServiceProvider services, Window window, long documentId)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var sessions = services.GetRequiredService<SessionsService>();
        var sessionPages = services.GetRequiredService<SessionPages>();
        var windows = services.GetRequiredService<ReaderWindows>();

        shell.NavigateCommand.Execute(Route.Sessions);
        var list = shell.CurrentPage as SessionsViewModel ?? throw new InvalidOperationException("The Sessions route didn't open Binders.");
        await WaitUntilAsync(window, () => list.IsLoaded, () => "Binders didn't load.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "NewSession" && b.IsVisible), "New binder");
        await WaitUntilAsync(window, () => list.Actions.Dialog is { IsNaming: true, ShowsAtHand: true }, () => "New binder didn't offer Keep at hand.");
        var dialog = list.Actions.Dialog!;
        dialog.Title = "House rules";
        dialog.KeepAtHand = true;
        await Settle(window);
        if (dialog.ShowsDate || Descendants<ComboBox>(window).FirstOrDefault(c => c.Name == "GameSystemChoice") is not { IsVisible: true })
            throw new InvalidOperationException("Keep at hand didn't swap the date for a game system.");
        await AuditAsync(window, "the New binder dialog, kept at hand");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "SaveSession" && b.IsVisible), "Create");
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true, Pack: { Title: "House rules", KeepAtHand: true, Date: null } },
            () => "Create didn't open the binder kept at hand.");
        var rules = (SessionReaderViewModel)shell.CurrentPage!;
        await sessions.AddPagesAsync(rules.PackId, documentId, 0, 0, "Resting");
        await WaitUntilAsync(window, () => rules.Current is { Heading: "Resting" }, () => "The binder kept at hand didn't show its page.");

        shell.NavigateCommand.Execute(Route.Sessions);
        list = shell.CurrentPage as SessionsViewModel ?? throw new InvalidOperationException("Binders didn't open again.");
        await WaitUntilAsync(window, () => list.AtHand is [{ Title: "House rules" } card] && card.DateLabel == "At hand · any system" && !list.HasUndated && !list.HasUpcoming,
            () => $"Binders lists {string.Join(", ", list.AtHand.Select(c => c.DateLabel))} at hand.");
        await AuditAsync(window, "Binders with one kept at hand");

        // Another binder's At hand lists it with its page; the pick opens in a window of its own, and the binder stays.
        var game = await sessions.CreateAsync("Session one");
        sessionPages.Open(game.Id);
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true, HasAtHand: true } page && page.PackId == game.Id,
            () => "The game's binder doesn't offer At hand.");
        var reader = (SessionReaderViewModel)shell.CurrentPage!;
        var atHand = Descendants<Button>(window).FirstOrDefault(b => b.Name == "AtHand");
        Click(atHand, "At hand");
        await WaitUntilAsync(window, () => atHand!.ContextMenu is { IsOpen: true } menu && menu.Items.OfType<MenuItem>().Any(i => i.CommandParameter is AtHandPage),
            () => "At hand didn't list the binder's pages.");
        var menu = atHand!.ContextMenu!;
        var pick = menu.Items.OfType<MenuItem>().First(i => i.CommandParameter is AtHandPage { BinderTitle: "House rules", Row.Heading: "Resting" });
        menu.IsOpen = false;
        pick.Command.Execute(pick.CommandParameter);
        await WaitUntilAsync(window, () => windows.Windows.Any(w => w.Model is ViewerViewModel { IsPdf: true, CurrentPageIndex: 0 }),
            () => "The page kept at hand didn't open in a reader window.");
        if (shell.CurrentPage != reader) throw new InvalidOperationException("Opening a page kept at hand moved the main window off the binder.");
        foreach (var opened in windows.Windows.Where(w => w.Model is ViewerViewModel).ToList()) opened.Close();
        await WaitUntilAsync(window, () => windows.Windows.Count == 0, () => "The page kept at hand's window didn't close.");

        // Opening the rules last still leaves the game's binder as the one to continue on Home.
        sessionPages.Open(rules.PackId);
        await WaitUntilAsync(window, () => shell.CurrentPage is SessionReaderViewModel { IsLoaded: true } page && page.PackId == rules.PackId,
            () => "The binder kept at hand didn't open again.");
        shell.NavigateCommand.Execute(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("Home didn't open.");
        await WaitUntilAsync(window, () => home.ContinuePreparing is { Title: "Session one" },
            () => $"Home offers {home.ContinuePreparing?.Title ?? "nothing"} to continue, not the game's binder.");

        foreach (var left in await sessions.ListAsync()) await sessions.DeleteAsync(left.Id);
        var directory = services.GetRequiredService<SessionDirectory>();
        await WaitUntilAsync(window, () => directory.All.Count == 0, () => "The smoke test's binders didn't go.");
    }

    static async Task AddElsewhereAsync(IServiceProvider services, Window window, int books)
    {
        const string Title = "Smoke Atlas of the Marches";
        var search = services.GetRequiredService<SearchState>();
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        var page = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"The Library shows {page.Items.Count} books, not {books}.");

        await ChooseAsync(window, "AddMenu", page.AddElsewhereCommand, "Add a book I own elsewhere");
        await WaitUntilAsync(window, () => page.AddElsewhereDialog is not null, () => "Add a book I own elsewhere didn't open its dialog.");
        var dialog = page.AddElsewhereDialog!;
        dialog.Title = Title;
        dialog.System = dialog.Systems.FirstOrDefault(s => s.Label == "D&D 5e") ?? throw new InvalidOperationException("The dialog doesn't offer D&D 5e.");
        (dialog.Owns.FirstOrDefault(o => o.Term.Key == "print") ?? throw new InvalidOperationException("The dialog doesn't offer Print.")).IsChecked = true;
        await Settle(window);
        await AuditAsync(window, "the Add a book I own elsewhere dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == dialog.SaveCommand), "Add to library");
        await WaitUntilAsync(window, () => page.AddElsewhereDialog is null && page.Inspector is { IsElsewhere: true },
            () => "Saving the book didn't open its inspector.");

        var inspector = page.Inspector!;
        if (inspector.Title != Title) throw new InvalidOperationException($"The inspector shows “{inspector.Title}”.");
        if (!inspector.Facts.Any(f => f.Value == "No file in your library")) throw new InvalidOperationException("The inspector doesn't say there's no file.");
        if (inspector.VisibleFields is not [{ Field: var first }, ..] || first != MetadataFields.AlsoOwn) throw new InvalidOperationException("Also own isn't the inspector's first field.");
        if (Descendants<Button>(window).Any(b => b.Name == "OpenBook" && b.IsVisible)) throw new InvalidOperationException("A book with no file offers Open.");
        await WaitUntilAsync(window, () => page.Items.Count == books + 1, () => "The book owned elsewhere isn't in the Library.");
        var card = page.Items.Single(i => i.Title == Title);
        if (!card.IsElsewhere || card.SizeLabel != "Print" || card.SystemLabel != "D&D 5e")
            throw new InvalidOperationException($"The card reads “{card.SizeLabel}”, “{card.SystemLabel}”.");
        if (page.OpenBookCommand.CanExecute(card)) throw new InvalidOperationException("A book with no file can be opened.");
        await AuditAsync(window, "the details of a book owned elsewhere");

        page.CloseDetailsCommand.Execute(null);
        search.Search("own:print");
        await WaitUntilAsync(window, () => page.Items is [{ Title: Title }], () => "own:print didn't find the book owned elsewhere.");
        search.Search("");
        await WaitUntilAsync(window, () => !page.IsSearching && page.Items.Count == books + 1, () => "Clearing the search didn't bring the library back.");

        await UseOnlineLinkAsync(services, window, page, card, books);

        // A picture of the user's own as its cover. It's picked in a file dialog, so it's kept here as the dialog would.
        if (await services.GetRequiredService<ChosenCovers>().KeepAsync(card.EntryId, Picture()) is { } coverProblem)
            throw new InvalidOperationException($"Choosing a cover said: {coverProblem}");
        await page.RefreshAsync();
        await WaitUntilAsync(window, () => IsChosen(card) && card.CoverName is not null, () => $"The card doesn't show the chosen cover ({card.Entry.Cover}).");

        await page.OpenDetailsCommand.ExecuteAsync(card);
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "RemoveFromLibrary"), "Remove from library");
        await WaitUntilAsync(window, () => page.Selection.Undo is { HasUndo: true, Message: { } removed } && removed.StartsWith("Removed ", StringComparison.Ordinal)
            && page.Items.Count == books, () => "Remove from library didn't take the book away.");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Selection.Undo.UndoCommand), "Undo the removal");
        await WaitUntilAsync(window, () => page.Items.Any(i => i.Title == Title && i.IsElsewhere), () => "Undo didn't bring the book back.");

        var back = page.Items.Single(i => i.Title == Title);
        if (!IsChosen(back)) throw new InvalidOperationException($"Undo brought the book back without its chosen cover ({back.Entry.Cover}).");
        await page.OpenDetailsCommand.ExecuteAsync(back);
        await WaitUntilAsync(window, () => page.Inspector is { HasChosenCover: true }, () => "The details don't offer Remove the cover.");
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "RemoveCover"), "Remove the cover");
        await WaitUntilAsync(window, () => back.Entry.Cover is null, () => $"Remove the cover left {back.Entry.Cover} on the card.");
        page.CloseDetailsCommand.Execute(null);

        var elsewhere = services.GetRequiredService<ElsewhereService>();
        if (await elsewhere.RemoveAsync(back.EntryId) is null)
            throw new InvalidOperationException("The book owned elsewhere couldn't be removed again.");
        await page.RefreshAsync();
        await WaitUntilAsync(window, () => page.Items.Count == books, () => "The library didn't go back to how it was.");

        // A book added with the title of a file already in the library is offered that file in Needs review. By file:
        // earlier checks rename some cards.
        var gazetteer = (await services.GetRequiredService<LibraryStore>().GetRelativePathsAsync())
            .First(p => p.RelativePath.EndsWith("Gazetteer of the Marches.pdf", StringComparison.Ordinal)).DocumentId;
        var file = page.Items.FirstOrDefault(i => !i.IsPack && !i.IsElsewhere && i.DocumentId == gazetteer)
            ?? throw new InvalidOperationException("The gazetteer's card isn't in the Library.");
        await ChooseAsync(window, "AddMenu", page.AddElsewhereCommand, "Add a book I own elsewhere");
        await WaitUntilAsync(window, () => page.AddElsewhereDialog is not null, () => "Add a book I own elsewhere didn't open its dialog again.");
        var second = page.AddElsewhereDialog!;
        second.Title = file.Title;
        await Settle(window);
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == second.SaveCommand), "Add to library");
        await WaitUntilAsync(window, () => page.AddElsewhereDialog is null && page.Items.Any(i => i.Title == file.Title && i.IsElsewhere),
            () => $"Saving “{file.Title}” didn't add a book owned elsewhere.");
        var named = page.Items.First(i => i.Title == file.Title && i.IsElsewhere);
        page.CloseDetailsCommand.Execute(null);

        var shell = services.GetRequiredService<ShellViewModel>();
        services.GetRequiredService<INavigationService>().NavigateTo(Route.NeedsReview);
        var review = shell.CurrentPage as NeedsReviewViewModel ?? throw new InvalidOperationException("The Needs review route didn't open Needs review.");
        review.IsSuggestionsTab = true;
        await review.ReloadCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => !review.IsLoading && review.Cards.OfType<ElsewhereCardViewModel>().Any(c => c.Item.Match.DocumentId == gazetteer),
            () => $"Needs review doesn't offer the gazetteer as the file of “{file.Title}”.");
        var offer = review.Cards.OfType<ElsewhereCardViewModel>().First(c => c.Item.Match.DocumentId == gazetteer);
        if (offer.Heading != $"You own {file.Title} elsewhere. Is this its file?") throw new InvalidOperationException($"The card asks “{offer.Heading}”.");
        if (offer.IsDone || !offer.SameBookCommand.CanExecute(null)) throw new InvalidOperationException("The card doesn't offer Same book.");
        await AuditAsync(window, "a file already in the library offered to a book owned elsewhere");

        if (await elsewhere.RemoveAsync(named.EntryId) is null) throw new InvalidOperationException($"“{file.Title}” owned elsewhere couldn't be removed.");
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        page = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library didn't open again.");
        await page.RefreshAsync();
        await WaitUntilAsync(window, () => page.Items.Count == books, () => "The library didn't go back to how it was after the second book.");
    }

    static bool IsChosen(LibraryItemViewModel item) => item.Entry.Cover?.StartsWith("chosen-", StringComparison.Ordinal) == true;

    /// <summary>A small JPEG to choose as a cover.</summary>
    static byte[] Picture()
    {
        const int Width = 60, Height = 80;
        var pixels = new byte[Width * Height * 4];
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)0x40, (byte)0x80, (byte)0xC0, (byte)0xFF);
        var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
            System.Windows.Media.Imaging.BitmapSource.Create(Width, Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, Width * 4)));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Online libraries: the book owned elsewhere gets a D&amp;D Beyond link in Also own. Its card opens the link
    /// (through the smoke test's launcher, so no browser starts), its badge shows the site's icon, the details offer
    /// Open on D&amp;D Beyond, and where: and On this PC tell it from the books with files.
    /// </summary>
    static async Task UseOnlineLinkAsync(IServiceProvider services, Window window, LibraryViewModel page, LibraryItemViewModel card, int books)
    {
        const string Link = "https://www.dndbeyond.com/sources/dnd/smoke-atlas";
        var problem = await services.GetRequiredService<MetadataService>().SetAsync(card.EntryId, MetadataFields.AlsoOwn, $"Print, {Link}");
        if (problem is not null) throw new InvalidOperationException($"Also own refused the link: {problem.Message}");
        await page.RefreshAsync();
        await WaitUntilAsync(window, () => card.OpensOnline && card.BadgeLabel == "D&D Beyond",
            () => $"The card has no online link after Also own got one (badge “{card.BadgeLabel}”).");
        await WaitUntilAsync(window, () => Descendants<Image>(window).Any(i => i.Name == "SiteIcon" && i.DataContext == card && i.Source is not null),
            () => "The card's badge has no site icon.");
        if (!page.OpenBookCommand.CanExecute(card)) throw new InvalidOperationException("A book owned online can't be opened.");

        var launcher = services.GetRequiredService<IShellLauncher>() as SmokeShellLauncher
            ?? throw new InvalidOperationException("The smoke test has no stand-in launcher.");
        await Settle(window);
        await AuditAsync(window, "a book owned online, with its site's badge");

        // Open reads it in the online reader, which in the smoke test loads no real site; without the browser's
        // runtime it opens in the everyday browser instead.
        var opened = launcher.Opened.Count;
        var shell = services.GetRequiredService<ShellViewModel>();
        await page.OpenBookCommand.ExecuteAsync(card);
        if (OnlineBrowsers.RuntimeVersion is null)
        {
            if (launcher.Opened.Count != opened + 1 || launcher.Opened[^1] != Link)
                throw new InvalidOperationException($"Open didn't open the book's page: {string.Join(", ", launcher.Opened.Skip(opened))}");
            opened++;
        }
        else
        {
            await WaitUntilAsync(window, () => shell.CurrentPage is OnlineReaderViewModel { Request.Link: Link },
                () => $"Open showed {shell.CurrentPage?.GetType().Name}, not the online reader.");
            services.GetRequiredService<INavigationService>().GoBack();
            var id = card.EntryId;
            await WaitUntilAsync(window, () => shell.CurrentPage == page && page.Items.Any(i => i.EntryId == id),
                () => "Back from the online reader didn't return to the Library.");
            card = page.Items.First(i => i.EntryId == id);
        }

        await page.OpenDetailsCommand.ExecuteAsync(card);
        await Settle(window);
        // Open on D&D Beyond in the details opens the same reader.
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "OpenOnline" && b.IsVisible), "Open on D&D Beyond");
        if (OnlineBrowsers.RuntimeVersion is null)
            await WaitUntilAsync(window, () => launcher.Opened.Count == opened + 1, () => "Open on D&D Beyond in the details didn't open the page.");
        else
        {
            await WaitUntilAsync(window, () => shell.CurrentPage is OnlineReaderViewModel { Request.Link: Link },
                () => $"Open on D&D Beyond in the details showed {shell.CurrentPage?.GetType().Name}, not the online reader.");
            services.GetRequiredService<INavigationService>().GoBack();
            await WaitUntilAsync(window, () => shell.CurrentPage == page, () => "Back from the online reader didn't return to the Library.");
            card = page.Items.First(i => i.EntryId == card.EntryId);
        }
        page.CloseDetailsCommand.Execute(null);

        var search = services.GetRequiredService<SearchState>();
        search.Search("where:elsewhere");
        await WaitUntilAsync(window, () => page.Items is [{ OpensOnline: true }], () => "where:elsewhere didn't find only the book owned online.");
        search.Search("");
        await WaitUntilAsync(window, () => !page.IsSearching && page.Items.Count == books + 1, () => "Clearing where: didn't bring the library back.");
        page.Filters.KindChoice = page.Filters.KindChoices.Single(c => c.Value == KindFilter.Here);
        await WaitUntilAsync(window, () => page.Items.Count == books && page.Items.All(i => !i.IsElsewhere), () => "On this PC still shows the book owned online.");
        page.Filters.KindChoice = page.Filters.KindChoices[0];
        await WaitUntilAsync(window, () => page.Items.Count == books + 1, () => "All kinds didn't bring the book owned online back.");
    }

    /// <summary>
    /// Same book: the scan Needs review proposes as a new version of the inn, ticked with the inn and joined with the
    /// inn's file opening. One card with two copies, the version card gone, then Undo.
    /// </summary>
    static async Task JoinAsOneBookAsync(IServiceProvider services, Window window, int books)
    {
        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        var page = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await WaitUntilAsync(window, () => page.Items.Count == books, () => $"The Library shows {page.Items.Count} books, not {books}.");
        var copies = services.GetRequiredService<CopiesService>();
        var versions = await copies.CountVersionsAsync();
        // By file: earlier checks have given the inn and the scan titles of their own.
        var paths = await services.GetRequiredService<LibraryStore>().GetRelativePathsAsync();
        LibraryItemViewModel Card(string file) =>
            page.Items.Single(i => i.DocumentId == paths.First(p => p.RelativePath.EndsWith(file, StringComparison.Ordinal)).DocumentId);
        var inn = Card("Haunted Inn.pdf");
        var scan = Card("IMG_0042.pdf");
        var map = Card("Tavern Map.png");

        page.Selection.StartSelectingCommand.Execute(null);
        await page.ActivateCommand.ExecuteAsync(inn);
        if (page.Selection.CanJoinSelected) throw new InvalidOperationException("Same book is offered for one card.");
        await page.ActivateCommand.ExecuteAsync(scan);
        await Settle(window);
        if (!page.Selection.CanJoinSelected || Descendants<Button>(window).FirstOrDefault(b => b.Name == "JoinSelected") is not { IsVisible: true } join)
            throw new InvalidOperationException("Same book isn't offered for two books.");
        Click(join, "Same book");
        await WaitUntilAsync(window, () => page.Selection.SameBookDialog is not null, () => "Same book didn't open its dialog.");
        var dialog = page.Selection.SameBookDialog!;
        if (dialog.Files.Count != 2 || dialog.Files.Count(f => f.Opens) != 1)
            throw new InvalidOperationException($"The dialog lists {dialog.Files.Count} files, {dialog.Files.Count(f => f.Opens)} of them opening.");
        var innFile = dialog.Files.Single(f => f.DocumentId == inn.DocumentId);
        innFile.Opens = true;
        if (dialog.Files.Single(f => f.DocumentId == scan.DocumentId).Opens) throw new InvalidOperationException("Choosing the inn's file left the scan's chosen too.");
        await Settle(window);
        await AuditAsync(window, "the Same book dialog");
        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == dialog.JoinCommand), "Join as one book");
        await WaitUntilAsync(window, () => page.Selection.SameBookDialog is null && page.Selection.Undo.HasUndo && page.Items.Count == books - 1,
            () => $"Joining left {page.Items.Count} books ({page.Selection.Undo.Message}).");
        var joined = page.Items.Single(i => i.EntryId == inn.EntryId || i.EntryId == scan.EntryId);
        if (page.Selection.Undo.Message != $"Joined 2 cards as {joined.Title}.") throw new InvalidOperationException($"Same book says “{page.Selection.Undo.Message}”.");
        if (joined.CopiesLabel != "2 copies" || joined.DocumentId != innFile.DocumentId)
            throw new InvalidOperationException($"The joined card reads “{joined.CopiesLabel}” and opens document {joined.DocumentId}, not {innFile.DocumentId}.");
        if (await copies.CountVersionsAsync() != versions - 1) throw new InvalidOperationException("The scan's “new version?” card is still waiting.");

        // An image is a single file as a book is, so it can join one too; only packs are left out.
        page.Selection.StartSelectingCommand.Execute(null);
        await page.ActivateCommand.ExecuteAsync(joined);
        await page.ActivateCommand.ExecuteAsync(map);
        if (!page.Selection.CanJoinSelected) throw new InvalidOperationException("Same book isn't offered for a book and an image.");
        page.Selection.StopSelectingCommand.Execute(null);

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Selection.Undo.UndoCommand), "Undo Same book");
        await WaitUntilAsync(window, () => !page.Selection.Undo.HasUndo && page.Selection.Undo.Message is null && page.Items.Count == books,
            () => $"Undo left {page.Items.Count} books ({page.Selection.Undo.Message}).");
        if (await copies.CountVersionsAsync() != versions) throw new InvalidOperationException("Undo didn't bring back the scan's “new version?” card.");
    }

    /// <summary>
    /// Check a download from the Library's Add menu: a ZIP with a new map, a ZIP inside it, and the smoke PDF when there
    /// is one, which the index worker reads from a temporary copy. The results are grouped, the list copies, and the library is as it was.
    /// </summary>
    static async Task CheckDownloadAsync(IServiceProvider services, Window window, int books, string? smokeFiles)
    {
        // A ZIP, as the app may write no other file. Left for the system's temp cleaning: the app may not delete folders.
        var download = System.IO.Path.Combine(System.IO.Directory.CreateTempSubdirectory("bibliotaph-smoke-check-").FullName, "Smoke Download.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(download, System.IO.Compression.ZipArchiveMode.Create))
        {
            await using (var map = zip.CreateEntry("Maps/Smoke New Map.png").Open()) await map.WriteAsync(TokenPng(42));
            zip.CreateEntry("Inner.zip").Open().Dispose();
            if (smokeFiles is not null)
            {
                await using var book = zip.CreateEntry("Smoke Download.pdf").Open();
                await book.WriteAsync(await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(smokeFiles, "smoke-book.pdf")));
                await book.WriteAsync("\n% a downloaded copy\n"u8.ToArray());
            }
        }

        services.GetRequiredService<INavigationService>().NavigateTo(Route.Library);
        await Settle(window);
        var library = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The Library route didn't open the Library.");
        await ChooseAsync(window, "AddMenu", library.CheckDownloadCommand, "Check a download");
        await WaitUntilAsync(window, () => services.GetRequiredService<ShellViewModel>().CurrentPage is DownloadCheckViewModel,
            () => "Check a download didn't open its page.");
        var page = (DownloadCheckViewModel)services.GetRequiredService<ShellViewModel>().CurrentPage!;
        if (Descendants<Button>(window).FirstOrDefault(b => b.Name == "CheckFolder") is not { IsVisible: true, IsEnabled: true })
            throw new InvalidOperationException("Check a folder isn't offered.");

        // The file picker can't be driven here, so the check starts as the picker would start it.
        await page.StartAsync(download);
        await Settle(window);
        var expected = smokeFiles is null ? 2 : 3;
        if (!page.Progress.StartsWith($"Checked {expected} files", StringComparison.Ordinal))
            throw new InvalidOperationException($"The check reads “{page.Progress}”.");
        if (page.Groups is not [{ Verdict: CheckVerdict.New } fresh, .., { Verdict: CheckVerdict.Unreadable }])
            throw new InvalidOperationException($"The groups are {string.Join(", ", page.Groups.Select(g => g.Heading))}.");
        if (fresh.Items.Count != expected - 1) throw new InvalidOperationException($"{fresh.Heading}: the new map and download aren't both new.");
        if (!Descendants<TextBlock>(window).Any(t => t.Text == "Smoke New Map.png" && t.IsVisible)) throw new InvalidOperationException("The new map isn't listed.");
        await AuditAsync(window, "a download checked");

        Click(Descendants<Button>(window).FirstOrDefault(b => b.Name == "CopyList"), "Copy list");
        await WaitUntilAsync(window, () => page.Copied is not null, () => "Copy list said nothing.");
        // Counted as the Library counts them, in the folders the user hasn't removed (an earlier check removes one).
        var visible = await services.GetRequiredService<LibraryStore>().GetVisibleEntryIdsAsync();
        if (await Task.Run(() => services.GetRequiredService<LibraryQueries>().ListAsync(new LibraryFilter(visible))) is var cards && cards.Count != books)
            throw new InvalidOperationException($"The library has {cards.Count} cards after a check, not {books}.");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    /// <summary>A small PNG of its own colour, so each token is different content.</summary>
    static byte[] TokenPng(int seed)
    {
        const int Size = 16;
        var pixels = new byte[Size * Size * 4];
        for (var p = 0; p < pixels.Length; p += 4)
        {
            pixels[p] = (byte)(seed * 37);
            pixels[p + 1] = (byte)(seed * 91);
            pixels[p + 2] = (byte)(255 - seed * 11);
            pixels[p + 3] = 255;
        }
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(Size, Size, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, Size * 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// The About popup from the Settings link: the version with its commit, the PDFium build, and the licence reader
    /// showing the GPL and the third-party notices from the licenses folder.
    /// </summary>
    static async Task ShowAboutAsync(IServiceProvider services, Window window)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        navigation.NavigateTo(Route.Settings);
        await Settle(window);
        var settings = services.GetRequiredService<ShellViewModel>().CurrentPage as SettingsViewModel
            ?? throw new InvalidOperationException("Settings didn't open.");
        var link = Descendants<Button>(window).FirstOrDefault(b => b.Command == settings.ShowAboutCommand)
            ?? throw new InvalidOperationException("Settings has no About Bibliotaph link.");
        // ShowDialog returns only when the popup closes, so click from the queue and go on inside the popup's loop.
        var click = Clickable(link, "About Bibliotaph");
        _ = window.Dispatcher.BeginInvoke(click.Invoke);
        Views.AboutDialog? about = null;
        await WaitUntilAsync(window, () => (about = Application.Current.Windows.OfType<Views.AboutDialog>().FirstOrDefault()) is { IsLoaded: true },
            () => "The About popup didn't open.");
        var info = about!.Info;
        if (!System.Version.TryParse(info.Version, out var shown) || shown.Major < 1 || info.Commit is not { Length: 7 })
            throw new InvalidOperationException($"About shows version {info.VersionText}, not MAJOR.MINOR.PATCH with a commit.");
        if (info.Pdfium is null) throw new InvalidOperationException("About couldn't find the PDFium build.");
        await AuditAsync(about, "the About popup");

        about.ShowLicence(Views.AboutDialog.LicenceFile);
        await Settle(about);
        await AuditAsync(about, "the About popup's licence reader");
        if (!about.ShowingLicences || !about.LicenceTextShown.Contains("GNU GENERAL PUBLIC LICENSE", StringComparison.Ordinal))
            throw new InvalidOperationException("The licence reader didn't show the GPL.");
        about.ShowLicence(Views.AboutDialog.NoticesFile);
        await Settle(about);
        if (!about.LicenceTextShown.StartsWith("# Third-party notices", StringComparison.Ordinal))
            throw new InvalidOperationException("The licence reader didn't show the third-party notices.");

        about.Close();
        await WaitUntilAsync(window, () => !Application.Current.Windows.OfType<Views.AboutDialog>().Any(), () => "The About popup didn't close.");
        navigation.GoBack();
        await Settle(window);
    }

    /// <summary>
    /// Settings > AI before anything is set up: AI is off, the library's folders are listed, and Built in shows first
    /// with its models, the suggested one chosen, its licence and Download, and nothing downloading. Then with a model
    /// server: an endpoint nothing answers at says so rather than hanging or switching AI on. Switching back to Built
    /// in keeps AI off.
    /// </summary>
    static async Task ShowAiSettingsAsync(IServiceProvider services, Window window)
    {
        var page = (AiSettingsViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Ai)).Selected;
        await WaitUntilAsync(window, () => page.HasFolders, () => "Settings > AI doesn't list the library's folders.");
        if (page.IsOn || page.Activity.AiOn) throw new InvalidOperationException("AI is on before anything was set up.");
        if (!page.Activity.Phases[^1].Status.StartsWith("Off", StringComparison.Ordinal))
            throw new InvalidOperationException($"The AI step says {page.Activity.Phases[^1].Status}, not that AI is off.");

        // Built in, first: the models, the suggested one chosen, and Download with its size. Nothing downloads by itself.
        if (!page.ShowBuiltIn) throw new InvalidOperationException("Settings > AI doesn't show Built in first, with nothing set up.");
        var builtIn = page.BuiltIn;
        if (builtIn.Models.Count != BuiltInModels.Offered.Count || builtIn.Chosen is not { IsSuggested: true, IsChosen: true })
            throw new InvalidOperationException("The Built in panel doesn't list the models with the suggested one chosen.");
        if (builtIn.IsDownloading || builtIn.Chosen.State == BuiltInModelState.Downloaded)
            throw new InvalidOperationException("A model is downloading, or downloaded, before Download was pressed.");
        var download = Descendants<Button>(window).FirstOrDefault(b => b.Command == builtIn.DownloadCommand && b.IsVisible)
            ?? throw new InvalidOperationException("The Built in panel has no Download button.");
        if (!(download.Content as string ?? "").StartsWith("Download (", StringComparison.Ordinal) || !builtIn.LicenceText.Contains("Apache-2.0", StringComparison.Ordinal))
            throw new InvalidOperationException($"Download says “{download.Content}” and the licence line “{builtIn.LicenceText}”.");
        if (Descendants<TextBox>(window).Any(t => t.IsVisible && AutomationProperties.GetName(t) == "Model server address"))
            throw new InvalidOperationException("The model server's address shows with Built in.");
        await AuditAsync(window, "Settings > AI, built in, before a download");

        // On before anything is set up springs back and says why, under the switch.
        var on = Descendants<RadioButton>(window).FirstOrDefault(r => r.GroupName == "UseAi" && Equals(r.Content, "On"))
            ?? throw new InvalidOperationException("Settings > AI has no On switch.");
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(on)).Select();
        await WaitUntilAsync(window, () => page.SwitchProblem is not null && on.IsChecked == false && !page.IsOn,
            () => "Switching AI on before setting it up didn't spring back and say why.");

        // A model server instead.
        var server = Descendants<RadioButton>(window).FirstOrDefault(r => r.GroupName == "AiRunsOn" && Equals(r.Content, "Use a model server"))
            ?? throw new InvalidOperationException("Settings > AI has no Use a model server choice.");
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(server)).Select();
        await WaitUntilAsync(window, () => !page.ShowBuiltIn && Descendants<TextBox>(window).Any(t => t.IsVisible && AutomationProperties.GetName(t) == "Model server address"),
            () => "Choosing Use a model server didn't show its address.");

        // Port 9 is discard: nothing listens on it, so connecting fails at once.
        page.Endpoint = "http://127.0.0.1:9";
        await page.ConnectCommand.ExecuteAsync(null);
        await WaitUntilAsync(window, () => page.ConnectionProblem is not null, () => "Connecting to nothing didn't say so.");
        if (page.IsOn) throw new InvalidOperationException("A failed connection switched AI on.");
        await AuditAsync(window, "Settings > AI after a failed connection");

        // Test with a book opens its popup, which runs the test and says what went wrong.
        page.Model = "smoke-model";
        await Settle(window);
        var test = Descendants<Button>(window).FirstOrDefault(b => b.Command == page.TestCommand)
            ?? throw new InvalidOperationException("Settings > AI has no Test with a book button.");
        // ShowDialog returns only when the popup closes, so click from the queue and go on inside the popup's loop.
        var click = Clickable(test, "Test with a book");
        _ = window.Dispatcher.BeginInvoke(click.Invoke);
        Views.AiTestDialog? dialog = null;
        await WaitUntilAsync(window, () => (dialog = Application.Current.Windows.OfType<Views.AiTestDialog>().FirstOrDefault()) is { IsLoaded: true },
            () => "Test with a book didn't open its popup.");
        await WaitUntilAsync(window, () => dialog!.Test is { IsRunning: false, Problem: not null },
            () => "Testing with nothing at the address didn't finish and say why.");
        await AuditAsync(dialog!, "the Test with a book popup");
        dialog!.Close();
        await WaitUntilAsync(window, () => !Application.Current.Windows.OfType<Views.AiTestDialog>().Any(), () => "The test popup didn't close.");

        // Back to Built in: still off, with no model to run.
        var builtInChoice = Descendants<RadioButton>(window).First(r => r.GroupName == "AiRunsOn" && Equals(r.Content, "Built in"));
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(builtInChoice)).Select();
        var ai = services.GetRequiredService<AiService>();
        await WaitUntilAsync(window, () => page.ShowBuiltIn && ai.Setup.BuiltIn, () => "Choosing Built in again didn't switch to it.");
        if (page.IsOn || ai.Setup.IsReady) throw new InvalidOperationException("Switching to Built in, with no model downloaded, switched AI on.");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    /// <summary>
    /// AI reading, reached from Settings > AI: with AI off it says so; during a stand-in reading it shows the book, the
    /// reading progress bar and the answer's fields as they are written; once the book is done it is first in Last
    /// read, with what was kept.
    /// </summary>
    static async Task ShowAiReadingAsync(IServiceProvider services, Window window)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        var settingsPage = (AiSettingsViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Ai)).Selected;
        settingsPage.OpenAiReadingCommand.Execute(null);
        await Settle(window);
        var page = shell.CurrentPage as AiReadingViewModel ?? throw new InvalidOperationException("See what the AI is reading didn't open AI reading.");
        await WaitUntilAsync(window, () => !page.HasCurrent && page.IdleText.StartsWith("AI is off", StringComparison.Ordinal),
            () => $"With AI off, AI reading says “{page.IdleText}”.");

        // Book text only ever reaches the page, so a made-up reading shows the page as it would be.
        var feed = services.GetRequiredService<AiReadingFeed>();
        const long Book = -42;
        var progress = feed.Start(Book, "Smoke Test Reading", "smoke-model");
        progress.Report(new ModelProgress(ModelStep.Reading, "", 0.4));
        await WaitUntilAsync(window, () => page.HasCurrent && page.ShowReadProgress && page.ReadPercent is > 39 and < 41,
            () => "AI reading doesn't show the book and how much of the excerpt has been read.");
        progress.Report(new ModelProgress(ModelStep.Writing, """{"title":[{"value":"Smoke Test Reading","page":1,"quote":"SMOKE"},{"value":"Sec"""));
        await WaitUntilAsync(window, () => page.Fields.Any(f => f.Text == "Title" && f.Detail == "Smoke Test Reading"),
            () => "AI reading doesn't show the answer's title as it is written.");
        await AuditAsync(window, "AI reading during a reading");

        feed.Finish(Book, new ClassifierResult("smoke", "smoke-model",
            [new CheckedClaim(MetadataFields.Title, "Smoke Test Reading", "SMOKE TEST READING", 0, false)], []));
        await WaitUntilAsync(window, () => !page.HasCurrent && page.Recent.FirstOrDefault() is { Title: "Smoke Test Reading" } done
                && done.Kept.Any(k => k.Text == "Title: Smoke Test Reading"),
            () => "The finished book isn't first in Last read with what was kept.");
        await AuditAsync(window, "AI reading after a reading");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    /// <summary>
    /// The model pilot, as with --pilot: Settings > AI shows its section; the made-up library has no book with enough
    /// text to pick; and with a book put on the list and one model's reading of it, the review page offers that model's
    /// value without its name, saves the answers into the catalog too, and the report scores the model.
    /// </summary>
    static async Task RunPilotAsync(IServiceProvider services, Window window)
    {
        var mode = services.GetRequiredService<PilotMode>();
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        mode.IsOn = true;
        try
        {
            var page = (AiSettingsViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Ai)).Selected;
            await WaitUntilAsync(window, () => page.Pilot.BooksText.Length > 0, () => "Settings > AI doesn't show the model pilot.");
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Pilot.PickBooksCommand), "Pick books");
            await WaitUntilAsync(window, () => page.Pilot.Note is not null, () => "Picking books didn't say what it picked.");
            if (page.Pilot.Books != 0) throw new InvalidOperationException($"The pilot picked {page.Pilot.Books} made-up books, whose pages are too short.");

            var pilot = services.GetRequiredService<PilotService>();
            var inn = (await services.GetRequiredService<LibraryStore>().GetRelativePathsAsync())
                .First(p => p.RelativePath.EndsWith("Haunted Inn.pdf", StringComparison.Ordinal)).DocumentId;
            await pilot.UseBooksAsync([inn]);
            const string Model = "smoke-pilot-model";
            await pilot.Store.RecordAsync(new PilotRun(Model, inn, 12, null),
                [new PilotProposal(Model, inn, "title", "The Haunted Inn", 0, "The inn is haunted", true)]);
            navigation.GoBack();
            await Settle(window);
            page = (AiSettingsViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Ai)).Selected;
            await WaitUntilAsync(window, () => page.Pilot.Books == 1, () => "Settings > AI doesn't count the book on the pilot list.");
            await AuditAsync(window, "Settings > AI with the model pilot");
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == page.Pilot.ReviewCommand), "Review answers");
            await Settle(window);
            var review = shell.CurrentPage as PilotReviewViewModel ?? throw new InvalidOperationException("Review answers didn't open the review page.");
            await WaitUntilAsync(window, () => review.Book is not null && review.Fields.Count == PilotFields.Core.Count,
                () => "The review page doesn't show the book and its fields.");
            await AuditAsync(window, "the model pilot's review page");

            var title = review.Fields.Single(f => f.Field == MetadataFields.Title);
            var offered = title.Options.FirstOrDefault(o => o.Text == "The Haunted Inn")
                ?? throw new InvalidOperationException("The review page doesn't offer the model's title.");
            if (Descendants<TextBlock>(window).Any(t => t.Text.Contains(Model, StringComparison.Ordinal)))
                throw new InvalidOperationException("The review page names the model, so it isn't blind.");
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == offered.UseCommand), "Use the model's title");
            // An automation click runs from the dispatcher's queue, so the answer changes once the window has worked.
            await WaitUntilAsync(window, () => title.Answer == "The Haunted Inn", () => $"Use put “{title.Answer}” in the answer.");
            review.Fields.Single(f => f.Field == MetadataFields.Levels).NotInBook = true;
            Click(Descendants<Button>(window).FirstOrDefault(b => b.Command == review.SaveCommand), "Save and next");
            await WaitUntilAsync(window, () => review.PositionText.Contains("answered 1", StringComparison.Ordinal),
                () => $"Saving the answers didn't count them: {review.PositionText}");
            var innEntry = await services.GetRequiredService<EntryStore>().GetEntryAsync(inn) ?? throw new InvalidOperationException("The inn has no entry.");
            var (effective, _) = await services.GetRequiredService<MetadataService>().GetAsync(innEntry.EntryId);
            if (effective[MetadataFields.Title].First is not { Value: "The Haunted Inn", Confirmed: true })
                throw new InvalidOperationException("The answer didn't become the book's title in the catalogue.");

            var scores = await pilot.ScoreAsync();
            if (scores is not [{ Answered: 1, Fields: var fields }] || fields.Single(f => f.Field == "title") is not { Proposed: 1, Correct: 1 })
                throw new InvalidOperationException("The pilot didn't score the model's title as right.");
            var report = await pilot.WriteReportAsync();
            if (!System.IO.File.ReadAllText(report).Contains(Model, StringComparison.Ordinal))
                throw new InvalidOperationException("The pilot report doesn't list the model.");
            navigation.GoBack();
            await Settle(window);
            navigation.GoBack();
            await Settle(window);
        }
        finally
        {
            mode.IsOn = false;
        }
    }

    /// <summary>Whether a button with this name is laid out and showing, so a click can follow.</summary>
    static bool Shown(Window window, string name) => Descendants<Button>(window).Any(b => b.Name == name && b.IsVisible);

    /// <summary>Clicks <paramref name="button"/> the way a person would, failing clearly if they couldn't.</summary>
    static void Click(Button? button, string name) => Clickable(button, name).Invoke();

    /// <summary>
    /// The automation click for <paramref name="button"/>, once it is shown and enabled. Automation refuses a disabled
    /// button with an exception that names neither the button nor the step, and clicks a hidden one when no person can.
    /// </summary>
    static IInvokeProvider Clickable(Button? button, string name)
    {
        if (button is null) throw new InvalidOperationException($"There is no {name} button.");
        if (!button.IsVisible) throw new InvalidOperationException($"The {name} button isn't showing, so it can't be clicked.");
        if (!button.IsEnabled) throw new InvalidOperationException($"The {name} button is disabled, so it can't be clicked.");
        return (IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke);
    }

    static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>
    /// Chooses each section of Settings in turn from its list, as a click does, and checks the list marks it; with
    /// <paramref name="audit"/>, audits each section too, named for it.
    /// </summary>
    static async Task ShowEachSectionAsync(Window window, SettingsViewModel settings, string? audit = null)
    {
        foreach (var section in settings.Sections)
        {
            section.IsSelected = true;
            await Settle(window);
            var entry = Descendants<RadioButton>(window).SingleOrDefault(r => r.GroupName == "SettingsSection" && r.IsChecked == true);
            if (!ReferenceEquals(settings.Selected, section) || !ReferenceEquals(entry?.DataContext, section))
                throw new InvalidOperationException($"Choosing {section.Label} in the section list didn't show it.");
            if (audit is not null) await AuditAsync(window, $"Settings > {section.Label} {audit}");
        }
    }

    /// <summary>
    /// The sidebar's status line opens Settings at Processing, both from another page and from another section of
    /// Settings, under the breadcrumb "Workspace / Settings".
    /// </summary>
    static async Task OpenProcessingFromStatusAsync(IServiceProvider services, Window window)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        void ClickStatus() => Click(window.FindName("StatusButton") as Button, "sidebar status");

        ClickStatus();
        var settings = await ExpectSettingsAsync(window, shell, SettingsSection.Processing, "The sidebar status");
        if (shell.Section != "Workspace" || shell.Title != "Settings" || shell.OpenSectionCommand.CanExecute(null))
            throw new InvalidOperationException($"The breadcrumb reads {shell.Section} / {shell.Title}, not Workspace / Settings.");
        settings.Show(SettingsSection.Preferences);
        await Settle(window);
        ClickStatus();
        await WaitUntilAsync(window, () => settings.Selected.Section == SettingsSection.Processing,
            () => $"The sidebar status left Settings at {settings.Selected.Label}, not Processing.");
        if (!ReferenceEquals(shell.CurrentPage, settings)) throw new InvalidOperationException("The sidebar status opened a second Settings page.");
        services.GetRequiredService<INavigationService>().GoBack();
        await Settle(window);
    }

    /// <summary>
    /// A status longer than the sidebar is wide, such as a big library's indexing count, wraps to a second line and
    /// trims after that, rather than running past the sidebar's edge.
    /// </summary>
    static async Task ShowLongStatusAsync(Window window)
    {
        var sidebar = window.FindName("Sidebar") as FrameworkElement ?? throw new InvalidOperationException("The sidebar wasn't found.");
        var summary = window.FindName("StatusSummary") as TextBlock ?? throw new InvalidOperationException("The sidebar status wasn't found.");
        var binding = System.Windows.Data.BindingOperations.GetBinding(summary, TextBlock.TextProperty);
        try
        {
            foreach (var text in new[] { "Indexing · 123,456 of 234,567 searchable", string.Join(" ", Enumerable.Repeat("Indexing · 123,456 of 234,567 searchable", 4)) })
            {
                summary.Text = text;
                await Settle(window);
                if (!summary.IsVisible) throw new InvalidOperationException("The sidebar status isn't showing.");
                var bounds = summary.TransformToAncestor(sidebar).TransformBounds(new Rect(summary.RenderSize));
                if (bounds.Right > sidebar.ActualWidth)
                    throw new InvalidOperationException($"The sidebar status ends at {bounds.Right:0}, past the sidebar's width of {sidebar.ActualWidth:0}.");
                // Layout rounding at 125% scaling can add a fraction of a pixel to the cap.
                if (summary.ActualHeight > summary.MaxHeight + 1)
                    throw new InvalidOperationException($"The sidebar status is {summary.ActualHeight:0} high, more than two lines.");
            }
        }
        finally
        {
            if (binding is not null) summary.SetBinding(TextBlock.TextProperty, binding);
        }
    }

    /// <summary>
    /// Settings with a library in it, from the Library page and back to it: the Library's and Home's Manage folders
    /// open the Library section, which describes each folder; Processing
    /// shows each step of indexing; and Back returns to the section that was showing.
    /// </summary>
    static async Task ShowSettingsAsync(IServiceProvider services, Window window)
    {
        var navigation = services.GetRequiredService<INavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var libraryPage = shell.CurrentPage as LibraryViewModel ?? throw new InvalidOperationException("The Library isn't showing.");
        libraryPage.ManageFoldersCommand.Execute(null);
        var settings = await ExpectSettingsAsync(window, shell, SettingsSection.Library, "The Library's Manage folders");
        var library = (LibrarySectionViewModel)settings.Selected;
        await WaitUntilAsync(window, () => library.Folders.Count > 0 && library.Folders.All(f => f.Detail.Length > 0),
            () => "Settings > Library didn't describe its folders.");
        await ShowEachSectionAsync(window, settings, "with a library");

        settings.Show(SettingsSection.Processing);
        var processing = (ProcessingSectionViewModel)settings.Selected;
        await WaitUntilAsync(window, () => processing.HasFolders, () => "Settings > Processing says there are no folders.");
        if (processing.Activity.Phases.Count != 7 || processing.Activity.Phases.Any(p => p.Status.Length == 0))
            throw new InvalidOperationException("The indexing steps aren't all described.");
        await ToggleReturnOnlineOnlyAsync(services, window, processing);

        navigation.NavigateTo(Route.Home);
        var home = shell.CurrentPage as HomeViewModel ?? throw new InvalidOperationException("The Home route didn't open Home.");
        home.ManageFoldersCommand.Execute(null);
        var fromHome = await ExpectSettingsAsync(window, shell, SettingsSection.Library, "Home's Manage folders");
        if (ReferenceEquals(fromHome, settings)) throw new InvalidOperationException("Home's Manage folders didn't open a new Settings page.");

        navigation.GoBack();
        await Settle(window);
        navigation.GoBack();
        await Settle(window);
        if (!ReferenceEquals(shell.CurrentPage, settings) || !ReferenceEquals(settings.Selected, processing))
            throw new InvalidOperationException("Back didn't return to Settings at Processing.");
        navigation.GoBack();
        await Settle(window);
        if (!ReferenceEquals(shell.CurrentPage, libraryPage)) throw new InvalidOperationException("Back didn't return from Settings to the Library.");
    }

    /// <summary>
    /// Settings > Processing's "Return files to online-only after indexing": shown and ticked to start with, saved off
    /// when it is unticked and on again when it is ticked. The smoke library isn't in OneDrive, so no file goes
    /// anywhere either way.
    /// </summary>
    static async Task ToggleReturnOnlineOnlyAsync(IServiceProvider services, Window window, ProcessingSectionViewModel processing)
    {
        var returns = services.GetRequiredService<OnlineOnlyReturns>();
        var saved = 0;
        void OnSaved(object? sender, EventArgs e) => Interlocked.Increment(ref saved);
        returns.SettingChanged += OnSaved;
        try
        {
            CheckBox? Box() => Descendants<CheckBox>(window).FirstOrDefault(c => c.Name == "ReturnOnlineOnly");
            await WaitUntilAsync(window, () => Box() is { IsVisible: true, IsEnabled: true, IsChecked: true } && processing.ReturnOnlineOnly,
                () => "Settings > Processing doesn't show Return files to online-only after indexing, ticked.");

            ((IToggleProvider)new CheckBoxAutomationPeer(Box()!).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(window, () => Volatile.Read(ref saved) == 1 && !processing.ReturnOnlineOnly && Box()?.IsChecked == false,
                () => "Unticking Return files to online-only after indexing wasn't saved.");
            if (await returns.IsOnAsync()) throw new InvalidOperationException("Return files to online-only after indexing is still on after unticking it.");

            ((IToggleProvider)new CheckBoxAutomationPeer(Box()!).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(window, () => Volatile.Read(ref saved) == 2 && processing.ReturnOnlineOnly && Box()?.IsChecked == true,
                () => "Ticking Return files to online-only after indexing again wasn't saved.");
            if (!await returns.IsOnAsync()) throw new InvalidOperationException("Return files to online-only after indexing is off after ticking it again.");
        }
        finally
        {
            returns.SettingChanged -= OnSaved;
        }
    }

    /// <summary>
    /// Settings > AI's "Scan whole books": shown and ticked to start with, saved off when it is unticked and on again when
    /// it is ticked. AI is off in the smoke library, so nothing is read either way.
    /// </summary>
    static async Task ToggleScanWholeBooksAsync(IServiceProvider services, Window window)
    {
        var page = (AiSettingsViewModel)(await OpenSettingsAsync(services, window, SettingsSection.Ai)).Selected;
        var ai = services.GetRequiredService<AiSettings>();
        var saved = 0;
        void OnSaved(object? sender, EventArgs e) => Interlocked.Increment(ref saved);
        ai.ScanWholeBooksChanged += OnSaved;
        try
        {
            CheckBox? Box() => Descendants<CheckBox>(window).FirstOrDefault(c => c.Name == "ScanWholeBooks");
            await WaitUntilAsync(window, () => Box() is { IsVisible: true, IsEnabled: true, IsChecked: true } && page.ScanWholeBooks && ai.ScanWholeBooks,
                () => "Settings > AI doesn't show Scan whole books, ticked.");

            ((IToggleProvider)new CheckBoxAutomationPeer(Box()!).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(window, () => Volatile.Read(ref saved) == 1 && !page.ScanWholeBooks && !ai.ScanWholeBooks && Box()?.IsChecked == false,
                () => "Unticking Scan whole books wasn't saved.");

            ((IToggleProvider)new CheckBoxAutomationPeer(Box()!).GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitUntilAsync(window, () => Volatile.Read(ref saved) == 2 && page.ScanWholeBooks && ai.ScanWholeBooks && Box()?.IsChecked == true,
                () => "Ticking Scan whole books again wasn't saved.");
            await AuditAsync(window, "Settings > AI with Scan whole books");
        }
        finally
        {
            ai.ScanWholeBooksChanged -= OnSaved;
        }
    }

    /// <summary>Opens Settings at <paramref name="section"/>, as a link into it does.</summary>
    static Task<SettingsViewModel> OpenSettingsAsync(IServiceProvider services, Window window, SettingsSection section)
    {
        services.GetRequiredService<SettingsLinks>().Open(section);
        return ExpectSettingsAsync(window, services.GetRequiredService<ShellViewModel>(), section, $"Opening Settings at {section}");
    }

    /// <summary>Waits for Settings to show at <paramref name="section"/> after <paramref name="link"/> was followed.</summary>
    static async Task<SettingsViewModel> ExpectSettingsAsync(Window window, ShellViewModel shell, SettingsSection section, string link)
    {
        await WaitUntilAsync(window, () => shell.CurrentPage is SettingsViewModel settings && settings.Selected.Section == section,
            () => $"{link} opened {(shell.CurrentPage as SettingsViewModel)?.Selected.Label ?? shell.CurrentPage?.Title}, not Settings > {section}.");
        return (SettingsViewModel)shell.CurrentPage!;
    }

    /// <summary>Lets the window work until <paramref name="condition"/> holds, or fails after a few seconds.</summary>
    static async Task WaitUntilAsync(Window window, Func<bool> condition, Func<string> failure)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (true)
        {
            await Settle(window);
            if (condition()) return;
            if (Stopwatch.GetTimestamp() > deadline) throw new InvalidOperationException(failure());
            await Task.Delay(50);
        }
    }

    /// <summary>WIC is only on Windows, so the cover codec is checked here rather than in the unit tests.</summary>
    static void CheckImageCodec()
    {
        var codec = new WpfImageCodec();
        var pixels = new byte[16 * 8 * 4];
        Array.Fill(pixels, (byte)200);
        using var jpeg = new System.IO.MemoryStream(codec.EncodeJpeg(pixels, 16, 8, 16 * 4));
        if (codec.ReadSize(jpeg) != (16, 8)) throw new InvalidOperationException("A JPEG cover did not read back at 16x8.");
        jpeg.Position = 0;
        using var thumbnail = new System.IO.MemoryStream(codec.Thumbnail(jpeg, 4) ?? throw new InvalidOperationException("No thumbnail was made."));
        if (codec.ReadSize(thumbnail)?.Width != 4) throw new InvalidOperationException("The thumbnail is not 4 px wide.");
        if (codec.ReadSize(new System.IO.MemoryStream([1, 2, 3])) is not null) throw new InvalidOperationException("Garbage read as an image.");
        Log.Information("Smoke test: image codec works off the UI thread");
    }

    static async Task Settle(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    sealed class BindingErrorListener : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (message is not null) Errors.Add(message);
        }
    }

    /// <summary>
    /// The search box's field guide, by keyboard alone: Ctrl+K's command focuses the empty box and the guide lists
    /// every field in the theme's text colour; Down and Enter pick system:, which lists the library's systems, and a
    /// value; Down reopens it, and Tab and Enter add type:adventure. The search finds the Haunted Inn. Then Esc closes
    /// the guide and a second Esc clears the search.
    /// </summary>
    static async Task UseSearchGuideAsync(IServiceProvider services, Window window, int books)
    {
        var guide = services.GetRequiredService<SearchGuideViewModel>();
        var search = services.GetRequiredService<SearchState>();
        var page = services.GetRequiredService<ShellViewModel>().CurrentPage as LibraryViewModel
            ?? throw new InvalidOperationException("The search guide check expects to start in the Library.");
        var box = (TextBox)window.FindName("Search");
        var popup = (System.Windows.Controls.Primitives.Popup)window.FindName("SearchGuide");
        if (box.Text.Length > 0 || guide.IsOpen) throw new InvalidOperationException($"The search box isn't empty and closed before the guide check: \"{box.Text}\".");

        // Focus must arrive, not already be there, for the box to open the guide.
        if (box.IsKeyboardFocused) Keyboard.ClearFocus();
        window.Activate();
        ShellCommands.FocusSearch.Execute(null, window);
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (!box.IsKeyboardFocused && Stopwatch.GetTimestamp() < deadline)
        {
            await Settle(window);
            await Task.Delay(50);
        }
        var focused = box.IsKeyboardFocused;
        if (!focused)
        {
            // A window that isn't in the foreground may not get keyboard focus; drive the same handler focus would.
            Log.Warning("Smoke test: the search box didn't get keyboard focus, so the guide is opened as focus would open it");
            guide.Focused(box.Text, box.CaretIndex);
        }
        var rows = (DependencyObject)window.FindName("SearchGuideRows");
        TextBlock? row = null;
        await WaitUntilAsync(window, () => popup.IsOpen && guide.Suggestions.Count == SearchFields.All.Count && popup.Child is { IsVisible: true }
            && (row = FindChild<TextBlock>(rows)) is not null,
            () => $"Focusing the empty search box didn't show the guide's rows for every field ({guide.Suggestions.Count} rows, open {popup.IsOpen}).");

        // A popup doesn't take the window's text colour, so the guide sets the theme's own.
        var text = ((System.Windows.Media.SolidColorBrush)window.FindResource("Bt.Text")).Color;
        if (popup.Child is not Border panel || System.Windows.Documents.TextElement.GetForeground(panel) is not System.Windows.Media.SolidColorBrush { } brush
            || brush.Color != text || row?.Foreground is not System.Windows.Media.SolidColorBrush { } rowBrush || rowBrush.Color != text)
            throw new InvalidOperationException("The search guide's text isn't in the theme's text colour.");

        await HighlightAsync(window, box, guide, s => s is FieldSuggestionViewModel { Field.Field: SearchField.System }, "system:");
        Press(box, Key.Enter);
        await WaitUntilAsync(window, () => box.Text == "system:" && box.CaretIndex == 7 && guide.Suggestions.Any(s => s is ValueSuggestionViewModel { Value.Value: "dnd" }),
            () => $"Picking system: left \"{box.Text}\" with {guide.Suggestions.Count} rows, not the library's systems.");
        if (focused && !box.IsKeyboardFocused) throw new InvalidOperationException("Picking a field took focus out of the search box.");

        await HighlightAsync(window, box, guide, s => s is ValueSuggestionViewModel { Value.Value: "dnd" }, "system:dnd");
        Press(box, Key.Enter);
        await WaitUntilAsync(window, () => box.Text == "system:dnd " && !guide.IsOpen, () => $"Picking D&D left \"{box.Text}\" (guide open {guide.IsOpen}).");

        // Down opens the guide again after a finished value; Tab picks like Enter.
        Press(box, Key.Down);
        await WaitUntilAsync(window, () => guide.IsOpen && guide.Suggestions.Count == SearchFields.All.Count, () => "Down didn't reopen the search guide.");
        await HighlightAsync(window, box, guide, s => s is FieldSuggestionViewModel { Field.Field: SearchField.Type }, "type:");
        Press(box, Key.Tab);
        await WaitUntilAsync(window, () => box.Text == "system:dnd type:" && guide.Suggestions.Any(s => s is ValueSuggestionViewModel { Value.Value: "adventure" }),
            () => $"Picking type: left \"{box.Text}\" with {guide.Suggestions.Count} rows, not the library's types.");
        await HighlightAsync(window, box, guide, s => s is ValueSuggestionViewModel { Value.Value: "adventure" }, "type:adventure");
        Press(box, Key.Enter);
        await WaitUntilAsync(window, () => box.Text == "system:dnd type:adventure " && search.Text == "system:dnd type:adventure" && page.Items is [{ Title: "Haunted Inn" }],
            () => $"The search built from the guide, \"{box.Text}\", didn't find just the Haunted Inn ({page.Items.Count} found).");

        // Esc closes the guide and keeps the search; a second Esc clears it, as before the guide.
        Press(box, Key.Down);
        await WaitUntilAsync(window, () => guide.IsOpen, () => "Down didn't open the search guide.");
        Press(box, Key.Escape);
        await WaitUntilAsync(window, () => !guide.IsOpen && !popup.IsOpen && box.Text.Length > 0, () => "Esc didn't just close the search guide.");
        Press(box, Key.Escape);
        await WaitUntilAsync(window, () => box.Text.Length == 0 && !search.IsSearching && !guide.IsOpen && page.Items.Count == books,
            () => "A second Esc didn't clear the search.");
    }

    /// <summary>Presses Down until the guide highlights the row <paramref name="wanted"/> picks, and the box names it for screen readers.</summary>
    static async Task HighlightAsync(Window window, TextBox box, SearchGuideViewModel guide, Func<GuideSuggestionViewModel, bool> wanted, string name)
    {
        for (var presses = 0; guide.Highlighted is not { } row || !wanted(row); presses++)
        {
            if (presses > guide.Suggestions.Count) throw new InvalidOperationException($"Down never reached {name} in the search guide.");
            Press(box, Key.Down);
            await Settle(window);
        }
        if (System.Windows.Automation.AutomationProperties.GetHelpText(box) != guide.Highlighted.Spoken || !guide.Highlighted.Spoken.Contains(name, StringComparison.Ordinal))
            throw new InvalidOperationException($"The search box doesn't tell screen readers that {name} is highlighted.");
    }

    /// <summary>A key press as the search box sees it first. Each key the guide uses must be handled there.</summary>
    static void Press(TextBox box, Key key)
    {
        var source = PresentationSource.FromVisual(box) ?? throw new InvalidOperationException("The search box isn't on screen.");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        box.RaiseEvent(args);
        if (!args.Handled) throw new InvalidOperationException($"The search box didn't handle {key}.");
    }
}
