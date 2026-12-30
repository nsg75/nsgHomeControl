using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Tests;

/// <summary>A vendor whose every word the test decides.</summary>
public sealed class FakeVendor
{
    public static readonly DeviceFeatures BlindFeatures = new() { UpDown = true, Position = true, Stop = true, Slats = true };

    public List<FoundDevice> Devices { get; set; } =
    [
        new("k1", "Büro Tür", DeviceKind.Blind, "ExteriorVenetianBlind", BlindFeatures, new DeviceState { Position = 100, Slats = 50 }, true),
        new("k2", "Büro Fenster", DeviceKind.Blind, "ExteriorVenetianBlind", BlindFeatures, new DeviceState { Position = 100, Slats = 50 }, true),
        new("k3", "Bad Fenster", DeviceKind.Shutter, "RollerShutter", BlindFeatures with { Slats = false }, new DeviceState(), true),
    ];

    /// <summary>What the next attempts to connect end with; null: it works.</summary>
    public Queue<CloudException?> Attempts { get; } = new();
    public CloudException? SendFails { get; set; }
    public int Connects;
    public List<Order> Orders { get; } = [];
    public IReadOnlyDictionary<string, string> Settings { get; private set; } = new Dictionary<string, string>();
    private Channel<Reading> _says = Channel.CreateUnbounded<Reading>();

    public ConnectorType Type => new("fake", "Testsystem", "plug", "Nur für Tests", "Hinweis",
        [new("user", "Benutzer", false), new("password", "Passwort", true)], c => new Connection(this, c));

    public void Say(params Reading[] readings) { foreach (var r in readings) _says.Writer.TryWrite(r); }
    public void Break(CloudFailure failure) => _says.Writer.TryComplete(new CloudException(failure, "Testausfall."));

    private sealed class Connection(FakeVendor vendor, ConnectorContext context) : IConnector
    {
        private Channel<Reading> _says = null!;

