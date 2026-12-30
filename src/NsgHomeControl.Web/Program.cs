using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Endpoints;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;
using NsgHomeControl.Web.Platform;
using NsgHomeControl.Web.Rules;
using NsgHomeControl.Web.Services;

var builder = WebApplication.CreateBuilder(args);

var paths = AppPaths.Resolve(builder.Configuration, builder.Environment.ContentRootPath);
paths.EnsureDirectories();
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<IconSprite>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<HomeViewer>();
builder.Services.AddScoped<Operator>();
builder.Services.AddSingleton<HomeState>();
builder.Services.AddSingleton<Journal>();
builder.Services.AddSingleton<SystemStore>();

// The systems: every kind nsgHomeControl knows, the runner that keeps them connected, the waits after a failure.
builder.Services.AddSingleton<IReadOnlyList<ConnectorType>>(ConnectorTypes.All);
builder.Services.AddSingleton<Func<CloudFailure, int, TimeSpan>>(RetryPlan.After);
builder.Services.AddHttpClient(SystemHost.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
builder.Services.AddSingleton<SystemHost>();
builder.Services.AddHostedService(p => p.GetRequiredService<SystemHost>());

// The weather services, without a key and without a name of ours.
var weather = new HttpClient(new SocketsHttpHandler { UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(20) };
builder.Services.AddSingleton(new OpenMeteo(weather));
builder.Services.AddSingleton(new BrightSky(weather));
builder.Services.AddSingleton<WeatherHost>();
builder.Services.AddHostedService(p => p.GetRequiredService<WeatherHost>());
builder.Services.AddHostedService<Janitor>();

// The rules and the messages about what is important.
builder.Services.AddSingleton<Notifier>();
builder.Services.AddSingleton<RuleHost>();
builder.Services.AddHostedService(p => p.GetRequiredService<RuleHost>());
builder.Services.AddSingleton<PastWeather>();

// The Mat platform contract (MatDesign docs/PLATFORM.md): MAT_API_KEY, the optional MATIDENTITY_* variables and what MatOS sets
// (MAT_FRAME_ANCESTORS, MAT_PUBLIC_URL). MatPlatform (a copy in MatPlatform/) serves /api.
var platform = builder.AddMatPlatform<HomePlatform>(HomePlatform.Describe, options =>
{
    options.DataDirectory = paths.DataRoot;
    options.ConnectionsAccess = http => Task.FromResult(http.User.IsInRole(Roles.Admin));
    options.UiLanguage = _ => "de";
});

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(paths.ConnectionString));

// Keys must survive a restart of the container, else every cookie and every stored credential breaks.
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(paths.KeysDirectory))
    .SetApplicationName("nsgHomeControl");

builder.Services.AddAuthentication(NsgAuth.Scheme)
    .AddCookie(NsgAuth.Scheme, options =>
    {
        options.Cookie.Name = "nsghomecontrol.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/AccessDenied";
        options.ReturnUrlParameter = "returnUrl";
        options.ExpireTimeSpan = NsgAuth.SessionLifetime;
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            // A session that ended (sign-out, MatIdentity's back-channel logout) signs the request out.
            var session = context.Principal?.FindFirstValue(NsgAuth.SessionClaim);
            var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
            if (session is null || !await accounts.IsSessionActiveAsync(session))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(NsgAuth.Scheme);
            }
        };
        options.Events.OnRedirectToLogin = context => ApiStatusOrRedirect(context, StatusCodes.Status401Unauthorized);
        options.Events.OnRedirectToAccessDenied = context => ApiStatusOrRedirect(context, StatusCodes.Status403Forbidden);
    })
    // The sign-in through MatIdentity, only when MATIDENTITY_AUTHORITY is set.
    .AddMatIdentitySignIn<NsgIdentityUsers>(platform, o => o.CookieScheme = NsgAuth.Scheme);

builder.Services.AddAuthorization(o => o.AddPolicy(Roles.Admin, p => p.RequireRole(Roles.Admin)));
builder.Services.AddRazorPages(options =>
{
    // The household operates the devices and sees the history; everything else is for administrators.
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AuthorizeFolder("/Admin", Roles.Admin);
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Account/Logout");
    options.Conventions.AllowAnonymousToPage("/AccessDenied");
    options.Conventions.AllowAnonymousToPage("/Error");
});

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.SetDefaultCulture(CultureInfo.InvariantCulture.Name);
    options.SupportedCultures = [CultureInfo.InvariantCulture];
    options.SupportedUICultures = [CultureInfo.InvariantCulture];
    options.RequestCultureProviders.Clear();
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // Behind Matcad, whose address in the Docker network is not fixed. Only address and scheme: Matcad passes the host as it is.
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// Signing in and connecting a system are tried at most a few times a minute; commands go to clouds that count them.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter("guard", w =>
    {
        w.PermitLimit = 10;
        w.Window = TimeSpan.FromMinutes(1);
        w.QueueLimit = 0;
    });
    // Only what is sent counts: looking at the page while a system connects is not a try.
    o.AddPolicy("systems", http => HttpMethods.IsPost(http.Request.Method)
        ? RateLimitPartition.GetFixedWindowLimiter("post", _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
        : RateLimitPartition.GetNoLimiter("get"));
    o.AddPolicy(HomeEndpoints.CommandLimit, http => RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.EnsureCreatedAsync();
    foreach (var name in await SchemaUpgrader.UpgradeAsync(db)) app.Logger.LogInformation("Added {Name} to the database", name);
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    await scope.ServiceProvider.GetRequiredService<AccountService>()
        .SeedAsync(app.Configuration["NSGHOMECONTROL_ADMIN_PASSWORD"], app.Environment.IsDevelopment(), CancellationToken.None);
    app.Logger.LogInformation("nsgHomeControl {Version}, data in {DataRoot}, MatIdentity {Identity}", HomePlatform.Version, paths.DataRoot,
        platform.IdentityEnabled ? "on" : "off");
}

// No other site may show nsgHomeControl in a frame, unless MatOS names itself in MAT_FRAME_ANCESTORS (MatPlatform writes frame-ancestors then).
app.Use((context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        var headers = ((HttpResponse)state).Headers;
        if (!headers.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.XFrameOptions)) headers.XFrameOptions = "SAMEORIGIN";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        // Pages and states tell who is at home: nothing of them belongs in a cache.
        if (!headers.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.CacheControl)) headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }, context.Response);
    return next(context);
});

app.UseForwardedHeaders();
app.UseRequestLocalization();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error");
app.UseWhen(c => !c.Request.Path.StartsWithSegments("/api") && !c.Request.Path.StartsWithSegments("/home"), branch => branch.UseStatusCodePagesWithReExecute("/Error", "?code={0}"));

app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapHomeEndpoints();
app.MapMatPlatform();

await app.RunAsync();

static Task ApiStatusOrRedirect(RedirectContext<CookieAuthenticationOptions> context, int status)
{
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/home"))
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    context.Response.Redirect(context.RedirectUri);
    return Task.CompletedTask;
}

/// <summary>For the tests (WebApplicationFactory).</summary>
public partial class Program;
