using System.Globalization;

namespace Bibliotaph.Core.Sync;

/// <summary>
/// How the library sync file names user work. A book with files is named by a content hash, so two PCs that indexed the
/// same file agree on it without ever having talked; everything the user made gets a sync id (a GUID made once, on the
/// PC that made it) and is named by that. Pins are named by what they point at.
/// </summary>
public static class SyncKeys
{
    /// <summary>A book with files: the lowest content hash among its copies.</summary>
    public const string Book = "h:";

    /// <summary>A book owned elsewhere, with no file: its entry's sync id.</summary>
    public const string Elsewhere = "e:";

    /// <summary>A pack of images: the lowest content hash among its images.</summary>
    public const string Pack = "p:";

    /// <summary>An adventure inside a file: its entry's sync id, so changing its pages doesn't change its name.</summary>
    public const string Adventure = "a:";

    public const string Collection = "c:";
    public const string SavedSearch = "s:";
    public const string Binder = "b:";
    public const string Section = "bs:";
    public const string Item = "bi:";
    public const string PageNote = "n:";

    /// <summary>A vocabulary term, by vocabulary and key: "t:system:dnd-5e". Keys never change, so they name terms everywhere.</summary>
    public const string Term = "t:";

    /// <summary>Two terms the user said aren't the same thing, by vocabulary and keys, lower first: "ka:setting:eberron:khorvaire".</summary>
    public const string KeptApart = "ka:";

    /// <summary>One of the user's own tags, by its name in comparison form: "ut:undead".</summary>
    public const string UserTag = "ut:";

    /// <summary>The user's answer to a file's adventure proposal, by the file's content hash: "pp:ab12…".</summary>
    public const string PartProposal = "pp:";

    /// <summary>"Separate book" for a file that seemed to be a book owned elsewhere: "es:" + the book's sync id + ":" + the file's hash.</summary>
    public const string SeparateFromElsewhere = "es:";

    /// <summary>
    /// Two files on one card, or a file and the book owned elsewhere it joined: "sb:" + the card's lowest hash (or the
    /// book's sync id) + ":" + the other file's hash. The other devices join their cards for them too.
    /// </summary>
    public const string SameBook = "sb:";

    /// <summary>"Not the same book" for two files, by their content hashes, lower first.</summary>
    public const string NotSameBook = "nsb:";

    /// <summary>
    /// The user's answer about a catalogue's record for a file's ISBN: "lr:" + content hash + ":" + catalogue + ":" +
    /// the record's key there, as "lr:ab12…:RPGGeek:4021".
    /// </summary>
    public const string LookupRecord = "lr:";

    /// <summary>The page a file's cover shows, when the user chose one, by the file's content hash: "cp:ab12…".</summary>
    public const string CoverPage = "cp:";

    /// <summary>A file whose text the user had Bibliotaph forget, by its content hash: "ft:ab12…". Gone again, it was read again.</summary>
    public const string Forgotten = "ft:";

    /// <summary>Where a book was last read, by the content hash of the file read: "rd:ab12…". An adventure's is a field of the adventure.</summary>
    public const string Reading = "rd:";

    /// <summary>A question asked of a book, with its answer, by when it was asked: "q:" + the time's ticks.</summary>
    public const string Asked = "q:";

    /// <summary>
    /// A folder rule the user answered, by a hash of its library folder, folder, field and value (all also fields of the
    /// record): "fr:9c1e…". A library folder is named as <see cref="SyncFields.Root"/> says.
    /// </summary>
    public const string FolderRule = "fr:";

    /// <summary>A folder's answer about making a collection from it, by a hash of its library folder and folder: "cf:9c1e…".</summary>
    public const string FolderCollection = "cf:";

    /// <summary>A setting that is about the library rather than the device, by its key: "set:review.all".</summary>
    public const string Setting = "set:";

    /// <summary>A pin, by what it points at: "pin:fav", "pin:c:…", "pin:b:…", "pin:s:…". A book's pin is a field of the book.</summary>
    public const string Pin = "pin:";

    public const string FavoritesPin = Pin + "fav";

    public static string ForBook(string contentHash) => Book + contentHash;

