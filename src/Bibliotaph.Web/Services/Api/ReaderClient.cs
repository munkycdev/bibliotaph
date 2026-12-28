using System.Globalization;
using Bibliotaph.Api.Contracts;

namespace Bibliotaph.Web.Services;

/// <summary>The reader: the book open, its link, passwords, Find, the page kept, and the Notes panel; and a player's guest reader.</summary>
public sealed class ReaderClient(ApiHttp http)
{
    /// <summary>A book to read: the card's own file, or <paramref name="documentId"/> in a pack; at a page, or with a search's words.</summary>
    public Task<ReaderBook> ReaderAsync(long entryId, long? documentId, int? page, string? q, bool keep, long? item = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (item is { } binderItem) query.Add($"item={binderItem.ToString(CultureInfo.InvariantCulture)}");
        if (documentId is { } doc) query.Add($"doc={doc.ToString(CultureInfo.InvariantCulture)}");
        if (page is { } at) query.Add($"page={at.ToString(CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrWhiteSpace(q)) query.Add($"q={Uri.EscapeDataString(q)}");
        if (keep) query.Add("keep=true");
        var url = $"{Book(entryId)}/reader" + (query.Count > 0 ? "?" + string.Join('&', query) : "");
        return http.SendAsync<ReaderBook>(HttpMethod.Get, url, null, ct);
    }

    public Task<ReaderLink> ReaderLinkAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderLink>(HttpMethod.Get, $"{Document(documentId)}/link", null, ct);

    /// <summary>The files favorites and binders need, for a browser that keeps them offline.</summary>
    public Task<List<OfflineBook>> OfflineBooksAsync(CancellationToken ct = default) =>
        http.SendAsync<List<OfflineBook>>(HttpMethod.Get, "api/library/offline-books", null, ct);

    /// <summary>A track's or an album's tracks for the player, from <paramref name="documentId"/> in an album.</summary>
    public Task<PlayerTracks> TracksAsync(long entryId, long? documentId, CancellationToken ct = default) =>
        http.SendAsync<PlayerTracks>(HttpMethod.Get,
            $"{Book(entryId)}/tracks" + (documentId is { } doc ? $"?doc={doc.ToString(CultureInfo.InvariantCulture)}" : ""), null, ct);

    /// <summary>The password remembered for a locked PDF, tried before the reader asks.</summary>
    public Task<ReaderPassword> RememberedPasswordAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderPassword>(HttpMethod.Get, $"{Document(documentId)}/password", null, ct);

    /// <summary>A password that opened the book, for indexing to read it with and, when asked, to remember.</summary>
    public Task UsePasswordAsync(long documentId, ReaderPasswordUse use, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Post, $"{Document(documentId)}/password", use, ct);

    /// <summary>Forgets a remembered password that no longer opens the book.</summary>
    public Task ForgetPasswordAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"{Document(documentId)}/password", null, ct);

    /// <summary>Settings › Passwords: the books with a remembered password.</summary>
    public Task<List<RememberedPassword>> RememberedPasswordsAsync(CancellationToken ct = default) =>
        http.SendAsync<List<RememberedPassword>>(HttpMethod.Get, "api/library/passwords", null, ct);

    public Task<List<RememberedPassword>> ForgetRememberedPasswordAsync(string contentHash, CancellationToken ct = default) =>
        http.SendAsync<List<RememberedPassword>>(HttpMethod.Delete, $"api/library/passwords/{Uri.EscapeDataString(contentHash)}", null, ct);

    public Task<List<RememberedPassword>> ForgetAllPasswordsAsync(CancellationToken ct = default) =>
        http.SendAsync<List<RememberedPassword>>(HttpMethod.Delete, "api/library/passwords", null, ct);

    /// <summary>Every page with a match, in pages <paramref name="from"/> to <paramref name="to"/> when given (an adventure's).</summary>
    public Task<ReaderFind> FindInBookAsync(long documentId, string text, int? from, int? to, CancellationToken ct = default) =>
        http.SendAsync<ReaderFind>(HttpMethod.Get, FindUrl(Document(documentId), text, from, to), null, ct);

    public Task SavePositionAsync(long documentId, int page, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"{Document(documentId)}/position", new ReaderPosition(page), ct);

    /// <summary>Use this page as the cover: a page of a whole PDF, or 0 for its first page again.</summary>
    public Task<ReaderCoverUsed> UseCoverPageAsync(long documentId, int page, CancellationToken ct = default) =>
        http.SendAsync<ReaderCoverUsed>(HttpMethod.Put, $"{Document(documentId)}/cover-page", new ReaderCover(page), ct);

