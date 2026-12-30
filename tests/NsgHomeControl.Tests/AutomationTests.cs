using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;
using static NsgHomeControl.Tests.AutomationTests;

namespace NsgHomeControl.Tests;

/// <summary>The rules in the running app: what they send, write down, say and refuse.</summary>
public class AutomationTests
{
    internal static readonly RuleSpec Wind = RuleTemplates.All.Single(t => t.Id == "wind").Spec;

    /// <summary>Warm outside: the shutters close to 70 %, at once.</summary>
    private static readonly RuleSpec Warm = new() { When = [new() { Kind = ConditionKind.Temperature, Must = true, Limit = 20, Release = 18 }], Position = 70, Kinds = [DeviceKind.Shutter] };

    internal static WeatherReport Weather(double gust = 10, double temperature = 25, IReadOnlyList<WeatherAlert>? alerts = null)
        => new(DateTimeOffset.UtcNow, new Forecast(temperature, 0, true, 5, gust, temperature, 10, null, null, []) { Sun = new Radiation(0, 0, 0) }, null, alerts ?? [], []);

    internal static Task<int> AddRuleAsync(HomeApp app, string name, RuleLevel level, RuleMode mode, RuleSpec spec) => app.DbAsync(async db =>
    {
        var rule = new Rule { Name = name, Level = level, Mode = mode, Spec = HomeJson.Write(spec) };
        db.Rules.Add(rule);
        await db.SaveChangesAsync();
        app.Services.GetRequiredService<HomeState>().Signal();
        return rule.Id;
    });

    /// <summary>A place with this weather and the devices of the fake vendor.</summary>
    internal static async Task<int> SettleAsync(HomeApp app, WeatherReport weather)
    {
        var place = await app.DbAsync(async db =>
        {
            var p = new Place { Name = "Zuhause", Latitude = 52.52, Longitude = 13.41 };
            db.Places.Add(p);
            await db.SaveChangesAsync();
            return p.Id;
        });
        app.Services.GetRequiredService<HomeState>().Set(place, weather);
        await app.AddSystemAsync();
        return place;
    }

    internal static List<Order> Orders(HomeApp app) { lock (app.Vendor.Orders) return [.. app.Vendor.Orders]; }

