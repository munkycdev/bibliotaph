using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Bibliotaph.Api.Contracts;
using Bibliotaph.Catalog;
using Bibliotaph.Core;
using Bibliotaph.Core.Reading;
using Bibliotaph.Core.Search;
using Bibliotaph.Index;
using Bibliotaph.Processing;
using Bibliotaph.Server.Auth;
using Bibliotaph.Server.Libraries;
using Bibliotaph.Server.Storage;
using Bibliotaph.Storage;
using Microsoft.EntityFrameworkCore;

namespace Bibliotaph.Server.Api;

/// <summary>
/// The reader: a book to open, and a short-lived link to its file in the user's
/// storage, which the browser reads byte ranges from itself. A book's bytes never pass through the server.
/// </summary>
public static partial class ReaderApi
{
    /// <summary>Find stops counting here.</summary>
    const int MaxMatches = 2000;

    public static void MapReaderApi(this RouteGroupBuilder api)
    {
        // An ordinary open goes back to the page the book was left at; a search hit, a page asked for, an adventure or
        // a binder's item opens where it says and keeps nothing. A reader popped out goes on keeping its place (keep).
        api.MapGet("/library/books/{entryId:long}/reader", async (long entryId, long? doc, int? page, string? q, bool? keep, long? item,
            ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await OpenAsync(lease.Library, new EntryId(entryId), doc, page, q, keep == true, ct, item) is { } book ? Results.Ok(book) : Results.NotFound();
        });

        // What a browser that keeps favorites and binders offline downloads; each file's link is asked for as the reader's is.
        api.MapGet("/library/offline-books", async (ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await OfflineBooksAsync(lease.Library, ct);
        });

        // A track or an album for the player: its tracks from the one asked for, each read like a book through its link.
        api.MapGet("/library/books/{entryId:long}/tracks", async (long entryId, long? doc, ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await TracksAsync(lease.Library, new EntryId(entryId), doc, ct) is { } queue ? Results.Ok(queue) : Results.NotFound();
        });

        var document = api.MapGroup("/library/documents/{documentId:long}");

        // Asked for when the book opens and again whenever the link has expired, which takes about an hour.
        document.MapGet("/link", async (long documentId, ClaimsPrincipal principal, UserLibraries libraries, ReadLinks links, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await LinkAsync(lease.Library, links, documentId, ct);
        });

        document.MapGet("/find", async (long documentId, string q, int? from, int? to, ClaimsPrincipal principal, UserLibraries libraries,
            CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            var texts = await lease.Library.Get<IndexQueries>().GetPageTextsAsync(documentId, ct);
            return new ReaderFind(Find(texts.Select(t => (t.PdfPage, t.Text)), q, from, to));
        });

        // An adventure's cover is its first page, so only a whole PDF can have another.
        document.MapPut("/cover-page", async (long documentId, ReaderCover cover, ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await UseCoverAsync(lease.Library, documentId, cover.Page, ct) is { } used ? Results.Ok(used) : Results.NotFound();
        });

        // Mark as adventure and Index as its own adventure…: pages typed as the book numbers them.
        document.MapPost("/parts", async (long documentId, PartEdit edit, ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return Results.Ok(await MarkAsync(lease.Library, documentId, edit, ct));
        });

        // Asked for when the reader first needs it, since a book without page labels reads every page's text for it.
        document.MapGet("/printed-pages", async (long documentId, ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return await PrintedPagesAsync(lease.Library, documentId, ct);
        });

        document.MapGet("/bookmark", async (long documentId, int page, ClaimsPrincipal principal, UserLibraries libraries, CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            return new ReaderBookmark(await lease.Library.Get<SessionsService>().SuggestLabelAsync(documentId, page, ct));
        });

        document.MapPut("/position", async (long documentId, ReaderPosition position, ClaimsPrincipal principal, UserLibraries libraries,
            CancellationToken ct) =>
        {
            await using var lease = await libraries.OpenAsync(principal.UserId()!, ct);
            await lease.Library.Get<ReadingService>().SavePositionAsync(documentId, Math.Max(0, position.Page), ct);
            return Results.NoContent();
        });
    }

