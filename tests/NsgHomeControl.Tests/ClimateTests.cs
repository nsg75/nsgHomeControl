using System.Net;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Demo;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;
using static NsgHomeControl.Tests.AutomationTests;

namespace NsgHomeControl.Tests;

/// <summary>The rules for air conditioners as a calculation.</summary>
public class ClimateRuleTests
{
    private static readonly DeviceFeatures Air = new()
    {
        Power = true, Modes = [AcMode.Auto, AcMode.Cool, AcMode.Heat, AcMode.Dry], Target = new TemperatureRange(17, 30), Fans = [FanLevel.Auto, FanLevel.Quiet],
    };

    private static Bench House(int indoor = 27, bool on = false) => new()
    {
        Device = new RuleDevice(4, "Klimaanlage", DeviceKind.AirConditioner, Air, new DeviceState { On = on, Mode = AcMode.Cool, Target = 21, Fan = FanLevel.Quiet }) { Indoor = indoor },
    };

    private static Goal Cooling(int target = 24) => new((int?)null) { On = true, Mode = AcMode.Cool, Target = target };

    [Fact]
    public void It_cools_when_it_stays_warm_in_the_shade_and_switches_off_in_the_end()
    {
        var b = House().With("cool").Run(20);
        Assert.Empty(b.Sent);
        Assert.Equal("„Erst beschatten, dann kühlen“ beginnt gegen " + NsgHomeControl.Web.Infrastructure.Ui.Moment(Bench.At(12, 20)) + ", wenn es so bleibt.", b.Decision.Why);
        b.Run(1);
        Assert.Equal((Bench.At(12, 20), Cooling()), b.Sent.Single());
        Assert.Equal("Kühlt auf 24 °C, weil es im Raum 27 °C warm ist und es draußen 28 °C warm ist.", b.Decision.Why);
        Assert.Equal("Würde auf 24 °C kühlen, weil es im Raum 27 °C warm ist und es draußen 28 °C warm ist.", b.Decision.Would);

        // At 24 °C it goes on by itself, the evening ends it.
        b.Device = b.Device with { Indoor = 24 };
        Assert.Single(b.RunTo(Bench.At(22, 0)).Sent);
        b.RunTo(Bench.At(23, 0));
        Assert.Equal((Bench.At(22, 0), Goal.Off), b.Sent[1]);
        Assert.Equal("Aus, weil keine Regel etwas anderes verlangt.", b.Decision.Why);
        Assert.Equal(2, b.RunTo(Bench.At(7, 0, 16)).Sent.Count);
    }

    [Fact]
    public void It_waits_for_the_shade_but_not_once_it_runs()
    {
        var b = House().With("cool");
        b.Device = b.Device with { Coming = ["Jalousie Küche"] };
        b.Run(60);
        Assert.Empty(b.Sent);
        Assert.Equal("„Erst beschatten, dann kühlen“ wartet auf Schatten: Jalousie Küche soll zuerst herunter.", b.Decision.Why);
        b.Device = b.Device with { Coming = [] };
        Assert.Single(b.Run(21).Sent);
        b.Device = b.Device with { Coming = ["Jalousie Küche"] };
        Assert.Single(b.Run(60).Sent);

        // A rule that observes waits for what the observing rules would do.
        var watching = House().With("cool", mode: RuleMode.Observe);
        watching.Device = watching.Device with { WouldCome = ["Jalousie Küche"] };
        Assert.Empty(watching.Run(60).Sent);
    }

    [Fact]
    public void A_cool_room_and_a_cool_day_need_no_cooling()
    {
        Assert.Empty(House(indoor: 25).With("cool").Run(120).Sent);
        var evening = House().With("cool");
        evening.Temperature = 20;
        Assert.Empty(evening.Run(120).Sent);
        var unknown = House().With("cool");
        unknown.Device = unknown.Device with { Indoor = null };
        Assert.Empty(unknown.Run(120).Sent);
    }