    private static Task OrdersAsync(HomeApp app, int count) => HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == count));

    /// <summary>Several looks at everything, so what should not happen had its chance.</summary>
    private static async Task LookAsync(HomeApp app)
    {
        for (var i = 0; i < 3; i++) await app.Services.GetRequiredService<RuleHost>().EvaluateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Wind_raises_the_blinds_and_nobody_brings_them_down()
    {
        await using var app = new HomeApp();
        await SettleAsync(app, Weather(gust: 60));
        await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Active, Wind);
        await OrdersAsync(app, 1);
        var order = Orders(app).Single();
        Assert.Equal([new("k1", new DeviceCommand { Position = 0 }), new("k2", new DeviceCommand { Position = 0 })], order.Devices.OrderBy(d => d.DeviceKey));
        app.Vendor.Say(new StateReading("k1", new DeviceState { Position = 0 }, true), new StateReading("k2", new DeviceState { Position = 1 }, true), new OrderEnded(order.Id, null));
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).All(e => e.Outcome == EntryOutcome.Done));
        await LookAsync(app);
        Assert.Single(Orders(app));

        var line = (await app.EntriesAsync())[0];
        Assert.Equal((EntrySource.Rule, "Windschutz", "Böen bis 60 km/h", "Ganz hoch"), (line.Source, line.Rule, line.Reason, line.Text));
        var told = app.MatOs.Calls.Single();
        Assert.Equal("Windschutz: fährt hoch", told.Body.GetProperty("title").GetString());
        Assert.Equal("Büro Fenster und Büro Tür: Böen bis 60 km/h.", told.Body.GetProperty("text").GetString());

        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        var device = await app.DeviceAsync("k1");
        Assert.Equal("Oben, weil Böen bis 60 km/h erwartet werden.", (await anna.StateAsync(device.Id)).GetProperty("why").GetString());
        Assert.Equal("Oben, weil Böen bis 60 km/h erwartet werden.", await HomeBrowser.ProblemAsync(await anna.CommandAsync($"/home/devices/{device.Id}", new { position = 100 })));
        Assert.Equal(HttpStatusCode.BadRequest, (await anna.CommandAsync($"/home/devices/{device.Id}", new { slats = 20 })).StatusCode);
        Assert.Equal("Oben, weil Böen bis 60 km/h erwartet werden.", await HomeBrowser.ProblemAsync(await anna.CommandAsync($"/home/devices/{device.Id}", new { my = true })));
        // Setting it might move the motor as well.
        var admin = await app.SignInAsync();
        await admin.PostAsync($"/Admin/Devices/Edit/{device.Id}?handler=My", new() { ["myPosition"] = "50" }, $"/Admin/Devices/Edit/{device.Id}");
        Assert.Contains("gerade nicht festlegen", await admin.GetAsync($"/Admin/Devices/Edit/{device.Id}"));
        Assert.Single(Orders(app));
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/devices/{device.Id}", new { stop = true })).StatusCode);
        Assert.Contains("Windschutz", await anna.GetAsync("/History"));

        // Switched off, there is nothing left to tell.
        await app.DbAsync(db => db.Rules.ExecuteUpdateAsync(s => s.SetProperty(r => r.Mode, RuleMode.Off)));
        await LookAsync(app);
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Any(c => c.Path == "/api/notify/resolve" && c.Body.GetProperty("key").GetString() == "nsghomecontrol-rule-1")));
    }

    [Fact]
    public async Task A_rule_that_observes_writes_down_and_moves_nothing()
    {
        await using var app = new HomeApp();
        await SettleAsync(app, Weather(gust: 60));
        var id = await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Observe, Wind);
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).Count == 2);
        await LookAsync(app);
        Assert.Empty(Orders(app));
        Assert.Empty(app.MatOs.Calls);
        var entries = await app.EntriesAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal((EntryOutcome.Observed, EntrySource.Rule, "Ganz hoch", "Windschutz"), (e.Outcome, e.Source, e.Text, e.Rule)));

        var admin = await app.SignInAsync();
        var device = await app.DeviceAsync("k1");
        var now = await admin.StateAsync(device.Id);
        Assert.False(now.TryGetProperty("why", out _));
        Assert.Equal("Wäre oben, weil Böen bis 60 km/h erwartet werden.", now.GetProperty("observed").GetString());
        // And it stands in nobody's way.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CommandAsync($"/home/devices/{device.Id}", new { position = 50 })).StatusCode);

        // Switched on in the form, it acts at once.
        var form = RuleForm.Of("Windschutz", RuleLevel.Protection, RuleMode.Active, Wind);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync($"/Admin/Rules/Edit/{id}", Fields(form))).StatusCode);
        await OrdersAsync(app, 2);
        Assert.All(Orders(app)[1].Devices, d => Assert.Equal(0, d.Command.Position));
    }

    [Fact]
    public async Task Comfort_waits_after_a_hand_and_goes_on_when_told()
    {
        await using var app = new HomeApp();
        // It already is where the rule wants it: nothing to send.
        app.Vendor.Devices = [.. app.Vendor.Devices.Select(d => d.Key == "k3" ? d with { State = new DeviceState { Position = 70 } } : d)];
        await SettleAsync(app, Weather());
        await AddRuleAsync(app, "Hitze", RuleLevel.Comfort, RuleMode.Active, Warm);
        await HomeApp.UntilAsync(async () => (await app.DeviceAsync("k3")).Automation is not null);

        // Somebody at the wall switch.
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 20 }, true));
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        var id = (await app.DeviceAsync("k3")).Id;
        await HomeApp.UntilAsync(async () => (await anna.StateAsync(id)).GetProperty("byHand").GetBoolean());
        Assert.StartsWith("Von Hand bedient. Die Automatik macht um ", (await anna.StateAsync(id)).GetProperty("why").GetString());
        await LookAsync(app);
        Assert.Empty(Orders(app));

        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/devices/{id}/resume", null)).StatusCode);
        await OrdersAsync(app, 1);
        Assert.Equal(new DeviceOrder("k3", new DeviceCommand { Position = 70 }), Orders(app).Single().Devices.Single());
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 70 }, true), new OrderEnded(Orders(app)[0].Id, null));

        // Here in the app counts as a hand, too.
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/devices/{id}", new { position = 40 })).StatusCode);
        await HomeApp.UntilAsync(async () => (await anna.StateAsync(id)).GetProperty("byHand").GetBoolean());
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 40 }, true), new OrderEnded(Orders(app)[1].Id, null));
        await anna.CommandAsync($"/home/devices/{id}/resume", null);
        await OrdersAsync(app, 3);
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 70 }, true), new OrderEnded(Orders(app)[2].Id, null));

        // A pause for everything: the end of the heat moves nothing before it is over.
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync("/home/automation/2", null)).StatusCode);
        Assert.Contains("Die Automatik ist pausiert bis", await anna.GetAsync("/"));
        app.Services.GetRequiredService<HomeState>().Set(1, Weather(temperature: 10));
        await LookAsync(app);
        Assert.Equal(3, Orders(app).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync("/home/automation/0", null)).StatusCode);
        await OrdersAsync(app, 4);
        Assert.Equal(0, Orders(app)[3].Devices.Single().Command.Position);
        Assert.Equal(HttpStatusCode.BadRequest, (await anna.CommandAsync("/home/automation/2", null, token: false)).StatusCode);
        Assert.Equal(["Läuft wieder", "Pausiert bis"], (await app.EntriesAsync()).Where(e => e.Subject == "Automatik").Select(e => e.Text[..12]).Order());
    }

    [Fact]
    public async Task What_the_rules_know_survives_a_restart()
    {
        // The app reads the weather again when it starts.
        var app = new HomeApp { Forecast = """{"current":{"temperature_2m":25,"weather_code":0,"is_day":1,"wind_gusts_10m":10},"hourly":{},"daily":{}}""" };
        try
        {
            await SettleAsync(app, Weather());
            await AddRuleAsync(app, "Hitze", RuleLevel.Comfort, RuleMode.Active, Warm);
            await OrdersAsync(app, 1);
            var closed = new DeviceState { Position = 70 };
            app.Vendor.Say(new StateReading("k3", closed, true), new OrderEnded(Orders(app)[0].Id, null));
            await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).Single().Outcome == EntryOutcome.Done);
            await LookAsync(app);
            app.Vendor.Devices = [.. app.Vendor.Devices.Select(d => d.Key == "k3" ? d with { State = closed } : d)];

            app = await app.RestartAsync();
            _ = app.Server;
            await app.PhaseAsync(1, SystemPhase.Online);
            await HomeApp.UntilAsync(() => Task.FromResult(app.Services.GetRequiredService<HomeState>().Weather(1) is not null));
            await LookAsync(app);
            Assert.Single(Orders(app));
            app.Services.GetRequiredService<HomeState>().Set(1, Weather(temperature: 10));
            await OrdersAsync(app, 2);
            Assert.Equal(0, Orders(app)[1].Devices.Single().Command.Position);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_locked_blind_stays_where_it_is()
    {
        await using var app = new HomeApp();
        await SettleAsync(app, Weather(gust: 60));
        var admin = await app.SignInAsync();
        var id = (await app.DeviceAsync("k1")).Id;
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync($"/Admin/Devices/Edit/{id}", new() { ["Facing"] = "180", ["WindLimit"] = "45", ["NeverDown"] = "true", ["LockHours"] = "2" })).StatusCode);
        var device = await app.DeviceAsync("k1");
        Assert.Equal((180, 45, true), (device.Facing, device.WindLimit, device.NeverDown));

        await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Active, Wind);
        await OrdersAsync(app, 1);
        Assert.Equal("k2", Orders(app).Single().Devices.Single().DeviceKey);
        Assert.StartsWith("Gesperrt bis ", await HomeBrowser.ProblemAsync(await admin.CommandAsync($"/home/devices/{id}", new { position = 0 })));
        Assert.Equal("Gesperrt und nicht gefahren: Büro Tür.", await HomeBrowser.ProblemAsync(await admin.CommandAsync("/home/blinds/up", null)));
        Assert.Equal("k2", Orders(app)[1].Devices.Single().DeviceKey);
        Assert.Contains("Dort bewegt nsgHomeControl nichts, auch nicht bei Wind.", await admin.GetAsync("/"));

        await admin.PostAsync($"/Admin/Devices/Edit/{id}", new() { ["LockHours"] = "0" });
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Any(o => o.Devices.Any(d => d.DeviceKey == "k1"))));
    }

    [Fact]
    public async Task A_refused_sign_in_is_told_at_once_and_its_end_too()
    {
        await using var app = new HomeApp();
        app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.BadCredentials, "Abgelehnt."));
        var id = await app.AddSystemAsync(wait: false);
        await app.PhaseAsync(id, SystemPhase.Refused);
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Count == 1));
        var told = app.MatOs.Calls.Single();
        Assert.Equal(("/api/notify", "Testsystem ist nicht erreichbar", "admins"), (told.Path, told.Body.GetProperty("title").GetString(), told.Body.GetProperty("audience").GetString()));
        await app.Services.GetRequiredService<SystemHost>().RestartAsync(id);
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Any(c => c.Path == "/api/notify/resolve")));
        Assert.Equal(told.Body.GetProperty("key").GetString(), app.MatOs.Calls[^1].Body.GetProperty("key").GetString());
    }

    /// <summary>The form as a browser sends it.</summary>
    internal static Dictionary<string, string> Fields(RuleForm form)
    {
        var fields = new Dictionary<string, string>
        {
            ["Input.Name"] = form.Name ?? "", ["Input.Level"] = $"{form.Level}", ["Input.Mode"] = $"{form.Mode}", ["Input.Position"] = $"{form.Position}", ["Input.Slats"] = $"{form.Slats}",
            ["Input.After"] = $"{form.After}", ["Input.Release"] = $"{form.Release}", ["Input.Back"] = $"{form.Back}", ["Input.From"] = $"{form.From:HH:mm}", ["Input.To"] = $"{form.To:HH:mm}",
            ["Input.Climate"] = $"{form.Climate}", ["Input.Act"] = $"{form.Act}", ["Input.AcMode"] = $"{form.AcMode}", ["Input.Target"] = $"{form.Target}", ["Input.Fan"] = $"{form.Fan}", ["Input.Tell"] = $"{form.Tell}",
        };
        for (var i = 0; i < form.When.Count; i++)
        {
            var c = form.When[i];
            foreach (var (name, value) in new (string, string)[]
            {
                ("Kind", $"{c.Kind}"), ("Use", $"{c.Use}"), ("Limit", $"{c.Limit}"), ("Release", $"{c.Release}"), ("Hours", $"{c.Hours}"), ("AfterSunset", $"{c.AfterSunset}"),
                ("Until", $"{c.Until:HH:mm}"), ("UntilWeekend", $"{c.UntilWeekend:HH:mm}"),
            }) fields[$"Input.When[{i}].{name}"] = value;
        }

        for (var i = 0; i < form.Kinds.Count; i++) fields[$"Input.Kinds[{i}]"] = $"{form.Kinds[i]}";
        return fields;
    }
}

