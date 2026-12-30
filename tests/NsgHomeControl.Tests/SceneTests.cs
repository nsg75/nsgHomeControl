using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;
using static NsgHomeControl.Tests.AutomationTests;

namespace NsgHomeControl.Tests;

/// <summary>What a scene wants of which device, and its form.</summary>
public class SceneLogicTests
{
    private static readonly DeviceFeatures Shutter = FakeVendor.BlindFeatures with { Slats = false };
    internal static readonly DeviceFeatures Air = new() { Power = true, Modes = [AcMode.Cool, AcMode.Dry], Target = new TemperatureRange(17, 30), Fans = [FanLevel.Auto] };

    private static readonly DeviceGroup East = new() { Id = 7, Name = "Ostseite" };

    private static Device Of(int id, string name, DeviceKind kind, DeviceFeatures can, params DeviceGroup[] groups)
        => new() { Id = id, VendorName = name, VendorKind = kind, Features = HomeJson.Write(can), Groups = [.. groups] };

    private static readonly IReadOnlyList<Device> Home =
    [
        Of(1, "Tür", DeviceKind.Blind, FakeVendor.BlindFeatures, East), Of(2, "Fenster", DeviceKind.Blind, FakeVendor.BlindFeatures), Of(3, "Bad", DeviceKind.Shutter, Shutter, East),
        Of(4, "Klima", DeviceKind.AirConditioner, Air, East), Of(5, "Fühler", DeviceKind.Other, new DeviceFeatures()),
    ];

    private static Goal? For(SceneSpec spec, int device) => new HomeScene(1, "S", "play", spec).For(Home[device - 1], HomeJson.Read<DeviceFeatures>(Home[device - 1].Features));

    [Fact]
    public void The_closest_step_wins()
    {
        var spec = new SceneSpec
        {
            Steps =
            [
                new() { Kind = DeviceKind.Blind, Goal = new Goal(100, 50) }, new() { Group = 7, Goal = new Goal(70) }, new() { Group = 7, Goal = Goal.Off }, new() { Device = 3, Goal = new Goal(0) },
            ],
        };
        Assert.Equal([new Goal(70), new Goal(100, 50), new Goal(0), Goal.Off, null], Enumerable.Range(1, 5).Select(i => For(spec, i)));
        // What is stored says the same.
        var stored = HomeJson.Read<SceneSpec>(HomeJson.Write(spec));
        Assert.Equal(spec.Steps, stored.Steps);
        Assert.All(Enumerable.Range(1, 5), i => Assert.Null(For(new SceneSpec(), i)));
    }

    [Fact]
    public void The_form_offers_everything_once()
    {
        var targets = SceneTarget.All(Home, [East, new DeviceGroup { Id = 8, Name = "Leer" }]);
        Assert.Equal(["Alle Außenjalousien", "Alle Rollläden", "Alle Klimaanlagen", "Ostseite (Jalousien und Rollläden)", "Ostseite (Klimaanlagen)", "Bad", "Fenster", "Klima", "Tür"], targets.Select(t => t.Name));
        Assert.Equal([true, false, false, true, false, false, true, false, true], targets.Select(t => t.Slats));

        foreach (var template in SceneTemplates.All.Where(t => t.Id != "own"))
        {
            var form = SceneForm.Of(template.Name, template.Icon, template.Spec, targets);
            Assert.Equal(template.Spec.Steps, form.Read(targets, out var problems).Steps);
            Assert.Empty(problems);
            Assert.Equal(template.Icon, form.Icon);
            // Without any device of the kind there is nothing left to do.
            Assert.Empty(form.Read([], out problems).Steps);
            Assert.Single(problems);
        }
    }

