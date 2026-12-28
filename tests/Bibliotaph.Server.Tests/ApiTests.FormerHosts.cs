using System.Net;
using Bibliotaph.Pdf.Host.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Bibliotaph.Server.Tests;

public abstract partial class ApiTests
{
    public sealed class FormerHostTests(SyntheticPdfs pdfs) : ApiTests(pdfs)
    {
        [Theory]
        [InlineData(false, HttpStatusCode.Redirect)]
        [InlineData(true, HttpStatusCode.MovedPermanently)]
        public async Task Pages_opened_at_a_former_host_move_and_everything_else_answers_there(bool permanently, HttpStatusCode moved)
        {
            var ct = TestContext.Current.CancellationToken;
            using var factory = _factory.WithWebHostBuilder(host =>
            {
                host.UseSetting("Auth:auth0:Domain", "tenant.example.auth0.com");
                host.UseSetting("Auth:auth0:ClientId", "abc");
                host.UseSetting("Auth:auth0:ClientSecret", "secret");
                host.UseSetting("Nornis:Origin", "https://nornis.example");
                host.UseSetting("Nornis:ApiBase", "https://api.nornis.example");
                host.UseSetting("Nornis:Audience", "https://old.example/api");
                host.UseSetting("Server:PublicOrigin", "https://new.example");
                host.UseSetting("Server:FormerHosts:0", "old.example");
                host.UseSetting("Server:FormerHosts:1", "www.old.example");
                host.UseSetting("Server:MovedPermanently", permanently.ToString());
            });
            using var old = At(factory, "old.example");
            using var www = At(factory, "www.old.example");
            using var now = At(factory, "new.example");
            using var direct = At(factory, "app.azure.example");

            foreach (var page in new[]
            {
                "/", "/guide/web", "/privacy.html", "/home", "/join?invite=a%2Bb", "/library?q=caf%C3%A9%20maps", "/online/receive", "/connect?code=ABCD",
                "/connect/nornis?return=https%3A%2F%2Fnornis.example%2F", "/auth/signin/auth0?returnUrl=%2Fhome", "/table/used-once",
            })
            {
                foreach (var client in new[] { old, www })
                {
                    using var response = await client.GetAsync(page, ct);
                    Assert.True(moved == response.StatusCode, $"{page} answered {response.StatusCode}");
                    Assert.Equal("https://new.example" + page, response.Headers.Location!.OriginalString);
                }
            }
            foreach (var client in new[] { now, direct })
            {
                using var response = await client.GetAsync("/guide/web", ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // Where a redirect would cost a connected PC its key, break a sign-in or storage grant part way, or lose a drive's notice.
            foreach (var kept in new[]
            {
                "/api/devices/me", "/api/pc/library", "/api/me", "/api/no-such-thing", "/api/nornis/v1/covers/a.jpg", "/healthz", "/auth/providers",
                "/auth/callback/auth0", "/auth/complete", "/connect/nornis/storage", "/connect/nornis/finish", "/storage/connect/onedrive",
                "/storage/notifications/dropbox?challenge=abc", "/storage/read/a-link", "/css/bibliotaph.css", "/site/library.png",
            })
            {
                using var response = await old.GetAsync(kept, ct);
                Assert.True(response.Headers.Location is not { IsAbsoluteUri: true, Host: "new.example" }, $"{kept} was sent to the new host");
            }
            using var posted = await old.PostAsync("/api/devices/connect/poll", null, ct);
            Assert.Null(posted.Headers.Location);
        }

        static HttpClient At(WebApplicationFactory<Program> factory, string host) =>
            factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri($"https://{host}") });
    }
}