    [Fact]
    public void It_says_that_it_ends_soon_when_nothing_asks_for_it_any_more()
    {
        var b = House().With("cool").Run(30);
        b.Temperature = 15;
        b.Device = b.Device with { Indoor = 22 };
        b.Run(10);
        Assert.Equal($"Kühlt auf 24 °C, weil „Erst beschatten, dann kühlen“ erst um {NsgHomeControl.Web.Infrastructure.Ui.Moment(Bench.At(12, 45))} endet.", b.Decision.Why);
        Assert.Equal((Bench.At(12, 45), Goal.Off), b.Run(10).Sent[1]);
    }

    [Fact]
    public void Without_weather_for_long_it_stops_but_the_room_alone_needs_no_weather()
    {
        var b = House().With("cool").Run(30);
        (b.Temperature, b.Blind) = (null, true);
        Assert.Equal([true, false], b.Run(20).Sent.Select(s => s.Goal.On));

        var alone = House().With("cool", s => s with { When = [s.When[0]] });
        (alone.Temperature, alone.Blind) = (null, true);
        Assert.Single(alone.Run(60).Sent);
    }

    [Fact]
    public void A_hand_wins_for_four_hours_and_the_rule_still_switches_off()
    {
        // Colder by hand: the rule leaves it alone and comes back later.
        var b = House().With("cool").RunTo(Bench.At(13, 0));
        b.Memory.HandAt = b.Now;
        b.Device = b.Device with { State = b.Device.State with { Target = 20 } };
        b.RunTo(Bench.At(15, 0)).Temperature = 18;
        b.RunTo(Bench.At(17, 0));
        Assert.Single(b.Sent);
        b.RunTo(Bench.At(17, 5));
        Assert.Equal(Goal.Off, b.Sent[^1].Goal);

        // Switched off by hand and on again later: that is no longer the work of the rule.
        b = House().With("cool").RunTo(Bench.At(13, 0));
        b.Memory.HandAt = b.Now;
        b.Device = b.Device with { State = b.Device.State with { On = false } };
        b.Run(5).Device = b.Device with { State = b.Device.State with { On = true } };
        b.Memory.HandAt = b.Now;
        b.Temperature = 18;
        b.RunTo(Bench.At(20, 0));
        Assert.Single(b.Sent);
        Assert.True(b.Device.State.On);
    }

    [Fact]
    public void Afterwards_it_can_be_as_before()
    {
        var b = House(on: true).With("cool", s => s with { Back = BackTo.Before }).RunTo(Bench.At(23, 0));
        Assert.Equal([Cooling(), new Goal((int?)null) { On = true, Mode = AcMode.Cool, Target = 21, Fan = FanLevel.Quiet }], b.Sent.Select(s => s.Goal));
        Assert.Equal([true, false], House().With("cool", s => s with { Back = BackTo.Before }).RunTo(Bench.At(23, 0)).Sent.Select(s => s.Goal.On));
    }

    [Fact]
    public void Heating_starts_when_it_is_chilly()
    {
        RuleSpec Heat(RuleSpec s) => s with
        {
            When = [new() { Kind = ConditionKind.Chilly, Must = true, Limit = 18, Release = 20 }], After = 0, Release = 0, Kinds = [DeviceKind.AirConditioner],
            Climate = new ClimateGoal(ClimateAct.On) { Mode = AcMode.Heat, Target = 40, Fan = FanLevel.High },
        };
        var b = House(indoor: 19).With("ac-own", Heat).Run(5);
        Assert.Empty(b.Sent);
        b.Device = b.Device with { Indoor = 18 };
        // What the device cannot do is left out or limited.
        Assert.Equal(new Goal((int?)null) { On = true, Mode = AcMode.Heat, Target = 30 }, b.Run(1).Sent.Single().Goal);
        b.Device = b.Device with { Indoor = 20 };
        Assert.Single(b.Run(5).Sent);
        b.Device = b.Device with { Indoor = 21 };
        Assert.Equal(Goal.Off, b.Run(1).Sent[1].Goal);

        var coolOnly = House(indoor: 15);
        coolOnly.Device = coolOnly.Device with { Can = Air with { Modes = [AcMode.Cool] } };
        Assert.Empty(coolOnly.With("ac-own", Heat).Run(30).Sent);
    }