/// <summary>The pages around the rules: form, order, look back, settings.</summary>
public class RulePageTests
{
    [Fact]
    public async Task The_form_keeps_a_rule_as_it_was()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        foreach (var template in RuleTemplates.All.Where(t => !t.Spec.IsClimate && t.Id != "own"))
        {
            var page = await admin.GetAsync($"/Admin/Rules/Edit?template={template.Id}");
            Assert.Contains($"value=\"{template.Name}\"", page);
            Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Rules/Edit", Fields(RuleForm.Of(template.Name, template.Level, RuleMode.Observe, template.Spec)))).StatusCode);
            var saved = (await app.DbAsync(db => db.Rules.OrderBy(r => r.Id).LastAsync())).Read();
            Assert.Equal((template.Name, template.Level, RuleMode.Observe), (saved.Name, saved.Level, saved.Mode));
            Assert.Equal(HomeJson.Write(template.Spec), HomeJson.Write(saved.Spec));
        }

        var list = await admin.GetAsync("/Admin/Rules");
        Assert.Contains("Böen ab 35 km/h oder Warnung vor Wind oder Gewitter → ganz hoch", list);
        Assert.Contains("Sonne ab 300 W/m² und (draußen ab 24 °C oder heute ab 26 °C) → ganz herunter, Lamellen 50 %", list);
        Assert.Contains("Himmelsrichtung fehlt bei Bad Fenster, Büro Fenster und Büro Tür.", list);
        Assert.Contains("Es gibt noch keinen Ort.", list);

