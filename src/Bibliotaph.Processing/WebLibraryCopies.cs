using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Bibliotaph.Catalog;
using Bibliotaph.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bibliotaph.Processing;

/// <summary>
/// A book being downloaded to read: how much of it has come, of how much (0 when the size isn't known), and from where,
/// in words such as "bibliotaph.munkyc.dev".
/// </summary>
public sealed record WebDownload(string ContentHash, long Received, long Total, string From = WebLibraryCopies.WebLibraryName)
{
    public int Percent => Total <= 0 ? 0 : (int)Math.Clamp(Received * 100 / Total, 0, 100);
}

/// <summary>A book wasn't downloaded because it would leave less free disk space than the reserve.</summary>
public sealed class NoRoomForCopyException() : IOException("There isn't enough free disk space to download this book.");

/// <summary>
/// How much of the web library is on this PC: the books downloaded, their size, how many the user keeps offline, and how
/// many are kept for being favorites or in binders (<see cref="OfflineKeeper"/>).
/// </summary>
public sealed record WebCopiesSummary(int Books, long Bytes, int KeptOffline, int KeptForPreparation = 0, long KeptForPreparationBytes = 0);

/// <summary>
/// A PC's copies of the books it reads from elsewhere: the web library's, downloaded through bibliotaph.munkyc.dev when one
/// is opened or its scanned pages are read, and those in <paramref name="storage"/> connected on this PC, downloaded from
/// the provider when one is opened to read or kept offline. They're kept in <see cref="AppPaths.WebCopies"/> under their
/// content hash, checked against it. Those the user keeps offline stay, and so do those <see cref="OfflineKeeper"/> holds
/// for being favorites or in binders; the rest go, least recently read first, once
/// they pass the room set for them (<see cref="DefaultRoomGb"/> to start), and all of them when this PC is disconnected
/// from the web library. <see cref="Progress"/> says how a download is going, for the reader to show.
/// <paramref name="gigabyte"/> is the size the room is counted in: a GB, or a few bytes in the tests.
/// </summary>
public sealed class WebLibraryCopies(AppPaths paths, IWebBooks web, WebShelfCache shelf, SettingsStore settings, IDiskSpace disk,
    IndexingOptions? options = null, ILogger<WebLibraryCopies>? log = null, long gigabyte = 1L << 30, IRemoteFiles? storage = null) : IKeptCopies
{
    public const string WebLibraryName = WebLibraryPaths.Site;

    public const string KeptKey = "web.kept-offline";
    public const string RoomKey = "web.copies-room-gb";

    /// <summary>The books held for being favorites or in binders, by content hash: <see cref="OfflineKeeper"/>'s, apart from the user's own.</summary>
    public const string PreparedKey = "web.kept-for-prep";
    public const int DefaultRoomGb = 5;

    /// <summary>The rooms offered in Settings > Devices, in GB.</summary>
    public static readonly IReadOnlyList<int> Rooms = [1, 2, 5, 10, 20, 50];

    readonly long _reserveBytes = (options ?? new IndexingOptions()).OnlineOnlyReserveBytes;
    readonly ILogger _log = log ?? NullLogger<WebLibraryCopies>.Instance;
    readonly Lock _lock = new();
    readonly Dictionary<string, int> _inUse = [with(StringComparer.OrdinalIgnoreCase)];
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The books kept offline, by content hash; replaced, never changed, so it's read without a lock.</summary>
    IReadOnlySet<string>? _kept;
    IReadOnlySet<string>? _prepared;

    public string Folder => paths.WebCopies;

    /// <summary>A download moved on. Raised on a background thread, at most once a percent.</summary>
    public event EventHandler<WebDownload>? Progress;

    public bool Holds(DocumentSource source, bool toRead) =>
        !source.InArchive && (WebLibraryPaths.IsWebPath(source.FullPath) || (IsInStorage(source) && (toRead || Has(source.ContentHash))));

    bool IsInStorage(DocumentSource source) => storage?.IsRemote(source.FullPath) == true;

    /// <summary>
    /// The book's copy here, downloaded first when there isn't one. Throws <see cref="IOException"/> when it can't be had
    /// now, as when bibliotaph.munkyc.dev can't be reached, and <see cref="FileNotFoundException"/> when the web library no
    /// longer has it.
    /// </summary>
    public async Task<LocalFile> OpenAsync(DocumentSource source, CancellationToken ct)
    {
        var name = NameOf(source);
        Hold(name);
        try
        {
            await FetchAsync(source, name, ct);
            await EvictAsync(ct);
            return new LocalFile(Path.Combine(Folder, name), () => Release(name));
        }
        catch
        {
            Release(name);
            throw;
        }
    }

    /// <summary>Whether the book with this content has a copy here.</summary>
    public bool Has(string contentHash) =>
        Directory.Exists(Folder) && Directory.EnumerateFiles(Folder, contentHash.ToLowerInvariant() + ".*").Any(f => !f.EndsWith(".tmp", StringComparison.Ordinal));

    public async Task<bool> IsKeptAsync(string contentHash, CancellationToken ct = default) => (await KeptAsync(ct)).Contains(contentHash);

    /// <summary>Whether <see cref="OfflineKeeper"/> holds the book, as a favorite or a binder's.</summary>
    public async Task<bool> IsPreparedAsync(string contentHash, CancellationToken ct = default) => (await PreparedAsync(ct)).Contains(contentHash);

    /// <summary>
    /// Downloads the book's copy if it isn't here, without keeping it: what holds it is <see cref="HoldForPreparationAsync"/>.
    /// Throws as <see cref="OpenAsync"/> does.
    /// </summary>
    public async Task FetchAsync(DocumentSource source, CancellationToken ct = default)
    {
        var name = NameOf(source);
        Hold(name);
        try
        {
            await FetchAsync(source, name, ct, touch: false);
        }
        finally
        {
            Release(name);
        }
    }

    /// <summary>
    /// The books held for being favorites or in binders, replacing those held before. One no longer held joins the
    /// other downloads, going when its room is needed, least recently read first, rather than at once, so a book
    /// favorited again soon isn't downloaded again.
    /// </summary>
    public async Task HoldForPreparationAsync(IReadOnlyCollection<string> contentHashes, CancellationToken ct = default)
    {
        var held = new HashSet<string>(contentHashes, StringComparer.OrdinalIgnoreCase);
        if (held.SetEquals(await PreparedAsync(ct))) return;
        Volatile.Write(ref _prepared, held);
        await settings.SetAsync(PreparedKey, JsonSerializer.Serialize(held.Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray()), ct);
        await EvictAsync(ct);
    }

    /// <summary>
    /// Keeps a book's copy for good, downloading it now if it isn't here, or lets it go with the others. A book that
    /// can't be downloaded isn't kept.
    /// </summary>
    public async Task KeepAsync(DocumentSource source, bool keep, CancellationToken ct = default)
    {
        var name = NameOf(source);
        Hold(name);
        try
        {
            if (keep) await FetchAsync(source, name, ct);
            var kept = new HashSet<string>(await KeptAsync(ct), StringComparer.OrdinalIgnoreCase);
            if (keep) kept.Add(source.ContentHash);
            else kept.Remove(source.ContentHash);
            await SaveKeptAsync(kept, ct);
        }
        finally
        {
            Release(name);
        }
        await EvictAsync(ct);
    }

    /// <summary>The room for copies not kept offline, in GB.</summary>
    public async Task<int> GetRoomGbAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(RoomKey, ct), NumberStyles.None, CultureInfo.InvariantCulture, out var gb) && gb > 0 ? gb : DefaultRoomGb;

    public async Task SetRoomGbAsync(int gb, CancellationToken ct = default)
    {
        await settings.SetAsync(RoomKey, gb.ToString(CultureInfo.InvariantCulture), ct);
        await EvictAsync(ct);
    }

    public async Task<WebCopiesSummary> SummarizeAsync(CancellationToken ct = default)
    {
        var kept = await KeptAsync(ct);
        var prepared = await PreparedAsync(ct);
        var files = Copies();
        var forPreparation = files.Where(f => prepared.Contains(HashOf(f.Name))).ToList();
        return new WebCopiesSummary(files.Count, files.Sum(f => f.Length), files.Count(f => kept.Contains(HashOf(f.Name))),
            forPreparation.Count, forPreparation.Sum(f => f.Length));
    }

    /// <summary>
    /// Deletes the copies not in use: all of them, or those not kept offline, by the user or for being favorites or in
    /// binders. Returns how many went. Those kept offline stay when this PC is disconnected, for when it connects again.
    /// </summary>
    public async Task<int> ClearAsync(bool keepKept, CancellationToken ct = default)
    {
        var kept = await AllKeptAsync(ct);
        var cleared = 0;
        foreach (var file in Copies())
        {
            lock (_lock)
                if (_inUse.ContainsKey(file.Name) || (keepKept && kept.Contains(HashOf(file.Name)))) continue;
            if (TryDelete(file.FullName)) cleared++;
        }
        if (!keepKept) await SaveKeptAsync([], ct);
        return cleared;
    }

    async Task FetchAsync(DocumentSource source, string name, CancellationToken ct, bool touch = true)
    {
        var target = Path.Combine(Folder, name);
        var gate = _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The modified time says when it was last read, for eviction.
            if (File.Exists(target))
            {
                if (touch) File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                return;
            }
            if (IsInStorage(source)) await DownloadAsync(source.ContentHash, target, 0, c => storage!.OpenAsync(source.FullPath, c), "your storage", ct);
            else await DownloadAsync(source.ContentHash, target, shelf.File(source.FullPath)?.SizeBytes ?? 0, c => web.OpenFileAsync(source.ContentHash, c), WebLibraryName, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task DownloadAsync(string hash, string target, long total, Func<CancellationToken, Task<Stream>> open, string from, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        if (disk.FreeBytes(Folder) is { } free && free - total < _reserveBytes)
            throw new NoRoomForCopyException();
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await open(ct))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                var buffer = new byte[1 << 16];
                long received = 0;
                var shown = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    var progress = new WebDownload(hash, received, total, from);
                    // With no size to go by, a step is a megabyte.
                    var step = total > 0 ? progress.Percent : (int)(received >> 20);
                    if (step == shown) continue;
                    shown = step;
                    Progress?.Invoke(this, progress);
                }
            }
            if (!ContentHash.FromBytes(sha.GetHashAndReset()).Hex.Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new SourceChangedException($"The file {from} gave isn't the book this is; it may have changed in your storage.");
            File.Move(temp, target, overwrite: true);
            _log.LogInformation("Downloaded a book from {From} to read, {Bytes} bytes", from, new FileInfo(target).Length);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Lets the least recently read copies go, past the room for them; those kept offline and in use stay.</summary>
    async Task EvictAsync(CancellationToken ct)
    {
        var room = await GetRoomGbAsync(ct) * gigabyte;
        var kept = await AllKeptAsync(ct);
        var loose = Copies().Where(f => !kept.Contains(HashOf(f.Name))).OrderBy(f => f.LastWriteTimeUtc).ToList();
        var total = loose.Sum(f => f.Length);
        foreach (var file in loose)
        {
            if (total <= room) return;
            lock (_lock)
                if (_inUse.ContainsKey(file.Name)) continue;
            if (TryDelete(file.FullName)) total -= file.Length;
        }
    }

    List<FileInfo> Copies() =>
        Directory.Exists(Folder) ? [.. new DirectoryInfo(Folder).EnumerateFiles().Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))] : [];

    static string NameOf(DocumentSource source) => source.ContentHash.ToLowerInvariant() + Path.GetExtension(source.FullPath).ToLowerInvariant();

    static string HashOf(string fileName) => Path.GetFileNameWithoutExtension(fileName);

    async Task<IReadOnlySet<string>> KeptAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _kept) is { } known) return known;
        HashSet<string> kept = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (await settings.GetAsync(KeptKey, ct) is { Length: > 0 } json && JsonSerializer.Deserialize<string[]>(json) is { } hashes) kept.UnionWith(hashes);
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "The list of web library books kept offline couldn't be read");
        }
        return Interlocked.CompareExchange(ref _kept, kept, null) ?? kept;
    }

    async Task<IReadOnlySet<string>> PreparedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _prepared) is { } known) return known;
        HashSet<string> prepared = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (await settings.GetAsync(PreparedKey, ct) is { Length: > 0 } json && JsonSerializer.Deserialize<string[]>(json) is { } hashes) prepared.UnionWith(hashes);
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "The list of favorites' and binders' books kept offline couldn't be read");
        }
        return Interlocked.CompareExchange(ref _prepared, prepared, null) ?? prepared;
    }

    async Task<IReadOnlySet<string>> AllKeptAsync(CancellationToken ct)
    {
        var kept = await KeptAsync(ct);
        var prepared = await PreparedAsync(ct);
        return prepared.Count == 0 ? kept : new HashSet<string>(kept.Concat(prepared), StringComparer.OrdinalIgnoreCase);
    }

    async Task SaveKeptAsync(HashSet<string> kept, CancellationToken ct)
    {
        Volatile.Write(ref _kept, kept);
        await settings.SetAsync(KeptKey, JsonSerializer.Serialize(kept.Order(StringComparer.Ordinal).ToArray()), ct);
    }

    void Hold(string name)
    {
        lock (_lock) _inUse[name] = _inUse.GetValueOrDefault(name) + 1;
    }

    void Release(string name)
    {
        lock (_lock)
        {
            if (_inUse.GetValueOrDefault(name) <= 1) _inUse.Remove(name);
            else _inUse[name]--;
        }
    }

    bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "A web library copy couldn't be deleted yet");
            return false;
        }
    }
}