    [Fact]
    public void Whoever_forgets_it_is_told_and_on_request_it_goes_off()
    {
        var b = House(on: true).With("ac-forgotten").RunTo(Bench.At(17, 59));
        Assert.False(b.Judged.Single().Began);
        b.RunTo(Bench.At(18, 1));
        Assert.Equal("läuft seit 6 Std.", b.Judged.Single().Brief);
        Assert.True(b.Judged.Single().Began);
        Assert.False(b.Run(1).Judged.Single().Began);
        Assert.Empty(b.Sent);

        b = House(on: true).With("ac-forgotten", s => s with { Climate = new ClimateGoal(ClimateAct.Off) }).RunTo(Bench.At(23, 0));
        Assert.Equal((Bench.At(18, 0), Goal.Off), b.Sent.Single());
        // Switched on again it has six hours again.
        b.Memory.HandAt = b.Now;
        b.Device = b.Device with { State = b.Device.State with { On = true } };
        Assert.Single(b.RunTo(Bench.At(4, 55, 16)).Sent);
        Assert.Equal(2, b.RunTo(Bench.At(5, 5, 16)).Sent.Count);
    }

    [Fact]
    public void Rules_for_blinds_and_for_the_climate_stay_apart()
    {
        var b = House().With("wind", s => s with { Devices = [4] }).With("sun", s => s with { Devices = [4], Kinds = [DeviceKind.AirConditioner] });
        b.Gust = 90;
        Assert.Empty(b.Run(60).Sent);
        var blind = new Bench().With("wind").With("cool", s => s with { Devices = [1], Kinds = [DeviceKind.Blind] });
        blind.Device = blind.Device with { Indoor = 30 };
        Assert.Empty(blind.Run(60).Sent);
    }

    [Fact]
    public void A_lock_and_a_pause_hold_for_the_climate_too()
    {
        var b = House();
        b.Device = b.Device with { LockedUntil = Bench.At(14, 0) };
        b.With("cool").RunTo(Bench.At(14, 0));
        Assert.Empty(b.Sent);
        Assert.EndsWith("nsgHomeControl schaltet nichts.", b.Decision.Why);
        b.PausedUntil = Bench.At(16, 0);
        Assert.Empty(b.RunTo(Bench.At(16, 0)).Sent);
        Assert.Single(b.Run(1).Sent);
    }

    [Fact]
    public void Shade_is_only_awaited_while_it_can_come()
    {
        bool Coming(Bench b) => RuleEngine.IsComing(b.Device, b.Judged, b.Decision, b.Memory.Real);
        // The ten minutes before it starts count already.
        var b = new Bench().With("wind").With("sun").Run(5);
        Assert.True(Coming(b));
        b.Run(10);
        Assert.Equal(100, b.Position);
        Assert.False(Coming(b));

        b.Gust = 60;
        Assert.False(Coming(b.Run(1)));
        b.Gust = 30;
        Assert.False(Coming(b.Run(5)));

        var stuck = new Bench { Obeys = false }.With("wind").With("sun").Run(12);
        Assert.True(Coming(stuck));
        Assert.False(Coming(stuck.Run(60)));

        var door = new Bench();
        door.Device = door.Device with { NeverDown = true };
        Assert.False(Coming(door.With("wind").With("sun").Run(30)));
        var hand = new Bench().With("wind").With("sun");
        hand.Hand(0);
        Assert.False(Coming(hand.Run(30)));
        Assert.False(Coming(new Bench().With("sun").Run(30)));
        Assert.False(Coming(new Bench { Sunny = false }.With("wind").With("sun").Run(30)));
    }