    /// <summary>
    /// The book as the reader opens it. A guest (a player reading through Nornis) opens it as it is: no place kept or
    /// recorded, no favourite, no cover page, so the game master's library notes nothing about them.
    /// </summary>
    internal static async Task<ReaderBook?> OpenAsync(UserLibrary library, EntryId entryId, long? asked, int? page, string? q, bool keep,
        CancellationToken ct, long? itemId = null, bool guest = false)
    {
        var queries = library.Get<LibraryQueries>();
        if (await queries.GetDetailsAsync(entryId, ct) is not { } details) return null;
        // A binder's item opens in the file and at the pages it resolves to now, called by its own name.
        var opened = itemId is { } wanted ? await ItemAsync(library, entryId, wanted, ct) : null;
        if (itemId is not null && opened is null) return null;
        if (opened is { Target.DocumentId: { } itemDocument })
        {
            asked ??= itemDocument;
            page ??= opened.Value.Target.FirstPage;
        }
        var entry = details.Entry;
        var favorite = !guest && await library.Get<FavoritesService>().IsFavoriteAsync(entryId, ct);
        var marks = q is { Length: > 0 } ? SearchQuery.Parse(q).HighlightTerms() : [];

        if (entry.IsElsewhere)
            return Unreadable(entry, favorite, new ReaderProblem("Nothing to open here.", "This book is owned elsewhere, so Bibliotaph has no file of it to show."));

        // A pack opens at the file asked for, or its first; any other card at the file asked for, or its own.
        var pack = entry.IsPack ? await queries.GetPackImagesAsync(entryId, ct) : [];
        var documentId = asked is { } id && id > 0 ? id
            : entry.IsPack ? pack.Select(i => i.DocumentId).FirstOrDefault()
            : entry.DocumentId;
        if (documentId == 0 || await library.Get<LibraryStore>().GetSourceAsync(documentId, ct) is not { } source) return null;

        await using var db = library.Catalog.CreateContext();
        var size = await db.FileLocations.Where(l => l.DocumentId == documentId).Select(l => (long?)l.SizeBytes).FirstOrDefaultAsync(ct) ?? 0;
        var index = library.Get<IndexQueries>();
        var labels = await index.GetPageLabelsAsync(documentId, ct);
        var pageCount = await index.GetPageCountAsync(documentId, ct) ?? 0;
        var part = opened is null && entry is { IsPart: true, Pages: { } pages } && entry.DocumentId == documentId ? new ReaderPart(pages.First, pages.Last) : null;
        var title = opened is { } named ? named.Heading : part is not null ? $"{entry.Title} · in {entry.ParentTitle ?? "its file"}" : entry.Title;
        var format = source.Format;
        var readerKind = SourceFormats.IsPicture(format) ? ReaderKinds.Image : SourceFormats.IsEbook(format) ? ReaderKinds.Ebook : ReaderKinds.Pdf;
        // As the Windows reader's line: "PDF · 320 pages", "EPUB · 87 pages", "JPG image", "WEBM video", and the pack it's in.
        var kind = readerKind == ReaderKinds.Image
            ? $"{CardText.FormatName(format)} {(SourceFormats.IsVideo(format) ? "video" : "image")}"
            : $"{CardText.FormatName(format)} · {pageCount.ToString("N0", CultureInfo.CurrentCulture)} {(pageCount == 1 ? "page" : "pages")}";
        if (entry.IsPack) kind = $"{kind} in {entry.PackTitle ?? entry.Title}";
        // The game master's folders are theirs, not a guest's to see.
        var subtitle = string.Join(" · ", new[] { kind, guest ? null : source.FolderHint }.Where(s => !string.IsNullOrEmpty(s)));

        var reading = library.Get<ReadingService>();
        var ordinary = !guest && page is null && string.IsNullOrWhiteSpace(q) && part is null && opened is null;
        var kept = ordinary ? await reading.GetPositionAsync(documentId, ct) : 0;
        var start = Math.Clamp(page ?? part?.FirstPage ?? kept, 0, Math.Max(0, pageCount - 1));
        var notice = kept > 0 && start == kept ? $"Back at page {ReaderPageNumbers.Display(start, labels)}, where you left off." : null;
        // Home's Recently opened, as an open in the Windows app records it.
        if (!guest) await reading.RecordOpenAsync(documentId, ct);

        var problem = source.InArchive
            ? new ReaderProblem("This file is inside a ZIP.", "Bibliotaph on the web can't open a file inside a ZIP yet. The Windows app can.")
            : null;
        return new ReaderBook(entryId.Value, documentId, title, subtitle, format, source.ContentHash, size, labels, pageCount, start, part, marks,
            favorite, problem, notice)
        {
            Outline = await OutlineAsync(library, documentId, pageCount, labels, part, ct),
            KeepsPlace = !guest && (ordinary || keep),
            Kind = readerKind,
            Pack = [.. pack.Select(p => new ReaderPackFile(p.DocumentId, p.Name, SourceFormats.IsPicture(p.Format), p.MemberEntryId.Value))],
            CoverPage = readerKind == ReaderKinds.Pdf && !guest ? await library.Get<CoverPages>().GetAsync(documentId, ct) : 0,
            Item = opened is { } open && open.Target.DocumentId == documentId ? ToItem(open, readerKind != ReaderKinds.Image) : null,
        };
    }

