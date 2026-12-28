using System.Security.Claims;
using System.Text.Encodings.Web;
using Bibliotaph.Catalog;
using Bibliotaph.Core.Metadata;
using Bibliotaph.Server.Accounts;
using Bibliotaph.Server.Ai;
using Bibliotaph.Pdf.Host.Tests;
using Bibliotaph.Processing;
using Bibliotaph.Server.Auth;
using Bibliotaph.Server.Libraries;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bibliotaph.Server.Tests;

/// <summary>
/// The server through its API, each test with its own server and data folder. The tests are split into classes by
/// area so that xUnit runs the classes side by side; one class ran them one after another.
/// </summary>
public abstract partial class ApiTests : IDisposable
{
    readonly TempFolder _folder = new();
    readonly FakeGraph _graph = new();
    readonly FakeDropbox _dropbox = new();
    readonly FakeModelService _models = new();
    readonly ScriptedCatalogue _catalogue = new();
    readonly SyntheticPdfs _pdfs;
    readonly WebApplicationFactory<Program> _factory;

    protected ApiTests(SyntheticPdfs pdfs)
    {
        _pdfs = pdfs;
        TemplateDatabases.PlaceAccounts(_folder.Path);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.UseSetting("Server:DataRoot", _folder.Path);
            host.ConfigureServices(services => services.AddSingleton<IDatabaseRestore>(new TemplateDatabases.Restore()));
            host.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(new FakeHttp(new FakeHosts(_graph, _dropbox))));
            host.ConfigureServices(services => services.AddSingleton(new ModelClientFactory(_models.ClientFor, TimeSpan.FromMilliseconds(50))));
            host.ConfigureServices(services => services.AddSingleton<IBookCatalogue>(_catalogue));
            host.ConfigureServices(services => services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, TestSession>(AuthSetup.SessionScheme + "-test", _ => { }));
            host.ConfigureServices(services => services.PostConfigure<AuthenticationOptions>(o =>
            {
                o.DefaultScheme = AuthSetup.SessionScheme + "-test";
                o.DefaultAuthenticateScheme = AuthSetup.SessionScheme + "-test";
                o.DefaultChallengeScheme = AuthSetup.SessionScheme + "-test";
            }));
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    HttpClient Client(User? user = null)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (user is not null) client.DefaultRequestHeaders.Add(TestSession.Header, $"{user.Id};{user.Name};{user.IsAdmin}");
        return client;
    }

    async Task<User> AddUserAsync(bool admin)
    {
        var accounts = _factory.Services.GetRequiredService<AccountService>();
        var (code, _) = await accounts.CreateInviteAsync(null, null, admin);
        var outcome = await accounts.SignInAsync(new ExternalIdentity("google", Guid.NewGuid().ToString(), "Dana", null), code, null);
        return outcome.User!;
    }

    static async Task WaitForFilesAsync(UserLibraries libraries, string userId, int files, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using (var lease = await libraries.OpenAsync(userId, timeout.Token))
                if ((await lease.Library.Get<LibraryStore>().GetCountsAsync(timeout.Token)).Files >= files) return;
            await Task.Delay(50, timeout.Token);
        }
    }

    async Task<long> FirstDocumentAsync(string userId, CancellationToken ct)
    {
        var libraries = _factory.Services.GetRequiredService<UserLibraries>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using (var lease = await libraries.OpenAsync(userId, timeout.Token))
                if (await lease.Library.Get<LibraryStore>().GetRelativePathsAsync(timeout.Token) is [var first, ..])
                    return first.DocumentId;
            await Task.Delay(50, timeout.Token);
        }
    }

    /// <summary>Seconds of 8 kHz mono 16-bit silence, with no tags.</summary>
    static byte[] Wav(int seconds)
    {
        const int rate = 8000;
        var data = rate * 2 * seconds;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + data);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data);
        writer.Write(new byte[data]);
        return stream.ToArray();
    }

    static byte[] Png(SkiaSharp.SKColor? color = null)
    {
        using var bitmap = new SkiaSharp.SKBitmap(600, 400);
        bitmap.Erase(color ?? SkiaSharp.SKColors.SeaGreen);
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The network between a PC and the server, which can be pulled out.</summary>
    sealed class Unplugged(HttpMessageHandler server) : DelegatingHandler(server)
    {
        public bool Down { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Down ? throw new HttpRequestException("No route to host.") : base.SendAsync(request, cancellationToken);
    }

    /// <summary>The server's catalogues, answering as told: no test asks a real one.</summary>
    sealed class ScriptedCatalogue : IBookCatalogue
    {
        public string Name { get; set; } = "Open Library or Google Books";

        public BookRecord? Record { get; set; }

        /// <summary>Whether a book printing no ISBN or code is asked about by its title.</summary>
        public bool FindsByTitleAlone { get; set; }

        /// <summary>The records it gives by their own ids.</summary>
        public Dictionary<(string Source, string Key), BookRecord> Items { get; } = [];

        public bool Busy { get; set; }

        public List<string> Asked { get; } = [];

        public List<string> Codes { get; } = [];

        public List<string> Lines { get; } = [];

        public Task<BookRecord?> FindAsync(IReadOnlyList<string> isbns, CancellationToken ct = default)
        {
            if (Busy) throw new CatalogueUnavailableException("Google Books is busy.");
            Asked.AddRange(isbns);
            return Task.FromResult(Record);
        }

        public async Task<CatalogueAnswer> AskAsync(IReadOnlyList<string> isbns, IReadOnlyList<string> titles, IReadOnlyList<string> codes,
            IReadOnlyList<string>? lines = null, IReadOnlyList<string>? families = null, CancellationToken ct = default)
        {
            Codes.AddRange(codes);
            Lines.AddRange(lines ?? []);
            Titles.AddRange(titles);
            Families.AddRange(families ?? []);
            return new(await FindAsync(isbns, ct) is { } record ? [record] : [], Name, Candidates);
        }

        /// <summary>What its searches found by name, for a book it has no record for.</summary>
        public List<CatalogueItem> Candidates { get; set; } = [];

        public List<string> Titles { get; } = [];

        public List<string> Families { get; } = [];

        public Task<BookRecord?> ReadAsync(string source, string key, CancellationToken ct = default)
        {
            if (Busy) throw new CatalogueUnavailableException("RPGGeek is busy. Books will be looked up when it answers again.");
            return Task.FromResult(Items.GetValueOrDefault((source, key)));
        }
    }

    /// <summary>A PC connected to the user's web library, with its key.</summary>
    async Task<(WebLibrary Pc, string Key)> ConnectPcAsync(HttpClient web, CancellationToken ct)
    {
        var path = Path.Combine(_folder.Path, $"pc-{Guid.NewGuid():N}.db");
        var catalog = new CatalogDatabase(path, Path.Combine(_folder.Path, "pc-backups"));
        await using (var db = catalog.CreateContext()) await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.MigrateAsync(db.Database, ct);
        var settings = new SettingsStore(new CatalogFile(path));
        await settings.SetAsync(SettingKeys.WebAddress, "http://localhost", ct);
        var key = new MemoryWebLibraryKey();
        var pc = new WebLibrary(new HttpClient(_factory.Server.CreateHandler()), key, settings, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebLibrary>.Instance);
        var started = (await pc.StartAsync("DESKTOP-1", ct))!;
        var waiting = pc.WaitAsync(started, ct);
        (await web.PostAsync($"/api/devices/connect/{started.Code}", null, ct)).EnsureSuccessStatusCode();
        Assert.Equal(WebConnectOutcome.Connected, await waiting);
        return (pc, key.Find()!);
    }

    /// <summary>
    /// Waits for <paramref name="done"/> to give a result, asking it each time every open library's indexing has gone
    /// idle. Asking only then keeps the test's own requests from holding the background work back (it steps aside for
    /// requests), and a result indexing makes is there the first time. What indexing doesn't make, such as a connected
    /// PC's sync, is asked for again after a moment.
    /// </summary>
    async Task<T> WaitAsync<T>(Func<Task<T?>> done, CancellationToken ct) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            await IdleAsync(timeout.Token);
            if (await done() is { } result) return result;
            await Task.Delay(50, timeout.Token);
        }
    }

    /// <summary>Waits until the indexing of every library open now has nothing in hand.</summary>
    async Task IdleAsync(CancellationToken ct)
    {
        var libraries = _factory.Services.GetRequiredService<UserLibraries>();
        foreach (var userId in libraries.OpenUsers)
        {
            await using var lease = await libraries.LeaseIfOpenAsync(userId);
            if (lease is not null) await lease.Library.Indexing.WhenIdleAsync(ct);
        }
    }

    sealed class TestSession(IOptionsMonitor<AuthenticationSchemeOptions> options, Microsoft.Extensions.Logging.ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(Header, out var value)) return Task.FromResult(AuthenticateResult.NoResult());
            var parts = value.ToString().Split(';');
            var user = new User { Id = parts[0], Name = parts[1], IsAdmin = bool.Parse(parts[2]) };
            var principal = AuthSetup.SessionPrincipal(user);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(principal.Identities), Scheme.Name)));
        }
    }
}
