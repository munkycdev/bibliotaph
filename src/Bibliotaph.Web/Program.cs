using Bibliotaph.Web;
using Bibliotaph.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient(new ClientHeaderHandler { InnerHandler = new HttpClientHandler() })
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
});
builder.Services.AddBibliotaphApi();
builder.Services.AddScoped<Session>();
builder.Services.AddScoped<Player>();
builder.Services.AddScoped<Theme>();
builder.Services.AddScoped<LibraryActivity>();
builder.Services.AddScoped<CollectionDialogs>();
builder.Services.AddScoped<CollectionActions>();
builder.Services.AddScoped<BinderDialogs>();
builder.Services.AddScoped<BinderActions>();
builder.Services.AddScoped<Pins>();
builder.Services.AddScoped<TourGuide>();
builder.Services.AddScoped<SearchGuideModel>();
builder.Services.AddScoped<Breadcrumb>();
builder.Services.AddScoped<AskScope>();
builder.Services.AddScoped<UnlockedBooks>();
builder.Services.AddScoped<DetailsPane>();
builder.Services.AddScoped<BrowserOffline>();

await builder.Build().RunAsync();
