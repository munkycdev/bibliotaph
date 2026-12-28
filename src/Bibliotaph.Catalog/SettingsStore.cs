using Microsoft.EntityFrameworkCore;

namespace Bibliotaph.Catalog;

public static class SettingKeys
{
    /// <summary>A <see cref="Core.ThemePreference"/> name.</summary>
    public const string Appearance = "appearance";

    /// <summary>Where the last pop-out reader window was: a <c>WindowPlacement</c> in pixels.</summary>
    public const string ReaderWindow = "reader-window";

    /// <summary>How long the player takes to fade from one sound to the next on this PC, in seconds; 0 cuts.</summary>
    public const string CrossFade = "player.cross-fade";

    /// <summary>
    /// The web server's keys for model services, sealed with the server's own keys, which nothing but that server can
    /// open.
    /// </summary>
    public const string ServerAiKeys = "server.ai-keys";

    /// <summary>The ID of the web library's top-level collection that holds the Nornis worlds' collections.</summary>
    public const string NornisCollection = "server.nornis-collection";

    /// <summary>The indexing lanes paused in Settings › Processing on the web, by name, separated by commas.</summary>
    public const string ServerPausedLanes = "server.paused-lanes";

    /// <summary>
    /// The PDF passwords a reader on the web chose to remember, by content hash, sealed with the server's own keys as
    /// its AI keys are.
    /// </summary>
    public const string ServerPdfPasswords = "server.pdf-passwords";

    /// <summary>
    /// The storage accounts this PC connected, as JSON. Their sign-ins are in Credential Manager, which a backup restored
    /// on another PC couldn't open, so the list stays with the PC.
    /// </summary>
    public const string StorageConnections = "storage.connections";

    /// <summary>
    /// The cloud files this device set to always keep on it for favorites and binders, as paths: only these are given
    /// back, so the list stays with the device rather than letting another give back files its user chose to keep.
    /// </summary>
    public const string OfflinePinned = "offline.pinned";

    /// <summary>Settings left out of backups and the JSON export, as they're only any use where they were made.</summary>
    public static IReadOnlySet<string> Private { get; } =
        new HashSet<string>(StringComparer.Ordinal) { ServerAiKeys, ServerPausedLanes, ServerPdfPasswords, StorageConnections, OfflinePinned };

    /// <summary>
    /// Settings about the library and how it shows, the same on the web and every PC: library sync carries them. The
    /// rest belong to the device they were set on.
    /// </summary>
    public static IReadOnlySet<string> Library { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Appearance, ReviewAll, StartPage, LibrarySort, LibrarySearchSort, LibraryPackView, SiteIcons, OnlineReader, OnlineReadingMode,
    };

    /// <summary>"True" when every suggestion goes to Needs review, not only conflicts and missing titles.</summary>
    public const string ReviewAll = "review.all";

    /// <summary>"True" when backups take the search index (index.db) too.</summary>
    public const string BackupIncludeIndex = "backup.include-index";

    /// <summary>"True" when books are looked up online by the ISBNs they print. Off until the user turns it on.</summary>

    /// <summary>Where the web library looked books up when this PC last asked it ("Open Library or Google Books").</summary>
    public const string LookUpWebCatalogues = "lookup.web-catalogues";

    /// <summary>The web library's address, when it isn't bibliotaph.munkyc.dev: only a developer sets it.</summary>
    public const string WebAddress = "web.address";

    /// <summary>The model server's address, as "http://localhost:11434". No AI runs until there is one.</summary>
    public const string AiEndpoint = "ai.endpoint";

    /// <summary>"ollama" or "openai-compatible": what the endpoint turned out to be, recorded with each run.</summary>
    public const string AiProvider = "ai.provider";

    /// <summary>The model the classifier asks, by the name the server lists it under.</summary>
    public const string AiModel = "ai.model";

    /// <summary>"True" while classification runs; "False" keeps the setup but stops sending books.</summary>
    public const string AiEnabled = "ai.enabled";

    /// <summary>"True" when the user agreed to send excerpts to an endpoint that isn't on this computer or network.</summary>
    public const string AiRemoteAllowed = "ai.remote";

    /// <summary>Library folders whose books are never sent to AI, as a JSON array of source root ids.</summary>
    public const string AiSkippedRoots = "ai.skip-roots";

    /// <summary>"True" when Bibliotaph runs the AI itself instead of asking a model server.</summary>
    public const string AiBuiltIn = "ai.built-in";

    /// <summary>The built-in AI's model, by its id in the list of models offered: "qwen3-8b".</summary>
    public const string AiBuiltInModel = "ai.built-in.model";