    [Fact]
    public void The_form_says_what_is_missing()
    {
        var targets = SceneTarget.All(Home, [East]);
        var form = SceneForm.Of(" ", "skull", new SceneSpec(), targets);
        form.Read(targets, out var problems);
        Assert.Equal(["Bitte gib einen Namen mit höchstens 40 Zeichen ein.", "Eine Szene braucht mindestens ein Gerät, das etwas tun soll."], problems);
        Assert.Equal("play", form.Icon);

        form.Name = "Abend";
        SceneLine Line(string name) => form.Lines.Single(l => l.Is(targets.Single(t => t.Name == name)));
        (Line("Tür").Use, Line("Tür").Position, Line("Tür").Slats) = (SceneUse.Drive, null, 120);
        (Line("Klima").Use, Line("Klima").Target) = (SceneUse.SwitchOn, 50);
        form.Read(targets, out problems);
        Assert.Equal(["Klima, Zieltemperatur: Bitte gib eine Zahl zwischen 10 und 32 ein.", "Tür, Höhe: Bitte gib eine Zahl zwischen 0 und 100 ein.", "Tür, Lamellen: Bitte gib eine Zahl zwischen 0 und 100 ein."], problems);

        // Nothing is kept that has no meaning: slats at the top, a temperature for drying.
        (Line("Tür").Position, Line("Klima").Mode) = (0, AcMode.Dry);
        Assert.Equal([new Goal((int?)null) { On = true, Mode = AcMode.Dry }, new Goal(0)], form.Read(targets, out problems).Steps.Select(s => s.Goal));
        Assert.Empty(problems);
    }
}

/// <summary>Scenes and groups in the running app, and what MatOS may start.</summary>
public class SceneTests
{
    private static async Task<HomeApp> HouseAsync()
    {
        var app = new HomeApp();
        app.Vendor.Devices = [.. app.Vendor.Devices, new("k4", "Bad Klima", DeviceKind.AirConditioner, "AC", SceneLogicTests.Air, new DeviceState { On = true, Mode = AcMode.Cool, Target = 21, Indoor = 25 }, true)];
        await SettleAsync(app, Weather());
        return app;
    }

    private static Task<int> AddSceneAsync(HomeApp app, string name, params SceneStep[] steps) => app.DbAsync(async db =>
    {
        var scene = new Scene { Name = name, Spec = HomeJson.Write(new SceneSpec { Steps = steps }) };
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        return scene.Id;
    });

    private static Dictionary<string, string> Fields(SceneForm form)
    {
        var fields = new Dictionary<string, string> { ["Input.Name"] = form.Name ?? "", ["Input.Icon"] = form.Icon };
        for (var i = 0; i < form.Lines.Count; i++)
        {
            var l = form.Lines[i];
            foreach (var (name, value) in new (string, string)[]
            {
                ("Kind", $"{l.Kind}"), ("Group", $"{l.Group}"), ("Device", $"{l.Device}"), ("Climate", l.Climate ? "true" : "false"), ("Use", $"{l.Use}"), ("Position", $"{l.Position}"),
                ("Slats", $"{l.Slats}"), ("Mode", $"{l.Mode}"), ("Target", $"{l.Target}"), ("Fan", $"{l.Fan}"),
            }) fields[$"Input.Lines[{i}].{name}"] = value;
        }

        return fields;
    }

    private static Task<Dictionary<string, int>> IdsAsync(HomeApp app) => app.DbAsync(db => db.Devices.ToDictionaryAsync(d => d.Key, d => d.Id));