        // The order: the night before the heat.
        await admin.PostAsync("/Admin/Rules?handler=Up", new() { ["id"] = "4" }, "/Admin/Rules");
        Assert.Equal([2, 4, 3], await app.DbAsync(db => db.Rules.Where(r => r.Level == RuleLevel.Comfort).OrderBy(r => r.Rank).Select(r => r.Id).ToListAsync()));

        await admin.PostAsync("/Admin/Rules/Edit/1?handler=Delete", new(), "/Admin/Rules/Edit/1");
        Assert.Equal(3, await app.DbAsync(db => db.Rules.CountAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Http.GetAsync("/Admin/Rules/Edit/1")).StatusCode);
    }

    [Fact]
    public async Task The_form_says_what_is_wrong()
    {
        await using var app = new HomeApp();
        var admin = await app.SignInAsync();
        var form = RuleForm.Of(" ", RuleLevel.Comfort, RuleMode.Active, new RuleSpec { When = [new() { Kind = ConditionKind.Gust, Limit = 20, Release = 30 }], Position = 120 });
        var answer = WebUtility.HtmlDecode(await (await admin.PostAsync("/Admin/Rules/Edit", Fields(form))).Content.ReadAsStringAsync());
        foreach (var problem in new[] { "Bitte gib einen Namen", "Böen: „Vorbei unter“ darf nicht höher sein als „ab“.", "Höhe: Bitte gib eine Zahl zwischen 0 und 100 ein.", "Bitte wähl mindestens ein Gerät oder eine Gruppe aus." })
            Assert.Contains(problem, answer);
        Assert.Equal(0, await app.DbAsync(db => db.Rules.CountAsync()));
    }

    [Fact]
    public async Task The_look_back_tries_the_form_out_on_past_weather()
    {
        // Thirty days: warm and sunny every day, and every tenth one stormy in the afternoon, when the blinds are down.
        var first = new DateTimeOffset(DateTime.Now.Date.AddDays(-30)).ToUniversalTime();
        var hours = Enumerable.Range(1, 30 * 24).Select(h => first.AddHours(h)).ToList();
        double Noon(DateTimeOffset at) => Math.Max(0, 1 - Math.Abs(at.ToLocalTime().Hour - 12) / 6.0);
        await using var app = new HomeApp
        {
            Past = JsonSerializer.Serialize(new
            {
                hourly = new
                {
                    time = hours.Select(h => h.ToUnixTimeSeconds()), temperature_2m = hours.Select(h => 15 + 15 * Noon(h)),
                    wind_gusts_10m = hours.Select((h, i) => i / 24 % 10 == 5 && h.ToLocalTime().Hour == 15 ? 70.0 : 10.0),
                    direct_normal_irradiance = hours.Select(h => 900 * Noon(h)), diffuse_radiation = hours.Select(h => 100 * Noon(h)), shortwave_radiation = hours.Select(h => 500 * Noon(h)),
                },
            }),
        };
        await SettleAsync(app, Weather());
        await app.DbAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Facing, 180)));
        await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Observe, Wind);
        await HomeApp.UntilAsync(async () => (await app.DeviceAsync("k1")).Automation is not null);
        var admin = await app.SignInAsync();
        var sun = RuleTemplates.All.Single(t => t.Id == "sun");
        var fields = Fields(RuleForm.Of(sun.Name, sun.Level, RuleMode.Observe, sun.Spec));
        fields["Span"] = "Month";
        var page = WebUtility.HtmlDecode(await (await admin.PostAsync("/Admin/Rules/Edit?handler=Review", fields, "/Admin/Rules/Edit?template=sun")).Content.ReadAsStringAsync());
        Assert.Contains("<h3 class=\"nsh-room__name\">Büro Tür</h3>", page);
        Assert.DoesNotContain("<h3 class=\"nsh-room__name\">Bad Fenster</h3>", page);
        Assert.Contains("Windschutz: Böen bis 70 km/h", page);
        Assert.Contains("Frühere amtliche Warnungen sind nicht dabei", page);
        Assert.Contains("name=\"Input.Name\" value=\"Sonne und Hitze\"", page);
        // Nothing was stored, nothing moved.
        Assert.Equal(1, await app.DbAsync(db => db.Rules.CountAsync()));
        Assert.Empty(Orders(app));
    }

    [Fact]
    public async Task The_household_may_pause_but_not_set_rules()
    {
        await using var app = new HomeApp();
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        foreach (var page in new[] { "/Admin/Rules", "/Admin/Rules/Edit" }) Assert.NotEqual(HttpStatusCode.OK, (await anna.Http.GetAsync(page)).StatusCode);
        Assert.DoesNotContain("/Admin/Rules", await anna.GetAsync("/"));
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync("/home/automation/off", null)).StatusCode);
        Assert.Equal(9999, (await app.DbAsync(db => db.Settings.SingleAsync())).PausedUntilUtc?.Year);
    }

    [Fact]
    public async Task Settings_keep_the_pause_and_send_a_test()
    {
        await using var app = new HomeApp();
        var admin = await app.SignInAsync();
        Assert.Contains("name=\"HandHours\" type=\"number\" min=\"0\" max=\"24\" value=\"4\"", await admin.GetAsync("/Admin/Settings"));
        await admin.PostAsync("/Admin/Settings", new() { ["KeepDays"] = "60", ["HandHours"] = "2" });
        Assert.Equal((60, 2), await app.DbAsync(async db => { var s = await db.Settings.SingleAsync(); return (s.KeepDays, s.HandHours); }));
        await admin.PostAsync("/Admin/Settings?handler=Test", new(), "/Admin/Settings");
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Count == 1));
    }
}
