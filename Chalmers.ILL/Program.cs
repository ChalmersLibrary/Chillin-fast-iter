using Chalmers.ILL;
using Claudeborgen;
using Chalmers.ILL.Configuration;
using Chalmers.ILL.Isolated;
using Chalmers.ILL.OrderItems;
using Chalmers.ILL.SignalR;
using Chalmers.ILL.UmbracoApi;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.IO;

// Replaces Global.asax.cs (Application_Start) and EventHandlers/OwinStartup.cs (Startup.Configuration)
// with a single minimal-hosting entry point (fas 2). OwinStartup did three things:
// - DbMigrator (EF6 migrations) - gone entirely now that fas 7 removed the database.
// - Bootstrapper.Initialise(), which set up MVC's DependencyResolver - now builder.Services
//   directly (see Bootstrapper.cs).
// - app.MapSignalR() - now app.MapHub<NotificationHub>(...) below.
// Application_Start's log4net config, filter/route/view-engine registration are wired in below too.

var builder = WebApplication.CreateBuilder(args);

// Before anything reads the clock - see AppTimeZone. Logged once log4net is configured below.
var timeZoneMessage = AppTimeZone.Apply(builder.Configuration["Chillin:TimeZone"]);

// The parameterless XmlConfigurator.Configure() discovers its config via Web.config's
// <log4net configSource="..."> section - which Kestrel never reads (that was already
// questionable under System.Web, since it relied on ConfigurationManager resolving against the
// *entry* assembly's config file). Pointed at the file explicitly instead. Done right after the
// builder exists, because the log directory is under DataPath, which comes from configuration.
LogConfiguration.Configure(
    log4net.LogManager.GetRepository(typeof(Program).Assembly),
    new FileInfo(Path.Combine(AppContext.BaseDirectory, "Config", "log4net.config")),
    new DefaultChillinConfiguration(builder.Configuration, builder.Environment).DataPath);
log4net.LogManager.GetLogger(typeof(AppTimeZone)).Info(timeZoneMessage);
if (timeZoneMessage.StartsWith("VARNING"))
{
    Console.Error.WriteLine(timeZoneMessage);
}

builder.WebHost.ConfigureKestrel(options =>
{
    // Web.config's <requestLimits maxAllowedContentLength> and <httpRuntime maxRequestLength>
    // were both 1 GB (consistent, if accidentally so). Kestrel's default is only 30 MB, which
    // would silently break uploads of larger attachments (fas 2).
    options.Limits.MaxRequestBodySize = 1024L * 1024 * 1024;
});

Bootstrapper.RegisterTypes(builder.Services);

builder.Services.AddHttpContextAccessor();

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        // Web.config's <authentication mode="Forms" loginUrl="~/ChalmersILLLoginPage" ...> had
        // neither requireSSL nor a real cookie name ("yourAuthCookie" - an obvious template
        // placeholder). Fixed here rather than carried over, per fas 3.
        options.LoginPath = "/ChalmersILLLoginPage";
        // Default is the dead "/Account/AccessDenied" (404s, no such route) - Forbid() (see
        // ViewerReadOnlyFilter and MemberAdminSurfaceController's [Authorize(Roles=...)]) would
        // otherwise redirect a blocked-but-logged-in user to a raw browser error page.
        options.AccessDeniedPath = "/ChalmersILLAccessDeniedPage";
        options.Cookie.Name = "ChalmersILLAuth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
    });
builder.Services.AddAuthorization();

builder.Services.AddControllersWithViews(options =>
    {
        FilterConfig.RegisterGlobalFilters(options);
        options.Conventions.Add(new Chalmers.ILL.ClaudeborgenHosting.ClaudeborgenAllowViewerConvention());
    })
    .AddJsonOptions(options =>
    {
        // Same risk, same fix as the SignalR PropertyNamingPolicy below, just missed at the time
        // (fas 5 only looked at the hub payload) - found in fas 11 browser testing: every
        // Surface controller's plain `Json(new ResultResponse { Success, Message })` (and the two
        // machine-to-machine endpoints' payloads, PublicDataSurfaceController/
        // SystemSurfaceController) serialized as camelCase under ASP.NET Core's MVC default,
        // while chalmers.ill.js reads json.Success/json.Message etc. in PascalCase (63 call
        // sites) - confirmed live: every one of those calls silently took its "failure" branch
        // (alert(undefined), no view refresh) even when the server-side mutation succeeded.
        // Pre-migration MVC4/Json.NET also defaulted to PascalCase, so this restores original
        // behaviour rather than introducing new inconsistency for GetChillinDataForSierraPatron's
        // external (Sierra) consumer.
        options.JsonSerializerOptions.PropertyNamingPolicy = null;
    });