    [Fact]
    public void A_blind_may_ask_how_warm_the_room_is()
    {
        var b = new Bench().With("wind").With("sun", s => s with { When = [new() { Kind = ConditionKind.Indoor, Must = true, Limit = 25, Release = 23 }] });
        Assert.Empty(b.Run(30).Sent);
        b.Device = b.Device with { Indoor = 25 };
        Assert.Equal(100, b.Run(11).Position);
        Assert.Equal("Unten, weil es im Raum 25 °C warm ist.", b.Decision.Why);
    }
}

/// <summary>The same in the running app, and its pages.</summary>
public class ClimateTests
{
    private static readonly DeviceFeatures Air = new() { Power = true, Modes = [AcMode.Cool, AcMode.Dry], Target = new TemperatureRange(17, 30), Fans = [FanLevel.Auto] };

    /// <summary>The room warm from 26 °C on, at once and at any time.</summary>
    private static readonly RuleSpec Cool = RuleTemplates.All.Single(t => t.Id == "cool").Spec with { After = 0, Release = 0, From = null, To = null };

    private static readonly RuleSpec Warm = new() { When = [new() { Kind = ConditionKind.Temperature, Must = true, Limit = 20, Release = 18 }], Position = 70, Kinds = [DeviceKind.Shutter] };

    /// <summary>A room with the shutter and an air conditioner.</summary>
    private static async Task<HomeApp> HouseAsync(bool on = false, bool room = true)
    {
        var app = new HomeApp();
        app.Vendor.Devices = [.. app.Vendor.Devices.Select(d => d.Key == "k3" ? d with { State = new DeviceState { Position = 0 } } : d),
            new("k4", "Bad Klima", DeviceKind.AirConditioner, "AC", Air, new DeviceState { On = on, Mode = AcMode.Cool, Target = 21, Fan = FanLevel.Auto, Indoor = 27 }, true)];
        await SettleAsync(app, Weather(temperature: 28));
        if (room)
        {
            await app.DbAsync(async db =>
            {
                var bath = new Room { PlaceId = 1, Name = "Bad" };
                db.Rooms.Add(bath);
                await db.SaveChangesAsync();
                return await db.Devices.Where(d => d.Key == "k3" || d.Key == "k4").ExecuteUpdateAsync(s => s.SetProperty(d => d.RoomId, bath.Id));
            });
        }

        return app;
    }