    /// <summary>A key for something named by several texts, none of which may hold any separator: a short hash of them all.</summary>
    public static string ForHashed(string prefix, params string[] parts) =>
        prefix + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];

    public static string ForAsked(DateTime askedUtc) => Asked + askedUtc.Ticks.ToString(CultureInfo.InvariantCulture);

    /// <summary>When the question in a key made by <see cref="ForAsked"/> was asked, or null.</summary>
    public static DateTime? AskedOf(string key) =>
        key.StartsWith(Asked, StringComparison.Ordinal) && long.TryParse(key.AsSpan(Asked.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;

    public static string ForPack(string contentHash) => Pack + contentHash;

    public static string For(string prefix, Guid syncId) => prefix + syncId.ToString("D", CultureInfo.InvariantCulture);

    public static string ForTerm(string vocabulary, string key) => Term + vocabulary + ":" + key;

    public static string ForKeptApart(string vocabulary, string firstKey, string secondKey) =>
        string.CompareOrdinal(firstKey, secondKey) <= 0 ? KeptApart + vocabulary + ":" + firstKey + ":" + secondKey : KeptApart + vocabulary + ":" + secondKey + ":" + firstKey;

    /// <summary>The vocabulary and keys in a key made by <see cref="ForKeptApart"/>, or null.</summary>
    public static (string Vocabulary, string First, string Second)? KeptApartOf(string key) =>
        key.StartsWith(KeptApart, StringComparison.Ordinal) && key[KeptApart.Length..].Split(':', 3) is [{ Length: > 0 } vocabulary, { Length: > 0 } first, { Length: > 0 } second]
            ? (vocabulary, first, second) : null;

    public static string ForUserTag(string normalizedName) => UserTag + normalizedName;

    public static string ForSeparateFromElsewhere(Guid elsewhere, string contentHash) => For(SeparateFromElsewhere, elsewhere) + ":" + contentHash;

    /// <summary>The book owned elsewhere and the file's hash in a key made by <see cref="ForSeparateFromElsewhere"/>, or null.</summary>
    public static (Guid Elsewhere, string Hash)? SeparateFromElsewhereOf(string key) =>
        key.StartsWith(SeparateFromElsewhere, StringComparison.Ordinal) && key[SeparateFromElsewhere.Length..].Split(':', 2) is [var id, { Length: > 0 } hash]
            && Guid.TryParseExact(id, "D", out var guid) ? (guid, hash) : null;

    public static string ForSameBook(string first, string second) => SameBook + first + ":" + second;

    /// <summary>The two names in a key made by <see cref="ForSameBook"/>: content hashes, or a book owned elsewhere's sync id first.</summary>
    public static (string First, string Second)? SameBookOf(string key) =>
        key.StartsWith(SameBook, StringComparison.Ordinal) && key[SameBook.Length..].Split(':') is [{ Length: > 0 } first, { Length: > 0 } second] ? (first, second) : null;

    public static string ForNotSameBook(string firstHash, string secondHash) =>
        string.CompareOrdinal(firstHash, secondHash) <= 0 ? NotSameBook + firstHash + ":" + secondHash : NotSameBook + secondHash + ":" + firstHash;

    public static string ForLookupRecord(string contentHash, string source, string recordKey) => LookupRecord + contentHash + ":" + source + ":" + recordKey;

    /// <summary>The content hash, catalogue and record key in a key made by <see cref="ForLookupRecord"/>, or null.</summary>
    public static (string Hash, string Source, string RecordKey)? LookupRecordOf(string key) =>
        key.StartsWith(LookupRecord, StringComparison.Ordinal) && key[LookupRecord.Length..].Split(':', 3) is [{ Length: > 0 } hash, { Length: > 0 } source, { Length: > 0 } recordKey]
            ? (hash, source, recordKey) : null;

    /// <summary>A book, a book owned elsewhere, a pack or an adventure: a card, whose fields are its metadata and the user's marks.</summary>
    public static bool IsCard(string key) => key.StartsWith(Book, StringComparison.Ordinal) || key.StartsWith(Elsewhere, StringComparison.Ordinal)
        || key.StartsWith(Pack, StringComparison.Ordinal) || key.StartsWith(Adventure, StringComparison.Ordinal);

    /// <summary>
    /// Whether the record exists only while the user keeps it, so its going away on one PC is a deletion to send to the
    /// others. A book with files exists while its files do, which is no user decision, and a term is never deleted:
    /// those are never deleted through sync, only their fields cleared.
    /// </summary>
    public static bool CanBeDeleted(string key) =>
        !key.StartsWith(Book, StringComparison.Ordinal) && !key.StartsWith(Pack, StringComparison.Ordinal) && !key.StartsWith(Term, StringComparison.Ordinal);

    /// <summary>The sync id in a key made by <see cref="For"/>, or null when it holds none.</summary>
    public static Guid? IdOf(string key, string prefix) =>
        key.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(key.AsSpan(prefix.Length), "D", out var id) ? id : null;

    /// <summary>The content hash in a book or pack key, or null.</summary>
    public static string? HashOf(string key) =>
        key.StartsWith(Book, StringComparison.Ordinal) ? key[Book.Length..] : key.StartsWith(Pack, StringComparison.Ordinal) ? key[Pack.Length..] : null;
}

/// <summary>The names of the fields a sync record carries.</summary>
public static class SyncFields
{
    /// <summary>A card's metadata field, by its key: "m.title". The value says what the user decided: values kept and values rejected.</summary>
    public const string MetadataPrefix = "m.";

    public const string Favorite = "fav";
    public const string Note = "note";

    /// <summary>A card's place among the pins, when it is pinned.</summary>
    public const string PinPosition = "pin";

    /// <summary>A card's membership of a collection, by the collection's sync id: "in.3f2…". One field each, so adding a book to two collections on two PCs keeps both.</summary>
    public const string InCollectionPrefix = "in.";

    /// <summary>
    /// A file's pack: the sync id of the pack it is in, or "" for an image the user kept on a card of its own. Absent
    /// says nothing; cleared after it was set, the file was taken out of its pack.
    /// </summary>
    public const string InPack = "pack";

    /// <summary>A pack's chosen cover: the key of the file whose cover it shows.</summary>
    public const string Cover = "cover";

    /// <summary>An existing book owned elsewhere: always true, so the record has a field to outlive a tombstone with.</summary>
    public const string Exists = "x";

    public const string Name = "name";
    public const string Description = "description";
    public const string Parent = "parent";

    /// <summary>
    /// A collection's Nornis world, by its ID, and whether the world is gone. Only the web library hears from Nornis, so
    /// it's the only one that changes them; the others show them.
    /// </summary>
    public const string NornisWorld = "nornisWorld";

    public const string NornisGone = "nornisGone";
    public const string Definition = "definition";
    public const string Title = "title";
    public const string Date = "date";
    public const string Notes = "notes";
    public const string AtHand = "atHand";
    public const string System = "system";
    public const string Binder = "binder";
    public const string Section = "section";
    public const string Position = "position";

    /// <summary>How a binder's audio item plays ("Music", "Ambience", "OneShot") and how loud, from 0 to 100, when the user chose.</summary>
    public const string PlayAs = "playAs";
    public const string Volume = "volume";
    public const string Card = "book";
    public const string Pages = "pages";

    /// <summary>A binder item that is a page of a book owned online: the page's address.</summary>
    public const string Link = "link";

    public const string Label = "label";
    public const string Text = "text";
    public const string ShortLabel = "short";
    public const string Aliases = "aliases";

    /// <summary>A term the user turned down in Needs review: always true. The other PCs turn it down too, unless they use it.</summary>
    public const string Rejected = "rejected";

    /// <summary>A tag's words, as a list.</summary>
    public const string Words = "words";

    /// <summary>A term combined into another of its vocabulary: that term's key. The other PCs combine theirs the same way.</summary>
    public const string MergedInto = "merged";

    /// <summary>An adventure proposal's answer ("Accepted" or "NotSplit"), or an answer Ask gave, as shown.</summary>
    public const string Answer = "answer";

    /// <summary>A catalogue's record for a file: true when the user said it is the book's, false when they said it isn't.</summary>
    public const string SameBook = "same";

    /// <summary>A zero-based PDF page: the one a cover shows, or the one the reader was left at.</summary>
    public const string Page = "page";

    /// <summary>When a book was last opened.</summary>
    public const string Opened = "opened";

    /// <summary>An adventure's reading place: its page and when it was opened.</summary>
    public const string Read = "read";

    /// <summary>The cover the user chose for a book owned elsewhere, as base64 JPEG at cover size.</summary>
    public const string Picture = "picture";

    /// <summary>The cover a book owned elsewhere was imported with from its online library, as base64 JPEG at cover size.</summary>
    public const string ImportedPicture = "imported-picture";

    /// <summary>The address of the cover a book owned elsewhere was imported with, on its online library's image server.</summary>
    public const string CoverUrl = "cover-url";

    /// <summary>"Catalogued wrong…" left unanswered, so Needs review offers the editor again: always true.</summary>
    public const string Wrong = "wrong";

    /// <summary>Never adding a card to a collection Needs review suggested, by the collection's sync id: "never.3f2…".</summary>
    public const string DeclinedPrefix = "never.";

    /// <summary>
    /// The book a companion goes with, as the user linked it: the book's own key ("h:…", "e:…" or "a:…"). Absent when
    /// the user linked it to none; a link the rules suggested isn't sent, since each device finds it for itself.
    /// </summary>
    public const string Source = "source";

    /// <summary>A book the user said a companion doesn't go with, by the book's key: "notsource.h:…".</summary>
    public const string NotSourcePrefix = "notsource.";

    public const string Question = "question";

    /// <summary>A follow-up question as the model rewrote it to stand on its own.</summary>
    public const string Rewritten = "rewritten";

    /// <summary>An answer's checked pieces, as Ask keeps them.</summary>
    public const string Parts = "parts";

    /// <summary>The PDF pages an answer cites.</summary>
    public const string Cited = "cited";

    public const string Model = "model";

    /// <summary>The model said the pages it read don't answer the question.</summary>
    public const string NotAnswered = "notAnswered";

    /// <summary>
    /// A library folder: "web:" + the web library's id for one of its folders, the same on the web and every PC
    /// connected to it, or "dir:" + a folder's path on a PC, which matches only a PC with the same folder.
    /// </summary>
    public const string Root = "root";

    /// <summary>A folder under a library folder, with "/" between its names; "" for the library folder itself.</summary>
    public const string Folder = "folder";

    /// <summary>A metadata field, by its key.</summary>
    public const string Field = "field";

    public const string Value = "value";

    /// <summary>A folder rule's or a folder collection's answer, by its state's name.</summary>
    public const string State = "state";

    /// <summary>How many books from a folder the user had set a rule's value on.</summary>
    public const string Books = "books";

    /// <summary>The collection made from a folder, by its sync id.</summary>
    public const string Collection = "collection";
}