    /// <summary>
    /// What the player plays for a card: an album's tracks in its order from <paramref name="asked"/> (else its first),
    /// or the card's own track. Null when it has no audio. Records the open, for Home, as the Windows player does.
    /// </summary>
    internal static async Task<PlayerTracks?> TracksAsync(UserLibrary library, EntryId entryId, long? asked, CancellationToken ct)
    {
        var queries = library.Get<LibraryQueries>();
        if (await queries.GetDetailsAsync(entryId, ct) is not { Entry: { IsElsewhere: false } entry }) return null;
        List<long> ids = entry.IsPack
            ? [.. (await queries.GetPackImagesAsync(entryId, ct)).Where(p => SourceFormats.IsAudio(p.Format)).Select(p => p.DocumentId)]
            : SourceFormats.IsAudio(entry.Format) ? [entry.DocumentId] : [];
        if (ids.Count == 0) return null;
        var found = await queries.GetTracksAsync(ids, ct);
        var store = library.Get<LibraryStore>();
        await using var db = library.Catalog.CreateContext();
        var located = await db.FileLocations.Where(l => l.DocumentId != null && ids.Contains(l.DocumentId.Value))
            .Select(l => new { DocumentId = l.DocumentId!.Value, l.SizeBytes }).ToListAsync(ct);
        var sizes = located.GroupBy(l => l.DocumentId).ToDictionary(g => g.Key, g => g.Max(l => l.SizeBytes));
        var albumCover = ids.Select(id => found.GetValueOrDefault(id)?.Cover).FirstOrDefault(c => c is not null);
        List<PlayerTrack> tracks = [];
        foreach (var id in ids)
        {
            if (!found.TryGetValue(id, out var track) || await store.GetSourceAsync(id, ct) is not { } source) continue;
            var problem = source.InArchive ? "Bibliotaph on the web can't play a file inside a ZIP yet. The Windows app can." : null;
            tracks.Add(new PlayerTrack(id, track.Title, track.Artist, source.Format, Bibliotaph.Audio.AudioFile.MediaType(source.Format) ?? "audio/mpeg",
                source.ContentHash, sizes.GetValueOrDefault(id), (long?)track.Duration?.TotalMilliseconds, track.Cover ?? albumCover, problem));
        }
        if (tracks.Count == 0) return null;
        var start = Math.Max(0, tracks.FindIndex(t => t.DocumentId == asked));
        await library.Get<ReadingService>().RecordOpenAsync(tracks[start].DocumentId, ct);
        return new PlayerTracks(entryId.Value, entry.IsPack ? entry.Title : null, start, tracks);
    }