    /// <summary>Mark as adventure in the reader: pages of the file open there, typed as the reader names them.</summary>
    public Task<EditResult> MarkAdventureAsync(long documentId, PartEdit part, CancellationToken ct = default) =>
        http.SendAsync<EditResult>(HttpMethod.Post, $"{Document(documentId)}/parts", part, ct);

    /// <summary>How the book numbers its pages, for links made from the printed numbers on its index and contents pages.</summary>
    public Task<ReaderPrintedPages> PrintedPagesAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderPrintedPages>(HttpMethod.Get, $"{Document(documentId)}/printed-pages", null, ct);

    /// <summary>The bookmark a page sits under, which Add pages… starts its label with.</summary>
    public Task<ReaderBookmark> BookmarkAsync(long documentId, int page, CancellationToken ct = default) =>
        http.SendAsync<ReaderBookmark>(HttpMethod.Get, $"{Document(documentId)}/bookmark?page={page.ToString(CultureInfo.InvariantCulture)}", null, ct);

    public Task<ReaderNotes> ReaderNotesAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderNotes>(HttpMethod.Get, $"{Document(documentId)}/notes", null, ct);

    public Task<ReaderNotesChanged> AddPageNoteAsync(long documentId, PageNoteEdit note, CancellationToken ct = default) =>
        http.SendAsync<ReaderNotesChanged>(HttpMethod.Post, $"{Document(documentId)}/notes", note, ct);

    public Task<ReaderNotesChanged> UpdatePageNoteAsync(long documentId, long noteId, PageNoteEdit note, CancellationToken ct = default) =>
        http.SendAsync<ReaderNotesChanged>(HttpMethod.Put, $"{Document(documentId)}/notes/{noteId.ToString(CultureInfo.InvariantCulture)}", note, ct);

    public Task<ReaderNotesChanged> DeletePageNoteAsync(long documentId, long noteId, CancellationToken ct = default) =>
        http.SendAsync<ReaderNotesChanged>(HttpMethod.Delete, $"{Document(documentId)}/notes/{noteId.ToString(CultureInfo.InvariantCulture)}", null, ct);

    /// <summary>The Nornis worlds a book's pages can be sent to as an excerpt; none when Nornis isn't set up or connected.</summary>
    public async Task<NornisSend> NornisSendAsync(long documentId, CancellationToken ct = default) =>
        await http.FindAsync<NornisSend>($"{Document(documentId)}/nornis", System.Net.HttpStatusCode.NotFound, ct) ?? new NornisSend([]);

    /// <summary>A book a game master shared through Nornis, as a player opens it, at a page or where the ticket said.</summary>
    public Task<GuestBook> GuestReaderAsync(long documentId, int? page, CancellationToken ct = default) =>
        http.SendAsync<GuestBook>(HttpMethod.Get, $"{Table(documentId)}/reader" + (page is { } at ? $"?page={at.ToString(CultureInfo.InvariantCulture)}" : ""), null, ct);

    public Task<ReaderLink> GuestLinkAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderLink>(HttpMethod.Get, $"{Table(documentId)}/link", null, ct);

    public Task<ReaderFind> GuestFindAsync(long documentId, string text, int? from, int? to, CancellationToken ct = default) =>
        http.SendAsync<ReaderFind>(HttpMethod.Get, FindUrl(Table(documentId), text, from, to), null, ct);

    public Task<ReaderPrintedPages> GuestPrintedPagesAsync(long documentId, CancellationToken ct = default) =>
        http.SendAsync<ReaderPrintedPages>(HttpMethod.Get, $"{Table(documentId)}/printed-pages", null, ct);

    static string FindUrl(string document, string text, int? from, int? to)
    {
        var url = $"{document}/find?q={Uri.EscapeDataString(text)}";
        if (from is { } first) url += $"&from={first.ToString(CultureInfo.InvariantCulture)}";
        if (to is { } last) url += $"&to={last.ToString(CultureInfo.InvariantCulture)}";
        return url;
    }

    static string Table(long documentId) => $"api/table/{documentId.ToString(CultureInfo.InvariantCulture)}";

    static string Book(long entryId) => $"api/library/books/{entryId.ToString(CultureInfo.InvariantCulture)}";

    static string Document(long documentId) => $"api/library/documents/{documentId.ToString(CultureInfo.InvariantCulture)}";
}