        public Task<IReadOnlyList<FoundDevice>> ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref vendor.Connects);
            vendor.Settings = context.Settings;
            context.Memory.Save("token-geheim");
            if (vendor.Attempts.TryDequeue(out var failure) && failure is not null) throw failure;
            vendor._says = _says = Channel.CreateUnbounded<Reading>();
            return Task.FromResult<IReadOnlyList<FoundDevice>>([.. vendor.Devices]);
        }

        public async IAsyncEnumerable<Reading> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var reading in _says.Reader.ReadAllAsync(ct)) yield return reading;
        }

        public Task ExecuteAsync(Order order, CancellationToken ct)
        {
            if (vendor.SendFails is { } failure) throw failure;
            lock (vendor.Orders) vendor.Orders.Add(order);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Takes the notifications like MatOS and keeps them.</summary>
public sealed class NotifiedMatOs : HttpMessageHandler
{
    private readonly List<(string Path, JsonElement Body)> _calls = [];

    public IReadOnlyList<(string Path, JsonElement Body)> Calls { get { lock (_calls) return [.. _calls]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal("Bearer notify-token", request.Headers.Authorization?.ToString());
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
        lock (_calls) _calls.Add((request.RequestUri!.AbsolutePath, body));
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    // The factory of the app disposes its handlers; this one is asked afterwards.
    protected override void Dispose(bool disposing) { }
}

/// <summary>The whole app with a data folder of its own, the fake vendor and weather that never leaves the machine.</summary>
public sealed class HomeApp : WebApplicationFactory<Program>
{
    public const string AdminPassword = "admin-pass", UserPassword = "user-pass", ApiKey = "platform-key", VendorPassword = "Hersteller!Geheim";

    public string DataDir { get; private init; } = Directory.CreateTempSubdirectory("nsghomecontrol-test-").FullName;
    public FakeVendor Vendor { get; private init; } = new();
    public bool KeepData { get; set; }
    public string Alerts { get; set; } = """{"alerts":[]}""";
    /// <summary>What the weather service says when a place is read.</summary>
    public string Forecast { get; set; } = """{"current":{"temperature_2m":7.6,"weather_code":61,"is_day":1,"wind_gusts_10m":31.4},"hourly":{},"daily":{}}""";
    /// <summary>What the archive of the weather service says.</summary>
    public string Past { get; set; } = """{"hourly":{}}""";
    /// <summary>What MatOS was told.</summary>
    public NotifiedMatOs MatOs { get; } = new();

    /// <summary>The same home after a restart.</summary>
    public async Task<HomeApp> RestartAsync()
    {
        KeepData = true;
        await DisposeAsync();
        return new HomeApp { DataDir = DataDir, Vendor = Vendor, Alerts = Alerts, Forecast = Forecast };
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("NSGHOMECONTROL_DATA_DIR", DataDir);
        builder.UseSetting("NSGHOMECONTROL_ADMIN_PASSWORD", AdminPassword);
        builder.UseSetting("MAT_API_KEY", ApiKey);
        builder.UseSetting("MATOS_NOTIFY_URL", "http://matos.test/api/notify");
        builder.UseSetting("MATOS_NOTIFY_TOKEN", "notify-token");
        builder.ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IReadOnlyList<ConnectorType>>([Vendor.Type]));
            services.Replace(ServiceDescriptor.Singleton<Func<CloudFailure, int, TimeSpan>>((_, _) => TimeSpan.FromMilliseconds(30)));
            var web = new HttpClient(new CannedWeb(new()
            {
                ["dwd-icon"] = Forecast,
                ["v1/forecast"] = Past,
                ["alerts"] = Alerts,
                ["current_weather"] = "{}",
                ["search"] = """{"results":[{"name":"Musterstadt","admin1":"Berlin","latitude":52.5163,"longitude":13.3777}]}""",
            }));
            services.Replace(ServiceDescriptor.Singleton(new OpenMeteo(web)));
            services.Replace(ServiceDescriptor.Singleton(new BrightSky(web)));
            services.AddHttpClient("notify").ConfigurePrimaryHttpMessageHandler(() => MatOs);
        });
    }

    public async Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Connects the fake vendor the way the page does, and waits until its devices are there.</summary>
    public async Task<int> AddSystemAsync(bool wait = true)
    {
        var store = Services.GetRequiredService<NsgHomeControl.Web.Services.SystemStore>();
        var id = await DbAsync(async db =>
        {
            var system = new HomeSystem { Type = "fake", Name = "Testsystem", Settings = store.Protect(new Dictionary<string, string> { ["user"] = "u", ["password"] = VendorPassword }) };
            db.Systems.Add(system);
            await db.SaveChangesAsync();
            return system.Id;
        });
        await Services.GetRequiredService<SystemHost>().RestartAsync(id);
        if (wait) await PhaseAsync(id, SystemPhase.Online);
        return id;
    }

    public Task PhaseAsync(int system, SystemPhase phase) => UntilAsync(() => Task.FromResult(Services.GetRequiredService<HomeState>().System(system)?.Phase == phase));

    public Task<Device> DeviceAsync(string key) => DbAsync(db => Task.FromResult(db.Devices.Single(d => d.Key == key)));

    public Task<List<Entry>> EntriesAsync() => DbAsync(db => Task.FromResult(db.Entries.OrderBy(e => e.Id).ToList()));

    public Task<int> AddUserAsync(string name = "anna") => DbAsync(async db =>
    {
        var user = new User { UserName = name, DisplayName = "Anna Beispiel" };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, UserPassword);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    });

    public static async Task UntilAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await done()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("The expected state did not come.");
    }

    public async Task<HomeBrowser> SignInAsync(string user = "admin", string password = AdminPassword)
    {
        var browser = new HomeBrowser(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
        var answer = await browser.PostAsync("/Account/Login", new() { ["UserName"] = user, ["Password"] = password });
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (!KeepData) try { Directory.Delete(DataDir, true); } catch (IOException) { /* only a temporary folder */ }
    }
}

/// <summary>A signed-in person: opens pages, sends their forms and commands with the token of the page.</summary>
public sealed partial class HomeBrowser(HttpClient http)
{
    public HttpClient Http => http;

    public async Task<string> GetAsync(string url)
    {
        var answer = await http.GetAsync(url);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{url}: {(int)answer.StatusCode}");
        return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());
    }

    public async Task<HttpResponseMessage> PostAsync(string url, Dictionary<string, string> form, string? page = null)
    {
        form["__RequestVerificationToken"] = await TokenAsync(page ?? url);
        return await http.PostAsync(url, new FormUrlEncodedContent(form));
    }

    public async Task<HttpResponseMessage> CommandAsync(string url, object? command, bool token = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(command) };
        if (token) request.Headers.Add("RequestVerificationToken", await TokenAsync("/"));
        return await http.SendAsync(request);
    }

    public static async Task<string> ProblemAsync(HttpResponseMessage answer)
        => JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement.GetProperty("problem").GetString()!;

    public async Task<JsonElement> StateAsync(int device)
        => JsonDocument.Parse(await http.GetStringAsync("/home/state")).RootElement.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("id").GetInt32() == device);

    private async Task<string> TokenAsync(string page) => Token().Match(await http.GetStringAsync(page)).Groups[1].Value;

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Token();
}