    /// <summary>A binder's item, its binder's title, its name and where it opens now; null when it isn't this book's.</summary>
    static async Task<(SessionItemInfo Item, string Binder, string Heading, SessionItemTarget Target)?> ItemAsync(UserLibrary library, EntryId entryId,
        long itemId, CancellationToken ct)
    {
        var sessions = library.Get<SessionsService>();
        if (await library.Get<SessionStore>().GetItemAsync(itemId, ct) is not { } item || item.EntryId != entryId
            || await sessions.GetAsync(item.PackId, ct) is not { } contents || await sessions.ResolveItemAsync(itemId, ct) is not { } target)
            return null;
        var rows = await BinderRows.BuildAsync(sessions, library.Get<LibraryQueries>(), contents, ct);
        var heading = rows.Select(r => r.Item).FirstOrDefault(r => r?.Item.Id == itemId)?.Heading ?? BinderText.NoBook;
        return (item, contents.Pack.Title, heading, target);
    }

    /// <summary>
    /// The banner over a binder item's pages: a page that changed since it was added, with Use
    /// this page; or why it opens where it does, as in the file it was added from.
    /// </summary>
    static ReaderItem ToItem((SessionItemInfo Item, string Binder, string Heading, SessionItemTarget Target) open, bool hasPages)
    {
        var (item, binder, _, target) = open;
        var banner = target.State switch
        {
            SessionItemState.Changed => $"This page changed since it was added to {binder}. If this isn't the right page, go to it, then choose Use this page.",
            SessionItemState.Original or SessionItemState.Pending => target.Reason,
            _ => null,
        };
        return new ReaderItem(item.Id, binder, target.FirstPage, target.LastPage, item.Range is null, banner, target.State == SessionItemState.Changed && hasPages);
    }

    internal static async Task<ReaderCoverUsed?> UseCoverAsync(UserLibrary library, long documentId, int page, CancellationToken ct)
    {
        if (await library.Get<LibraryStore>().GetSourceAsync(documentId, ct) is not { Format: SourceFormats.Pdf }) return null;
        var pageCount = await library.Get<IndexQueries>().GetPageCountAsync(documentId, ct) ?? 0;
        page = page > 0 && page < pageCount ? page : 0;
        var drawn = await library.Get<CoverPages>().UseAsync(documentId, page, ct);
        return new ReaderCoverUsed(page, !drawn ? "The cover will change when the file is next read."
            : page == 0 ? "The first page is the cover again." : "This page is the cover now.");
    }

    /// <summary>
    /// Where the book's printed page numbers are: its page labels, or failing those
    /// the numbers printed at the top or foot of its pages; and the pages under an index or contents bookmark.
    /// </summary>
    internal static async Task<ReaderPrintedPages> PrintedPagesAsync(UserLibrary library, long documentId, CancellationToken ct)
    {
        var index = library.Get<IndexQueries>();
        var pageCount = await index.GetPageCountAsync(documentId, ct) ?? 0;
        var printed = PrintedPages.FromLabels(await index.GetPageLabelsAsync(documentId, ct), pageCount);
        if (!printed.IsKnown) printed = PrintedPages.FromFolios((await index.GetPageTextsAsync(documentId, ct)).Select(t => (t.PdfPage, t.Text)), pageCount);
        var outline = await index.GetOutlineAsync(documentId, ct);
        var listed = PageReferences.ListedPages([.. outline.Select(o => (o.Title, o.PdfPage, o.Depth))], pageCount);
        return new ReaderPrintedPages(printed.ToTable(), printed.Source == PrintedPagesSource.Labels, [.. listed.Order()]);
    }