    /// <summary>
    /// The model server's embedding model, which Ask this book finds pages by meaning with: "nomic-embed-text". Empty
    /// for none, and Ask finds pages by their words.
    /// </summary>
    public const string AiEmbeddingModel = "ai.embedding.model";

    /// <summary>The built-in AI's embedding model, by its id: "nomic-embed-text-v1.5". Set when it is downloaded.</summary>
    public const string AiBuiltInEmbeddingModel = "ai.built-in.embedding";

    /// <summary>
    /// "False" stops the library's pages being read for meaning in the background, for questions to the whole library;
    /// otherwise, with an embedding model set, they are.
    /// </summary>
    public const string AiLibraryVectors = "ai.embedding.library";

    /// <summary>"True" once the first-run AI step has been answered, either way.</summary>
    public const string AiAsked = "ai.asked";

    /// <summary>How many books owned online had no cover when the user said Not now to getting them back: only more asks again.</summary>
    public const string MissingCoversDismissed = "online.missing-covers-dismissed";

    /// <summary>
    /// How far the first-run tour has gone: absent before it, "folders" once its first chapter has been seen, "books"
    /// once the whole tour has been seen or skipped.
    /// </summary>
    public const string TourStage = "tour.stage";

    /// <summary>
    /// "False" stops the AI reading whole books chapter by chapter once their cataloging is done; otherwise it reads
    /// them, slowly and only while nothing else wants the AI.
    /// </summary>
    public const string AiScanWholeBooks = "ai.scan-whole-books";

    /// <summary>
    /// "False" keeps files that indexing downloaded on this device; otherwise they go back to online-only.
    /// </summary>
    public const string ReturnOnlineOnly = "online-only.return";

    /// <summary>
    /// "False" shows a plain mark instead of a site's own icon on books owned online, and fetches none; otherwise icons
    /// show.
    /// </summary>
    public const string SiteIcons = "library.site-icons";

    /// <summary>Where a book owned online opens: "app" (the online reader, the default) or "browser".</summary>
    public const string OnlineReader = "library.online-reader";

    /// <summary>
    /// "False" shows a service's pages in the online reader as the service draws them; otherwise Reading mode is on.
    /// </summary>
    public const string OnlineReadingMode = "library.online-reading-mode";

    /// <summary>
    /// The folder a store's download goes to from Bibliotaph's browser: a library folder or one inside it; empty or
    /// absent leaves downloads to the browser's own Downloads folder.
    /// </summary>
    public const string DownloadsFolder = "library.downloads-folder";

    /// <summary>"Library" to start on the Library; otherwise the app starts on Home.</summary>
    public const string StartPage = "start-page";

    /// <summary>The Library's order while browsing: a <c>LibrarySort</c> name. Absent for Recently added.</summary>
    public const string LibrarySort = "library.sort";

    /// <summary>The Library's order while searching: a <c>LibrarySort</c> name. Absent for Best match.</summary>
    public const string LibrarySearchSort = "library.search-sort";

    /// <summary>"files" while the Library shows each file in a pack on a card of its own; "packs", or absent, for a card per pack.</summary>
    public const string LibraryPackView = "library.pack-view";

    /// <summary>"1" while the sidebar is folded to its icons; otherwise it shows in full.</summary>
    public const string SidebarCollapsed = "sidebar-collapsed";

    /// <summary>The sections of a book's details folded on this device, as <c>DetailSections.Write</c> gives them.</summary>
    public const string DetailsFolded = "details.folded";

    /// <summary>How wide a book's details are on this device, in device-independent pixels, as the drag of their edge left them.</summary>
    public const string DetailsWidth = "details.width";

    /// <summary>This device's id in its sync file, so its own file is told from another device's of the same name.</summary>
    public const string SyncMachineId = "sync.machine-id";

    /// <summary>Which PC's work was last merged, and when, as JSON, for Settings to show after a restart.</summary>
    public const string SyncLastMerge = "sync.last-merge";
}

/// <summary>Key-value settings in catalog.db, so they travel with backups.</summary>
public sealed class SettingsStore(IDbContextFactory<CatalogDbContext> contexts)
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Settings.Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// One statement, so two writers of a new key at once can't both try to add it. Only a setting library sync carries
    /// (<see cref="SettingKeys.Library"/>) calls for this device's sync file to be written.
    /// </summary>
    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        using var quiet = SettingKeys.Library.Contains(key) ? null : CatalogWrites.Quiet();
        await using var db = await contexts.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO setting (key, value) VALUES ({key}, {value}) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ct);
    }
}