builder.Services.Configure<RazorViewEngineOptions>(ViewEngineConfig.RegisterViewEngines);

builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    // Classic SignalR 2 serialized OrderItemNotification (NodeId, EditedBy, ...) as PascalCase,
    // and chalmers.ill.js still reads value.NodeId etc. ASP.NET Core SignalR defaults to
    // camelCase, which would silently break the client with no error - see fas 5.
    options.PayloadSerializerOptions.PropertyNamingPolicy = null;
});

var app = builder.Build();

// Notifier needs IHubContext<NotificationHub>, only available once SignalR is registered and
// the app is built - see the comment in Bootstrapper.RegisterTypes.
if (app.Services.GetRequiredService<Chalmers.ILL.OrderItems.IOrderItemManager>() is FileOrderItemManager fileOrderItemManager)
{
    fileOrderItemManager.SetNotifier(app.Services.GetRequiredService<Chalmers.ILL.SignalR.INotifier>());
}

// Open the search index now rather than on the first search: its copy on DataPath is restored
// to local disk here (~30 s for 100k orders), or, if there's no usable copy, a rebuild from the
// order files starts in the background. Closed on shutdown: the final sync of the copy, then
// write.lock is released for the next process (a restart can overlap this one).
if (app.Services.GetRequiredService<IOrderItemSearcher>() is LuceneOrderItemSearcher luceneOrderItemSearcher)
{
    luceneOrderItemSearcher.EnsureOpen();
    app.Lifetime.ApplicationStopped.Register(luceneOrderItemSearcher.Dispose);
}

// Fas 10, "Ordna testdata för utvecklingsmiljön": isolated mode only (local devcontainer or the
// isolated test server) - never a live DataPath. FileTemplateService reads fresh from disk on
// every call, and seeded orders reach the search index through IOrderItemManager like any other
// write - so this has no ordering requirement against Bootstrapper.RegisterTypes the way
// chillinPrevalues.json used to have, and can live entirely after the app is built and use the
// real, DI-resolved services. Order creation
// goes through the same SetStatus/SetType calls every controller uses, so a seeded order can
// never drift from what a real save produces. members.json is deliberately NOT seeded here -
// creating a first account (there is no chicken-and-egg way to do it through the UI) is a
// one-time manual step, not something to redo on every fresh DataPath; see README.md.
var chillinConfig = app.Services.GetRequiredService<IChillinConfiguration>();
if (chillinConfig.Isolated)
{
    DevDataSeeder.SeedSystemTemplatesIfMissing(chillinConfig.DataPath);
    DevDataSeeder.SeedOrdersIfMissing(
        chillinConfig.DataPath,
        app.Services.GetRequiredService<IChillinOrderConfiguration>(),
        app.Services.GetRequiredService<IOrderItemManager>());
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
}

// SystemSurfaceController's cron-server IP check reads Connection.RemoteIpAddress - behind
// Azure App Service's front-end that's the proxy's IP unless X-Forwarded-For is folded in here
// first (fas 2: "HTTP_X_FORWARDED_FOR -> ForwardedHeaders-middleware, inte manuell header-parsning").
// Fas 10: the default KnownProxies/KnownNetworks only trust loopback, but App Service's front-end
// is neither loopback nor a known, stable address - left at the default, the middleware silently
// rejects the header and RemoteIpAddress stays the front-end's own address, which denies the cron
// server (and any real client IP check) without any error anywhere. Cleared per the standard
// App Service pattern; the port on "ip:port" is still stripped correctly, that parsing is the
// middleware's own, not something done here.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

// Scripts/, Css/, images/ moved under wwwroot/ (fas 10, "Flytta statiska filer till wwwroot/") -
// the default wwwroot-rooted UseStaticFiles() below serves them at the same /Scripts, /Css,
// /images request paths the views already hardcode, so no view changes were needed. The
// bower_components/ replacement (fas 5's asset-strategy item) is now vendored under wwwroot/lib/
// the same way.
app.UseStaticFiles();

// Unsaved order changes (doReindex=false chains) belong to the request that made them; see
// OrderChanges. Anything a request leaves unsaved is dropped when it ends.
app.Use(async (context, next) =>
{
    using (Chalmers.ILL.OrderItems.OrderChanges.NewScope())
    {
        await next();
    }
});

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

RouteConfig.RegisterRoutes(app);
app.MapHub<NotificationHub>("/notificationHub");
app.MapClaudeborgen();

app.Run();

// Makes the top-level statements' implicit Program class visible to
// WebApplicationFactory<Program> in the test project (fas 6, isolerat läge steg A) - it's
// internal by default.
public partial class Program { }
