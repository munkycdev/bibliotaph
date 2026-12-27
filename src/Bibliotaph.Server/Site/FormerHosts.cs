namespace Bibliotaph.Server.Site;

/// <summary>
/// The host names the site used to have, whose page visits go to the same page at <see cref="ServerOptions.PublicOrigin"/>.
/// Only pages someone opens move. Everything else keeps answering at every host, above all /api: a connected PC has the
/// old address built in, .NET drops its key when it follows a redirect, and the app forgets a key that is refused. The
/// ends of sign-ins and storage grants stay too, since their cookies are on the host they began at, and so do the
/// drives' notifications and an open tab's own requests.
/// </summary>
public static class FormerHosts
{
    /// <summary>
    /// Marks an endpoint as a page someone opens. The start of a sign-in is one: begun at the old host, it would end
    /// with a session there, where the next page moves to the new host and is signed out.
    /// </summary>
    public static TBuilder MovesWithTheSite<TBuilder>(this TBuilder endpoint) where TBuilder : IEndpointConventionBuilder =>
        endpoint.WithMetadata(Page.Instance);

    /// <summary>
    /// Adds the redirect when <see cref="ServerOptions.FormerHosts"/> names any host. After authentication, which answers
    /// the sign-in and storage callbacks itself. A setting that would send visitors in a circle or nowhere stops the
    /// server from starting, so a new revision fails and the running one stays.
    /// </summary>
    public static IApplicationBuilder UseFormerHosts(this IApplicationBuilder app, ServerOptions options)
    {
        if (options.FormerHosts is not { Length: > 0 } hosts) return app;
        var home = Home(options.PublicOrigin, hosts);
        var former = hosts.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return app.Use((context, next) =>
        {
            var request = context.Request;
            if (!former.Contains(request.Host.Host) || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
                || context.GetEndpoint()?.Metadata.GetMetadata<Page>() is null)
                return next(context);
            context.Response.Redirect($"{home}{request.PathBase}{request.Path}{request.QueryString}", options.MovedPermanently);
            return Task.CompletedTask;
        });
    }

    /// <summary>The origin visits go to, once the settings are known to make sense.</summary>
    static string Home(string? publicOrigin, string[] hosts)
    {
        if (!Uri.TryCreate(publicOrigin, UriKind.Absolute, out var home) || home.Scheme != Uri.UriSchemeHttps || home.PathAndQuery != "/")
            throw new InvalidOperationException($"Server:FormerHosts needs Server:PublicOrigin to be an https origin to send visits to, not '{publicOrigin}'.");
        foreach (var host in hosts)
        {
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
                throw new InvalidOperationException($"Server:FormerHosts takes bare host names such as www.example.com, not '{host}'.");
            if (string.Equals(host, home.Host, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Server:FormerHosts names {host}, which is also Server:PublicOrigin: it would redirect to itself.");
        }
        return home.GetLeftPart(UriPartial.Authority);
    }

    sealed class Page
    {
        public static readonly Page Instance = new();
    }
}