    [Fact]
    public async Task A_scene_reaches_every_device_with_one_press()
    {
        await using var app = await HouseAsync();
        var id = await AddSceneAsync(app, "Filmabend", [new() { Kind = DeviceKind.Blind, Goal = new Goal(100, 100) }, new() { Kind = DeviceKind.Shutter, Goal = new Goal(100, 100) }, new() { Kind = DeviceKind.AirConditioner, Goal = Goal.Off }]);
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        Assert.Contains($"data-scene=\"{id}\" data-name=\"Filmabend\"", await anna.GetAsync("/"));
        Assert.Equal(HttpStatusCode.BadRequest, (await anna.CommandAsync($"/home/scenes/{id}", null, token: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/scenes/{id}", null)).StatusCode);

        // The shutter has no slats: they are left out.
        var sent = Orders(app).SelectMany(o => o.Devices).OrderBy(d => d.DeviceKey).ToList();
        Assert.Equal([new("k1", new DeviceCommand { Position = 100, Slats = 100 }), new("k2", new DeviceCommand { Position = 100, Slats = 100 }), new("k3", new DeviceCommand { Position = 100 }),
            new("k4", new DeviceCommand { On = false })], sent);
        var lines = await app.EntriesAsync();
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Equal((EntrySource.Scene, "Filmabend", "Anna Beispiel"), (l.Source, l.Rule, l.Person)));
        Assert.Contains("Szene „Filmabend“", await anna.GetAsync("/History?Source=Scene"));
        Assert.DoesNotContain("Anna Beispiel)", await anna.GetAsync("/History"));

        Assert.Equal("Diese Szene gibt es nicht mehr.", await HomeBrowser.ProblemAsync(await anna.CommandAsync("/home/scenes/99", null)));
        var empty = await AddSceneAsync(app, "Leer", new SceneStep { Device = 99, Goal = new Goal(0) });
        Assert.Equal("Für diese Szene gibt es gerade kein Gerät.", await HomeBrowser.ProblemAsync(await anna.CommandAsync($"/home/scenes/{empty}", null)));
    }

    [Fact]
    public async Task Locks_and_protection_go_before_a_scene_and_the_rest_is_done()
    {
        await using var app = await HouseAsync();
        var ids = await IdsAsync(app);
        await app.DbAsync(db => db.Devices.Where(d => d.Key == "k3").ExecuteUpdateAsync(s => s.SetProperty(d => d.LockedUntilUtc, DateTime.UtcNow.AddHours(1))));
        // Only one of the two blinds is under protection.
        await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Active, Wind with { Kinds = [], Devices = [ids["k1"]], When = [Wind.When[0] with { Limit = 5, Release = 4 }] });
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == 1));
        var admin = await app.SignInAsync();
        var down = await AddSceneAsync(app, "Dunkel", [new() { Kind = DeviceKind.Blind, Goal = new Goal(100) }, new() { Kind = DeviceKind.Shutter, Goal = new Goal(100) }, new() { Device = ids["k4"], Goal = new Goal((int?)null) { On = true, Mode = AcMode.Heat, Target = 21 } }]);
        await HomeApp.UntilAsync(async () => (await admin.StateAsync(ids["k1"])).TryGetProperty("why", out _));
        Assert.Equal("Gesperrt: Bad Fenster. Büro Tür: Oben, weil Böen bis 10 km/h erwartet werden. Bad Klima kennt die Betriebsart „Heizen“ nicht. Der Rest läuft.",
            await HomeBrowser.ProblemAsync(await admin.CommandAsync($"/home/scenes/{down}", null)));
        Assert.Equal([new DeviceOrder("k2", new DeviceCommand { Position = 100 })], Orders(app).Skip(1).Single().Devices);