    internal static async Task<EditResult> MarkAsync(UserLibrary library, long documentId, PartEdit edit, CancellationToken ct)
    {
        var title = edit.Title?.Trim() ?? "";
        if (title.Length == 0) return new EditResult(null, "Give the adventure a title.");
        var index = library.Get<IndexQueries>();
        var labels = await index.GetPageLabelsAsync(documentId, ct);
        var pageCount = await index.GetPageCountAsync(documentId, ct) ?? 0;
        if (ReaderPageNumbers.Find(edit.From, labels, pageCount) is not { } first
            || (edit.To.Trim().Length == 0 ? first : ReaderPageNumbers.Find(edit.To, labels, pageCount)) is not { } last)
            return new EditResult(null, PagesHint);
        var added = await library.Get<PartsService>().AddAsync(documentId, new PartPages(Math.Min(first, last), Math.Max(first, last)), title, ct);
        return added.Problem is { } problem ? new EditResult(null, problem) : new EditResult(null, Message: $"“{title}” has a card of its own in the Library now.");
    }

    /// <summary>As the reader's page boxes say it.</summary>
    internal const string PagesHint = "Type pages as the book numbers them, or PDF page numbers.";

    /// <summary>
    /// The file's bookmarks, with what the AI found in each chapter under the bookmark the chapter starts at. A file with
    /// no bookmarks lists the scanned chapters themselves.
    /// </summary>
    static async Task<IReadOnlyList<ReaderOutline>> OutlineAsync(UserLibrary library, long documentId, int pageCount, IReadOnlyList<string?> labels,
        ReaderPart? part, CancellationToken ct)
    {
        var chapters = await library.Get<ChapterQueries>().GetChaptersAsync(documentId, ct);
        var found = chapters.Where(c => c.Tags.Count > 0)
            .GroupBy(c => c.FirstPage)
            .ToDictionary(g => g.Key, g => "Found inside: " + string.Join(" · ", ChapterFields.Describe(g.First().Tags)));
        // Index as its own adventure… runs a bookmark's pages to the next at its depth or above,
        // over every bookmark the file has, shown or not.
        var bookmarks = await library.Get<IndexQueries>().GetOutlineAsync(documentId, ct);
        var starts = bookmarks.Select(o => (o.PdfPage, Math.Min(o.Depth, 5))).ToList();
        var outline = bookmarks
            .Select((o, i) => (o, i))
            .Where(p => p.o.PdfPage >= 0 && p.o.PdfPage < pageCount && !string.IsNullOrWhiteSpace(p.o.Title))
            .Select(p => new ReaderOutline(p.o.Title.Trim(), p.o.PdfPage, Math.Min(p.o.Depth, 5), ReaderPageNumbers.Display(p.o.PdfPage, labels),
                part?.Contains(p.o.PdfPage) == true) { LastPage = PartRanges.FromBookmark(starts, p.i, pageCount).Last })
            .ToList();
        if (outline.Count == 0)
            return [.. chapters.Where(c => c.FirstPage < pageCount).Select(c => new ReaderOutline(c.Title, c.FirstPage, 0,
                ReaderPageNumbers.Display(c.FirstPage, labels), part?.Contains(c.FirstPage) == true, found.GetValueOrDefault(c.FirstPage))
                { LastPage = Math.Clamp(c.LastPage, c.FirstPage, pageCount - 1) })];
        // The shallowest bookmark at a chapter's first page is the chapter's own.
        var chapterStarts = outline.Select((o, i) => (o, i)).Where(p => found.ContainsKey(p.o.Page))
            .GroupBy(p => p.o.Page).Select(g => g.MinBy(p => p.o.Depth).i).ToHashSet();
        return [.. outline.Select((o, i) => chapterStarts.Contains(i) ? o with { Found = found[o.Page] } : o)];
    }

    static ReaderBook Unreadable(LibraryEntry entry, bool favorite, ReaderProblem problem) =>
        new(entry.EntryId.Value, 0, entry.Title, "", "", "", 0, [], 0, 0, null, [], favorite, problem);

