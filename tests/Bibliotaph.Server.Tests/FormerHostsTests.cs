using Bibliotaph.Server.Site;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bibliotaph.Server.Tests;

/// <summary>The settings; what moves and what stays is in <see cref="ApiTests.FormerHostTests"/>, against the server's own endpoints.</summary>
public sealed class FormerHostsTests
{
    [Theory]
    [InlineData(null, "old.example")]
    [InlineData("http://new.example", "old.example")]
    [InlineData("https://new.example/app", "old.example")]
    [InlineData("https://new.example", "https://old.example")]
    [InlineData("https://new.example", "")]
    [InlineData("https://new.example", "NEW.example")]
    public void Settings_that_would_lead_nowhere_or_in_a_circle_stop_the_server(string? publicOrigin, string formerHost) =>
        Assert.Throws<InvalidOperationException>(() => Use(new ServerOptions { PublicOrigin = publicOrigin, FormerHosts = [formerHost] }));

    [Fact]
    public void Without_former_hosts_any_public_origin_will_do() => Use(new ServerOptions { PublicOrigin = "http://localhost:5179" });

    static void Use(ServerOptions options)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        new ApplicationBuilder(services).UseFormerHosts(options);
    }
}