        // Up is always allowed, except for a locked one.
        var up = await AddSceneAsync(app, "Hell", [new() { Kind = DeviceKind.Blind, Goal = new Goal(0) }]);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CommandAsync($"/home/scenes/{up}", null)).StatusCode);
        Assert.Equal(["k1", "k2"], Orders(app)[2].Devices.Select(d => d.DeviceKey).Order());
    }

    [Fact]
    public async Task After_a_scene_comfort_waits_like_after_a_hand()
    {
        await using var app = await HouseAsync();
        var ids = await IdsAsync(app);
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 70 }, true));
        await AddRuleAsync(app, "Hitze", RuleLevel.Comfort, RuleMode.Active, new RuleSpec { When = [new() { Kind = ConditionKind.Temperature, Must = true, Limit = 20, Release = 18 }], Position = 70, Kinds = [DeviceKind.Shutter] });
        var admin = await app.SignInAsync();
        await HomeApp.UntilAsync(async () => (await admin.StateAsync(ids["k3"])).TryGetProperty("why", out var why) && why.GetString()!.StartsWith("70 % unten", StringComparison.Ordinal));
        var before = Orders(app).Count;
        var id = await AddSceneAsync(app, "Hell", new SceneStep { Device = ids["k3"], Goal = new Goal(0) });
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CommandAsync($"/home/scenes/{id}", null)).StatusCode);
        app.Vendor.Say(new StateReading("k3", new DeviceState { Position = 0 }, true), new OrderEnded(Orders(app)[^1].Id, null));
        await HomeApp.UntilAsync(async () => (await admin.StateAsync(ids["k3"])).GetProperty("byHand").GetBoolean());
        Assert.Equal(before + 1, Orders(app).Count);
    }

    [Fact]
    public async Task The_pages_for_scenes_and_groups_keep_what_was_entered()
    {
        await using var app = await HouseAsync();
        var ids = await IdsAsync(app);
        var admin = await app.SignInAsync();

        // A group.
        Assert.Contains("Gruppe hinzufügen", await admin.GetAsync("/Admin/Devices"));
        Dictionary<string, string> Group(string name, params string[] keys)
        {
            var form = new Dictionary<string, string> { ["Name"] = name };
            for (var i = 0; i < keys.Length; i++) form[$"Members[{i}]"] = $"{ids[keys[i]]}";
            return form;
        }

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Devices/Group", Group("Ostseite", "k1", "k3", "k4"))).StatusCode);
        var twice = WebUtility.HtmlDecode(await (await admin.PostAsync("/Admin/Devices/Group", Group("ostseite"))).Content.ReadAsStringAsync());
        Assert.Contains("Es gibt schon eine Gruppe „ostseite“.", twice);
        var group = await app.DbAsync(db => db.Groups.Include(g => g.Devices).SingleAsync());
        Assert.Equal(["k1", "k3", "k4"], group.Devices.Select(d => d.Key).Order());

        // A scene from a template, changed for the group and one device.
        var targets = SceneTarget.All(await app.DbAsync(db => db.Devices.Include(d => d.Groups).ToListAsync()), [group]);
        var page = await admin.GetAsync("/Admin/Scenes/Edit?template=film");
        foreach (var name in targets.Select(t => t.Name)) Assert.Contains($">{name}</label>", page);
        var form = SceneForm.Of("Abend", "moon", new SceneSpec
        {
            Steps = [new() { Group = group.Id, Goal = new Goal(80) }, new() { Group = group.Id, Goal = Goal.Off }, new() { Device = ids["k2"], Goal = new Goal(100, 40) }],
        }, targets);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Scenes/Edit", Fields(form))).StatusCode);
        var scene = (await app.DbAsync(db => db.Scenes.SingleAsync())).Read();
        Assert.Equal(("Abend", "moon"), (scene.Name, scene.Icon));
        Assert.Equal(form.Read(targets, out _).Steps, scene.Spec.Steps);
        var list = await admin.GetAsync("/Admin/Scenes");
        Assert.Contains("Ostseite (Jalousien und Rollläden): auf 80 %", list);
        Assert.Contains("Ostseite (Klimaanlagen): ausschalten", list);
        Assert.Contains("Büro Fenster: ganz herunter, Lamellen 40 %", list);
        form.Lines.ForEach(l => l.Use = SceneUse.Off);
        Assert.Contains("Eine Szene braucht mindestens ein Gerät", WebUtility.HtmlDecode(await (await admin.PostAsync($"/Admin/Scenes/Edit/{scene.Id}", Fields(form))).Content.ReadAsStringAsync()));

        // The order of the buttons, and that an open overview notices.
        await AddSceneAsync(app, "Morgen", new SceneStep { Kind = DeviceKind.Blind, Goal = new Goal(0) });
        await app.DbAsync(db => db.Scenes.Where(s => s.Name == "Morgen").ExecuteUpdateAsync(s => s.SetProperty(x => x.Rank, 2)));
        var layout = await LayoutAsync(admin);
        await admin.PostAsync("/Admin/Scenes?handler=Up", new() { ["id"] = "2" }, "/Admin/Scenes");
        var overview = await admin.GetAsync("/");
        Assert.True(overview.IndexOf("data-name=\"Morgen\"", StringComparison.Ordinal) < overview.IndexOf("data-name=\"Abend\"", StringComparison.Ordinal));
        Assert.NotEqual(layout, await LayoutAsync(admin));

        // The end of a group: who used it is said before.
        Assert.Contains("Szene „Abend“ gilt dann nicht mehr für sie.", await admin.GetAsync($"/Admin/Devices/Group/{group.Id}"));
        await admin.PostAsync($"/Admin/Devices/Group/{group.Id}?handler=Delete", new(), $"/Admin/Devices/Group/{group.Id}");
        Assert.Equal((0, 4), await app.DbAsync(async db => (await db.Groups.CountAsync(), await db.Devices.CountAsync())));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CommandAsync("/home/scenes/1", null)).StatusCode);
        Assert.Equal(["k2"], Orders(app).SelectMany(o => o.Devices).Select(d => d.DeviceKey));
        await admin.PostAsync("/Admin/Scenes/Edit/1?handler=Delete", new(), "/Admin/Scenes/Edit/1");
        Assert.DoesNotContain("data-name=\"Abend\"", await admin.GetAsync("/"));

        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        foreach (var closed in new[] { "/Admin/Scenes", "/Admin/Scenes/Edit", "/Admin/Devices/Group" }) Assert.NotEqual(HttpStatusCode.OK, (await anna.Http.GetAsync(closed)).StatusCode);

        async Task<string> LayoutAsync(HomeBrowser browser) => JsonDocument.Parse(await browser.Http.GetStringAsync("/home/state")).RootElement.GetProperty("layout").GetString()!;
    }

    [Fact]
    public async Task A_rule_for_a_group_moves_its_devices_and_follows_its_changes()
    {
        await using var app = await HouseAsync();
        var ids = await IdsAsync(app);
        var group = await app.DbAsync(async db =>
        {
            var g = new DeviceGroup { Name = "Ostseite", Devices = await db.Devices.Where(d => d.Key == "k1" || d.Key == "k4").ToListAsync() };
            db.Groups.Add(g);
            await db.SaveChangesAsync();
            return g.Id;
        });
        var admin = await app.SignInAsync();
        var form = RuleForm.Of("Windschutz", RuleLevel.Protection, RuleMode.Active, Wind with { Kinds = [], Groups = [group], When = [Wind.When[0] with { Limit = 10, Release = 5 }] });
        var fields = AutomationTests.Fields(form);
        fields["Input.Groups[0]"] = $"{group}";
        Assert.Contains("name=\"Input.Groups\"", await admin.GetAsync("/Admin/Rules/Edit?template=wind"));
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Rules/Edit", fields)).StatusCode);
        // The air conditioner of the group is no matter of the wind.
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == 1));
        Assert.Equal(["k1"], Orders(app)[0].Devices.Select(d => d.DeviceKey));
        Assert.Contains("<small>Ostseite</small>", await admin.GetAsync("/Admin/Rules"));

        await admin.PostAsync($"/Admin/Devices/Group/{group}", new() { ["Name"] = "Ostseite", ["Members[0]"] = $"{ids["k2"]}" });
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == 2));
        Assert.Equal(["k2"], Orders(app)[1].Devices.Select(d => d.DeviceKey));
        await admin.PostAsync($"/Admin/Devices/Group/{group}?handler=Delete", new(), $"/Admin/Devices/Group/{group}");
        Assert.Contains("Die Regel „Windschutz“ gilt gerade für kein Gerät.", await admin.GetAsync("/Admin/Rules"));
    }

    [Fact]
    public async Task MatOs_shows_the_tiles_and_starts_what_is_urgent()
    {
        await using var app = await HouseAsync();
        var http = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/api/actions/blindsUp", null)).StatusCode);
        Assert.Empty(Orders(app));
        http.DefaultRequestHeaders.Add("X-Api-Key", HomeApp.ApiKey);
        async Task<JsonElement> TileAsync(string key) => JsonDocument.Parse(await http.GetStringAsync("/api/state/" + key)).RootElement;
        Assert.Equal((25, "Nein"), ((await TileAsync("indoor")).GetProperty("value").GetInt32(), (await TileAsync("protection")).GetProperty("value").GetString()));

        var answer = await http.PostAsync("/api/actions/blindsUp", null);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("Alle Jalousien fahren hoch.", await answer.Content.ReadAsStringAsync());
        Assert.Equal(["k1", "k2"], Orders(app).Single().Devices.Select(d => d.DeviceKey).Order());
        Assert.All(await app.EntriesAsync(), e => Assert.Equal((EntrySource.App, "MatOS"), (e.Source, e.Person)));

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/api/actions/pause", null)).StatusCode);
        Assert.InRange((await app.DbAsync(db => db.Settings.SingleAsync())).PausedUntilUtc!.Value, DateTime.UtcNow.AddHours(7.9), DateTime.UtcNow.AddHours(8.1));
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/api/actions/resume", null)).StatusCode);
        Assert.Null((await app.DbAsync(db => db.Settings.SingleAsync())).PausedUntilUtc);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/api/actions/openTheDoor", null)).StatusCode);

        await AddRuleAsync(app, "Windschutz", RuleLevel.Protection, RuleMode.Active, Wind with { When = [Wind.When[0] with { Limit = 5, Release = 4 }] });
        await HomeApp.UntilAsync(async () => (await TileAsync("protection")).GetProperty("value").GetString() == "2 Geräte");
        Assert.Equal("warn", (await TileAsync("protection")).GetProperty("level").GetString());

        // When nothing can move, MatOS hears it.
        await app.DbAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LockedUntilUtc, DateTime.UtcNow.AddHours(1))));
        answer = await http.PostAsync("/api/actions/blindsUp", null);
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        Assert.Contains("Alle Jalousien sind gesperrt.", await answer.Content.ReadAsStringAsync());
    }
}
