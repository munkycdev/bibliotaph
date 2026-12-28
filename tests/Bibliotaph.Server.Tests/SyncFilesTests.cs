using Bibliotaph.Core.Sync;
using Bibliotaph.Server.Libraries;
using Microsoft.Data.Sqlite;

namespace Bibliotaph.Server.Tests;

public sealed class SyncFilesTests : IDisposable
{
    readonly TempFolder _folder = new();

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    static readonly DateTime Nine = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);

    static SyncRecord Tagged(string tags, DateTime changed) =>
        new(new string('a', 64), new Dictionary<string, SyncField>(StringComparer.Ordinal) { ["tags"] = new(tags, changed) });

    static async Task<(SyncFileContent Read, byte[] Bytes)> FileAsync(DateTime written, string app, params SyncRecord[] records)
    {
        using var stream = new MemoryStream();
        await SyncFile.WriteAsync(stream, "DESKTOP-1", Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff"), app, written, records, Ct);
        var bytes = stream.ToArray();
        return (await SyncFile.ReadAsync(new MemoryStream(bytes), Ct), bytes);
    }

    async Task<SyncFiles> OpenAsync()
    {
        var files = new SyncFiles(Path.Combine(_folder.Path, "sync.db"));
        await files.InitializeAsync(Ct);
        return files;
    }

    [Fact]
    public async Task The_same_work_sent_again_keeps_the_version_it_had()
    {
        var files = await OpenAsync();
        var first = await FileAsync(Nine, "1.7.1", Tagged("[\"Spooky\"]", Nine));
        Assert.True(await files.WriteAsync("pc-1", first.Read, first.Bytes, Ct));

        // Sent later by a newer Bibliotaph, but saying the same.
        var again = await FileAsync(Nine.AddHours(8), "1.7.2", Tagged("[\"Spooky\"]", Nine));
        Assert.False(await files.WriteAsync("pc-1", again.Read, again.Bytes, Ct));
        Assert.Equal(1, Assert.Single(await files.ListAsync(Ct)).Version);
        Assert.Equal(first.Bytes, await files.ReadAsync("pc-1", Ct));

        var changed = await FileAsync(Nine.AddHours(9), "1.7.2", Tagged("[\"Spooky\",\"Undead\"]", Nine.AddHours(9)));
        Assert.True(await files.WriteAsync("pc-1", changed.Read, changed.Bytes, Ct));
        Assert.Equal(2, Assert.Single(await files.ListAsync(Ct)).Version);
        Assert.Equal(changed.Bytes, await files.ReadAsync("pc-1", Ct));
    }

    [Fact]
    public async Task A_file_kept_before_fingerprints_is_replaced_once()
    {
        var path = Path.Combine(_folder.Path, "sync.db");
        var file = await FileAsync(Nine, "1.7.1", Tagged("[\"Spooky\"]", Nine));
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await db.OpenAsync(Ct);
            await using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE files (device TEXT PRIMARY KEY, machine TEXT NOT NULL, version INTEGER NOT NULL, content BLOB NOT NULL);
                INSERT INTO files VALUES ('pc-1', 'DESKTOP-1', 7, $content);
                """;
            command.Parameters.AddWithValue("$content", file.Bytes);
            await command.ExecuteNonQueryAsync(Ct);
        }
        var files = await OpenAsync();

        Assert.True(await files.WriteAsync("pc-1", file.Read, file.Bytes, Ct));
        Assert.False(await files.WriteAsync("pc-1", file.Read, file.Bytes, Ct));
        Assert.Equal(8, Assert.Single(await files.ListAsync(Ct)).Version);
    }
}