    private static async Task DoneAsync(HomeApp app, int order, string key, DeviceState state)
    {
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count > order));
        app.Vendor.Say(new StateReading(key, state, true), new OrderEnded(Orders(app)[order].Id, null));
    }

    [Fact]
    public async Task First_the_shade_then_the_cooling()
    {
        await using var app = await HouseAsync();
        // Both at once: the shutter goes first, the air conditioner waits for it.
        await app.DbAsync(async db =>
        {
            db.Rules.Add(new Rule { Name = "Hitze", Level = RuleLevel.Comfort, Mode = RuleMode.Active, Spec = HomeJson.Write(Warm) });
            return await db.SaveChangesAsync();
        });
        await AddRuleAsync(app, "Kühlen", RuleLevel.Comfort, RuleMode.Active, Cool);
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == 1));
        Assert.Equal("k3", Orders(app)[0].Devices.Single().DeviceKey);
        var admin = await app.SignInAsync();
        var air = await app.DeviceAsync("k4");
        await HomeApp.UntilAsync(async () => (await admin.StateAsync(air.Id)).TryGetProperty("why", out var why) && why.GetString() == "„Kühlen“ wartet auf Schatten: Bad Fenster soll zuerst herunter.");

        await DoneAsync(app, 0, "k3", new DeviceState { Position = 70 });
        await HomeApp.UntilAsync(() => Task.FromResult(Orders(app).Count == 2));
        Assert.Equal(new DeviceOrder("k4", new DeviceCommand { On = true, Mode = AcMode.Cool, Target = 24 }), Orders(app)[1].Devices.Single());
        await DoneAsync(app, 1, "k4", new DeviceState { On = true, Mode = AcMode.Cool, Target = 24, Fan = FanLevel.Auto, Indoor = 27 });
        await HomeApp.UntilAsync(async () => (await admin.StateAsync(air.Id)).GetProperty("status").GetString() == "Kühlt auf 24 °C");
        var line = (await app.EntriesAsync()).Single(e => e.Rule == "Kühlen");
        Assert.Equal(("Bad Klima", "Ein, Kühlen, 24 °C", "Raum 27 °C, draußen 28 °C"), (line.Subject, line.Text, line.Reason));

        // Somebody with the remote control.
        app.Vendor.Say(new StateReading("k4", new DeviceState { On = true, Mode = AcMode.Cool, Target = 19, Fan = FanLevel.Auto, Indoor = 26 }, true));
        await admin.PostAsync("/Admin/Rules/Edit/2?handler=Delete", new(), "/Admin/Rules/Edit/2");
        await HomeApp.UntilAsync(async () => await app.DbAsync(db => db.Rules.CountAsync()) == 1);
    }

    [Fact]
    public async Task An_observing_rule_says_what_it_would_do()
    {
        await using var app = await HouseAsync(room: false);
        await AddRuleAsync(app, "Kühlen", RuleLevel.Comfort, RuleMode.Observe, Cool);
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).Count == 1);
        Assert.Equal((EntryOutcome.Observed, "Ein, Kühlen, 24 °C"), ((await app.EntriesAsync())[0].Outcome, (await app.EntriesAsync())[0].Text));
        Assert.Empty(Orders(app));
        var admin = await app.SignInAsync();
        Assert.Equal("Würde auf 24 °C kühlen, weil es im Raum 27 °C warm ist und es draußen 28 °C warm ist.", (await admin.StateAsync((await app.DeviceAsync("k4")).Id)).GetProperty("observed").GetString());
        Assert.Contains("Bad Klima: Im selben Raum fährt keine passende Regel eine Jalousie", await admin.GetAsync("/Admin/Rules"));
    }

    [Fact]
    public async Task A_forgotten_air_conditioner_is_told_once_and_resolved_when_it_is_off()
    {
        await using var app = await HouseAsync(on: true);
        var spec = RuleTemplates.All.Single(t => t.Id == "ac-forgotten").Spec;
        await AddRuleAsync(app, "Klima vergessen", RuleLevel.Comfort, RuleMode.Active, spec with { When = [spec.When[0] with { Limit = 0 }] });
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Count == 1));
        Assert.Equal(("Klima vergessen", "Bad Klima: läuft seit 0 Std."), (app.MatOs.Calls[0].Body.GetProperty("title").GetString(), app.MatOs.Calls[0].Body.GetProperty("text").GetString()));
        Assert.Equal((EntryOutcome.Note, "Nachricht an die Administratoren"), ((await app.EntriesAsync()).Single().Outcome, (await app.EntriesAsync()).Single().Text));
        Assert.Empty(Orders(app));
        app.Vendor.Say(new StateReading("k4", new DeviceState { On = false, Indoor = 25 }, true));
        await HomeApp.UntilAsync(() => Task.FromResult(app.MatOs.Calls.Count == 2));
        Assert.Equal(("/api/notify/resolve", "nsghomecontrol-note-1"), (app.MatOs.Calls[1].Path, app.MatOs.Calls[1].Body.GetProperty("key").GetString()));
    }

    [Fact]
    public async Task The_pages_know_the_air_conditioner()
    {
        await using var app = await HouseAsync();
        var admin = await app.SignInAsync();
        Assert.Contains("Erst beschatten, dann kühlen", await admin.GetAsync("/Admin/Rules"));
        foreach (var template in RuleTemplates.All.Where(t => t.Spec.IsClimate && t.Id != "ac-own"))
        {
            var page = await admin.GetAsync($"/Admin/Rules/Edit?template={template.Id}");
            Assert.Contains("Alle Klimaanlagen", page);
            Assert.Contains("Für die Klimaanlage gibt es keinen Rückblick", page);
            Assert.DoesNotContain("Alle Rollläden", page);
            Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Rules/Edit", Fields(RuleForm.Of(template.Name, template.Level, RuleMode.Observe, template.Spec)))).StatusCode);
            var saved = (await app.DbAsync(db => db.Rules.OrderBy(r => r.Id).LastAsync())).Read();
            Assert.Equal(HomeJson.Write(template.Spec), HomeJson.Write(saved.Spec));
        }

        var list = await admin.GetAsync("/Admin/Rules");
        Assert.Contains("Raum ab 26 °C und Raum beschattet und draußen ab 24 °C → auf 24 °C kühlen", list);
        Assert.Contains("läuft seit 6 Std. → Nachricht", list);
        Assert.Contains("Alle Klimaanlagen", list);

        // What makes no sense is refused or left out.
        var wrong = RuleForm.Of("Heizen", RuleLevel.Protection, RuleMode.Active, new RuleSpec
        {
            When = [new() { Kind = ConditionKind.Chilly, Must = true, Limit = 20, Release = 18 }], Climate = new ClimateGoal(ClimateAct.On) { Mode = AcMode.Heat }, Kinds = [DeviceKind.AirConditioner],
        });
        var answer = WebUtility.HtmlDecode(await (await admin.PostAsync("/Admin/Rules/Edit", Fields(wrong))).Content.ReadAsStringAsync());
        Assert.Contains("Zu kühl im Raum: „Vorbei über“ darf nicht niedriger sein als „bis“.", answer);
        Assert.Contains("Bitte trag eine Zieltemperatur ein.", answer);
        (wrong.Target, wrong.When[1].Release) = (21, 22);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Rules/Edit", Fields(wrong))).StatusCode);
        Assert.Equal(RuleLevel.Comfort, (await app.DbAsync(db => db.Rules.OrderBy(r => r.Id).LastAsync())).Level);
        Assert.Contains("Bad Klima kennt die Betriebsart „Heizen“ nicht.", await admin.GetAsync("/Admin/Rules"));

        // A lock holds for the remote page, too.
        var id = (await app.DeviceAsync("k4")).Id;
        Assert.DoesNotContain("Windgrenzwert", await admin.GetAsync($"/Admin/Devices/Edit/{id}"));
        await admin.PostAsync($"/Admin/Devices/Edit/{id}", new() { ["LockHours"] = "2", ["RoomId"] = "1", ["WindLimit"] = "50" });
        Assert.Null((await app.DeviceAsync("k4")).WindLimit);
        await HomeApp.UntilAsync(async () => (await admin.CommandAsync($"/home/devices/{id}", new { on = true })).StatusCode == HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_demo_room_cools_down_and_warms_up_again()
    {
        await using var demo = new DemoConnector(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await demo.ConnectAsync(limit.Token);
        await demo.ExecuteAsync(new Order("1", [new("demo-4", new DeviceCommand { On = true, Mode = AcMode.Cool, Target = 24 })]), limit.Token);
        var off = false;
        await foreach (var reading in demo.ReadAsync(limit.Token))
        {
            if (reading is not StateReading { DeviceKey: "demo-4", State: var state }) continue;
            if (!off && state.Indoor == 24)
            {
                off = true;
                await demo.ExecuteAsync(new Order("2", [new("demo-4", new DeviceCommand { On = false })]), limit.Token);
            }

            if (off && state is { On: false, Indoor: 27 }) return;
        }
    }
}