    internal static async Task<IReadOnlyList<OfflineBook>> OfflineBooksAsync(UserLibrary library, CancellationToken ct)
    {
        var wanted = await library.Get<OfflineBooks>().ListAsync(ct);
        if (wanted.Count == 0) return [];
        var documentIds = wanted.Select(b => b.DocumentId).ToList();
        await using var db = library.Catalog.CreateContext();
        var sizes = (await db.FileLocations.AsNoTracking().Where(l => l.DocumentId != null && documentIds.Contains(l.DocumentId.Value))
                .Select(l => new { DocumentId = l.DocumentId!.Value, l.SizeBytes }).ToListAsync(ct))
            .GroupBy(l => l.DocumentId).ToDictionary(g => g.Key, g => g.Max(l => l.SizeBytes));
        var titles = await library.Get<IndexQueries>().GetEntryTitlesAsync([.. wanted.Select(b => b.EntryId).Distinct()], ct);
        var store = library.Get<LibraryStore>();
        List<OfflineBook> books = [];
        foreach (var book in wanted)
        {
            // A file that has gone, or one in a ZIP, which the reader can't read by ranges, isn't kept.
            var size = sizes.GetValueOrDefault(book.DocumentId);
            if (size <= 0 || await store.GetSourceAsync(book.DocumentId, ct) is not { InArchive: false } source) continue;
            // The reader's key for the same file, so a book read before is already here.
            books.Add(new OfflineBook(book.EntryId.Value, book.DocumentId, titles.GetValueOrDefault(book.EntryId) ?? "", source.ContentHash, size, book.Why));
        }
        return books;
    }

    internal static async Task<ReaderLink> LinkAsync(UserLibrary library, ReadLinks links, long documentId, CancellationToken ct)
    {
        if (await library.Get<LibraryStore>().GetSourceAsync(documentId, ct) is not { } source)
            return new ReaderLink(null, new ReaderProblem("This book isn't in your library any more.", "It may have been removed since the page opened."));
        foreach (var path in new[] { source.FullPath }.Concat(source.AllPaths).Distinct())
        {
            if (library.Drives.Locate(path) is not { } found) continue;
            var (drive, at) = found;
            try
            {
                if (drive.HasReadLinks)
                {
                    if (await drive.ReadLinkAsync(at.Path, ct) is { } url) return new ReaderLink(url);
                }
                // No link a page here can read: the server reads it, once it knows the file is there.
                else if (await drive.ItemAsync(at.Path, ct) is { IsFolder: false }) return new ReaderLink(links.For(library.Drives.UserId, path));
            }
            catch (StorageException)
            {
                // Another copy may still be there.
            }
        }
        return new ReaderLink(null, new ReaderProblem("The file couldn't be found.",
            "It isn't where Bibliotaph last saw it in your storage, or the drive needs connecting again in Settings."));
    }

    /// <summary>
    /// Every page with a match of what was typed, ignoring case and how the text breaks across lines, in the pages
    /// given (an adventure's), up to <see cref="MaxMatches"/> in all.
    /// </summary>
    internal static IReadOnlyList<ReaderFindPage> Find(IEnumerable<(int Page, string Text)> pages, string query, int? from, int? to)
    {
        var words = Spaces().Split(query.Trim()).Where(w => w.Length > 0).Select(Regex.Escape).ToList();
        if (words.Count == 0) return [];
        var pattern = new Regex(string.Join(@"\s+", words), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        var found = new List<ReaderFindPage>();
        var total = 0;
        foreach (var (page, text) in pages.OrderBy(p => p.Page))
        {
            if (page < (from ?? 0) || page > (to ?? int.MaxValue)) continue;
            var count = Math.Min(pattern.Count(text), MaxMatches - total);
            if (count == 0) continue;
            found.Add(new ReaderFindPage(page, count));
            total += count;
            if (total >= MaxMatches) break;
        }
        return found;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
