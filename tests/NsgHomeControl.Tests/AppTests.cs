using System.Net;
using System.Text.Json;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Platform;

namespace NsgHomeControl.Tests;

public class AccessTests
{
    private static readonly string[] AdminPages = ["/Admin/Devices", "/Admin/Systems", "/Admin/Systems/Edit?type=fake", "/Admin/Places", "/Admin/Places/Edit", "/Admin/Rules", "/Admin/Rules/Edit", "/Admin/Rules/Edit?template=wind", "/Admin/Scenes", "/Admin/Scenes/Edit", "/Admin/Devices/Group", "/Admin/Settings", "/Admin/Users", "/Admin/Connections"];

    [Fact]
    public async Task Nobody_gets_in_without_signing_in()
    {
        await using var app = new HomeApp();
        var http = app.CreateClient(new() { AllowAutoRedirect = false });
        foreach (var page in AdminPages.Append("/").Append("/History").Append("/?handler=Top"))
        {
            var answer = await http.GetAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Contains("/Account/Login", answer.Headers.Location!.ToString());
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/home/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/home/devices/1", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync("/home/blinds/up", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public async Task The_household_operates_but_sets_nothing_up()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        foreach (var page in AdminPages)
            Assert.Contains("/AccessDenied", (await anna.Http.GetAsync(page)).Headers.Location!.ToString());

        var home = await anna.GetAsync("/");
        Assert.Contains("Büro Tür", home);
        Assert.DoesNotContain("/Admin/", home);
        var device = await app.DeviceAsync("k1");
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/devices/{device.Id}", new { position = 0 })).StatusCode);
    }

    [Fact]
    public async Task Every_page_opens_for_an_administrator()
    {
        await using var app = new HomeApp { Alerts = """{"alerts":[{"id":1,"status":"actual","severity":"severe","headline_de":"Amtliche WARNUNG vor STURM","description_de":"Text"}]}""" };
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Places/Edit", new() { ["Name"] = "Zuhause", ["Latitude"] = "52.5163", ["Longitude"] = "13.3777" })).StatusCode);
        var place = await app.DbAsync(db => db.Places.SingleAsync());
        Assert.Equal((52.52, 13.38), (place.Latitude, place.Longitude));

        foreach (var page in AdminPages.Concat(["/", "/History", "/History?Device=1&Source=App&Day=2026-12-28", "/History?Source=Quatsch", "/Admin/Devices/Edit/1", "/Admin/Systems/Edit/1", "/Admin/Places/Edit/1"]))
            await admin.GetAsync(page);
        var home = await admin.GetAsync("/");
        Assert.Contains("Amtliche WARNUNG vor STURM", home);
        Assert.Contains("31 km/h", home);
        Assert.Contains("8 °C", home);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Http.GetAsync("/Admin/Devices/Edit/99")).StatusCode);
        var found = await (await admin.PostAsync("/Admin/Places/Edit?handler=Search", new() { ["Search"] = "Muster" }, "/Admin/Places/Edit")).Content.ReadAsStringAsync();
        Assert.Contains("Musterstadt", found);
        // Saving from the page with the hits must save, not search again.
        Assert.Contains("action=\"/Admin/Places/Edit\"", found);
    }

    [Fact]
    public async Task Another_role_ends_the_sessions_of_the_person()
    {
        await using var app = new HomeApp();
        var id = await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        var admin = await app.SignInAsync();
        await admin.PostAsync("/Admin/Users", new() { ["id"] = id.ToString(), ["role"] = Roles.Admin });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anna.Http.GetAsync("/home/state")).StatusCode);
        anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        await anna.GetAsync("/Admin/Users");

        // Neither oneself nor the local way in.
        await anna.PostAsync("/Admin/Users", new() { ["id"] = id.ToString(), ["role"] = Roles.User });
        var local = await app.DbAsync(db => db.Users.SingleAsync(u => u.UserName == "admin"));
        await anna.PostAsync("/Admin/Users", new() { ["id"] = local.Id.ToString(), ["role"] = Roles.User });
        Assert.All(await app.DbAsync(db => db.Users.ToListAsync()), u => Assert.Equal(Roles.Admin, u.Role));
    }
}

public class OperatingTests
{
    [Fact]
    public async Task A_command_goes_out_and_ends_in_the_history()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        var device = await app.DeviceAsync("k1");
        await anna.CommandAsync($"/home/devices/{device.Id}", new { position = 60, slats = 30 });

        var order = Assert.Single(app.Vendor.Orders);
        Assert.Equal(new DeviceOrder("k1", new DeviceCommand { Position = 60, Slats = 30 }), Assert.Single(order.Devices));
        Assert.True((await anna.StateAsync(device.Id)).GetProperty("busy").GetBoolean());
        Assert.Equal(EntryOutcome.Sent, (await app.EntriesAsync()).Single().Outcome);

        app.Vendor.Say(new StateReading("k1", new DeviceState { Position = 60, Slats = 30 }, true), new OrderEnded(order.Id, null));
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).Single().Outcome == EntryOutcome.Done);
        var now = await anna.StateAsync(device.Id);
        Assert.False(now.GetProperty("busy").GetBoolean());
        Assert.Equal("60 % unten, Lamellen 30 %", now.GetProperty("status").GetString());

        // Who it was, only administrators see.
        var line = (await app.EntriesAsync()).Single();
        Assert.Equal(("Büro Tür", "Auf 60 %, Lamellen 30 %", "Anna Beispiel"), (line.Subject, line.Text, line.Person));
        Assert.Contains("(Anna Beispiel)", await (await app.SignInAsync()).GetAsync("/History"));
        Assert.DoesNotContain("(Anna Beispiel)", await anna.GetAsync("/History"));
    }

    [Fact]
    public async Task Without_a_word_from_the_motor_the_page_shows_where_it_was_sent()
    {
        var app = new HomeApp();
        await app.AddSystemAsync();
        var host = app.Services.GetRequiredService<SystemHost>();
        var admin = await app.SignInAsync();
        var shutter = await app.DeviceAsync("k3");
        async Task<string?> StatusAsync() => (await admin.StateAsync(shutter.Id)).GetProperty("status").GetString();
        async Task EndAsync(string? problem, bool unsure)
        {
            app.Vendor.Say(new StateReading("k3", new DeviceState(), true), new OrderEnded(app.Vendor.Orders[^1].Id, problem, unsure), new StateReading("k3", new DeviceState(), true));
            await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).All(e => e.Outcome != EntryOutcome.Sent));
        }

        Assert.Equal("Position unbekannt", await StatusAsync());
        await host.SendAsync([shutter.Id], new DeviceCommand { Position = 50 }, Origin.Of(null), default);
        await EndAsync(null, false);
        Assert.Equal("Vermutlich 50 % unten", await StatusAsync());
        // Not confirmed, but most likely done.
        await host.SendAsync([shutter.Id], new DeviceCommand { Position = 70 }, Origin.Of(null), default);
        await EndAsync("Nicht gemeldet.", true);
        Assert.Equal("Vermutlich 70 % unten", await StatusAsync());
        Assert.False((await admin.StateAsync(shutter.Id)).GetProperty("busy").GetBoolean());
        Assert.Equal([EntryOutcome.Done, EntryOutcome.Unknown], (await app.EntriesAsync()).Select(e => e.Outcome));
        Assert.Contains("die zuletzt gesendete", await admin.GetAsync($"/Admin/Devices/Edit/{shutter.Id}"));
        // Stopped by a hand at the wall: it stands anywhere.
        await host.SendAsync([shutter.Id], new DeviceCommand { Position = 0 }, Origin.Of(null), default);
        await EndAsync("Abgebrochen.", false);
        Assert.Equal("Position unbekannt", await StatusAsync());
        await host.SendAsync([shutter.Id], new DeviceCommand { Position = 30 }, Origin.Of(null), default);
        await EndAsync(null, false);

        // It is still there after a restart, and what the motor says then is no hand.
        app.Vendor.Devices[2] = app.Vendor.Devices[2] with { State = new DeviceState { MyPosition = 60 } };
        await using var again = await app.RestartAsync();
        await again.PhaseAsync(1, SystemPhase.Online);
        admin = await again.SignInAsync();
        Assert.Equal("Vermutlich 30 % unten", await StatusAsync());
        again.Vendor.Say(new StateReading("k3", new DeviceState { Position = 40, MyPosition = 60 }, true));
        await HomeApp.UntilAsync(async () => await StatusAsync() == "40 % unten");
        Assert.DoesNotContain(await again.EntriesAsync(), e => e.Source == EntrySource.Outside);
        // From now on it is.
        again.Vendor.Say(new StateReading("k3", new DeviceState { Position = 90, MyPosition = 60 }, true));
        await HomeApp.UntilAsync(async () => (await again.EntriesAsync()).Any(e => e.Source == EntrySource.Outside));
    }

    [Fact]
    public async Task Turning_the_slats_on_the_way_keeps_the_height()
    {
        var app = new HomeApp();
        app.Vendor.Devices[0] = app.Vendor.Devices[0] with { Features = FakeVendor.BlindFeatures with { My = true }, State = new DeviceState { MyPosition = 100, MySlats = 50 } };
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        var blind = await app.DeviceAsync("k1");
        async Task<(string?, string?)> CardAsync()
        {
            var card = await admin.StateAsync(blind.Id);
            return (card.GetProperty("status").GetString(), card.TryGetProperty("note", out var note) ? note.GetString() : null);
        }

        async Task SendAsync(object command) => Assert.Equal(HttpStatusCode.NoContent, (await admin.CommandAsync($"/home/devices/{blind.Id}", command)).StatusCode);
        async Task EndAsync()
        {
            app.Vendor.Say(new OrderEnded(app.Vendor.Orders[^1].Id, null));
            await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).All(e => e.Outcome != EntryOutcome.Sent));
        }

        Assert.Equal(("Position unbekannt", "Das Gerät hat seine Höhe nicht gemeldet. Nach der nächsten Fahrt steht sie hier."), await CardAsync());
        await SendAsync(new { my = true });
        Assert.Equal(("Unterwegs", "Fährt zur my-Position …"), await CardAsync());
        await SendAsync(new { slats = 100 });
        Assert.Equal(("Unterwegs", "Fährt ganz herunter …"), await CardAsync());
        await SendAsync(new { slats = 30 });
        Assert.Equal(new DeviceCommand { Position = 100, Slats = 30 }, app.Vendor.Orders[^1].Devices.Single().Command);
        await EndAsync();
        Assert.Equal(("Vermutlich unten, Lamellen 30 %", null), await CardAsync());
        await SendAsync(new { slats = 60 });
        await SendAsync(new { slats = 70 });
        Assert.Equal(("Vermutlich unten, Lamellen 30 %", "Dreht die Lamellen …"), await CardAsync());
        await EndAsync();
        Assert.Equal(("Vermutlich unten, Lamellen 70 %", null), await CardAsync());

        // On its way up there are no slats to turn.
        await SendAsync(new { position = 0 });
        var refused = await admin.CommandAsync($"/home/devices/{blind.Id}", new { slats = 10 });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("fährt gerade hoch", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("problem").GetString());
        // Stopped on the way nobody knows where it is, also after a restart.
        await SendAsync(new { stop = true });
        await EndAsync();
        Assert.Equal("Position unbekannt", (await CardAsync()).Item1);
        await using var again = await app.RestartAsync();
        await again.PhaseAsync(1, SystemPhase.Online);
        admin = await again.SignInAsync();
        Assert.Equal("Position unbekannt", (await CardAsync()).Item1);
    }

    [Fact]
    public async Task Everyone_drives_to_the_my_position_and_an_administrator_sets_it()
    {
        await using var app = new HomeApp();
        app.Vendor.Devices[0] = app.Vendor.Devices[0] with
        {
            Features = FakeVendor.BlindFeatures with { My = true, SetMy = true, SetMySlats = true }, State = new DeviceState { Position = 45, Slats = 20, MyPosition = 60, MySlats = 40 },
        };
        await app.AddSystemAsync();
        await app.AddUserAsync();
        var anna = await app.SignInAsync("anna", HomeApp.UserPassword);
        var (blind, other) = (await app.DeviceAsync("k1"), await app.DeviceAsync("k2"));
        Assert.Equal("60 % unten, Lamellen 40 %", (await anna.StateAsync(blind.Id)).GetProperty("my").GetString());
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(await anna.GetAsync("/"), "my-Position anfahren"));
        Assert.Equal(HttpStatusCode.NoContent, (await anna.CommandAsync($"/home/devices/{blind.Id}", new { my = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anna.CommandAsync($"/home/devices/{other.Id}", new { my = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anna.CommandAsync($"/home/devices/{blind.Id}", new { myPosition = 10 })).StatusCode);
        Assert.Equal(new DeviceCommand { My = true }, Assert.Single(app.Vendor.Orders).Devices.Single().Command);
        app.Vendor.Say(new OrderEnded(app.Vendor.Orders[0].Id, null));

        var page = $"/Admin/Devices/Edit/{blind.Id}";
        var admin = await app.SignInAsync();
        var form = await admin.GetAsync(page);
        // The form starts with where it stands right now.
        Assert.Contains("name=\"myPosition\" value=\"45\"", form);
        Assert.Contains("name=\"mySlats\" value=\"20\"", form);
        Assert.DoesNotContain("name=\"myPosition\"", await admin.GetAsync($"/Admin/Devices/Edit/{other.Id}"));
        await admin.PostAsync(page + "?handler=My", new() { ["myPosition"] = "", ["mySlats"] = "20" }, page);
        Assert.Contains("trag die Höhe ein", await admin.GetAsync(page));
        await admin.PostAsync(page + "?handler=My", new() { ["myPosition"] = "45", ["mySlats"] = "20" }, page);
        Assert.Equal(new DeviceCommand { MyPosition = 45, MySlats = 20 }, app.Vendor.Orders[^1].Devices.Single().Command);
        app.Vendor.Say(new OrderEnded(app.Vendor.Orders[^1].Id, null));
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).All(e => e.Outcome == EntryOutcome.Done));
        Assert.Equal(["my-Position", "my-Position neu festgelegt: 45 % unten, Lamellen 20 %"], (await app.EntriesAsync()).Select(e => e.Text));
        Assert.Equal("45 % unten, Lamellen 20 %", (await admin.StateAsync(blind.Id)).GetProperty("my").GetString());
    }

    [Fact]
    public async Task What_makes_no_sense_never_leaves_the_house()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        var (blind, shutter) = (await app.DeviceAsync("k1"), await app.DeviceAsync("k3"));
        foreach (var (id, command) in new (int, object?)[] { (blind.Id, new { position = 101 }), (blind.Id, new { on = true }), (blind.Id, new { }), (blind.Id, null),
                     (blind.Id, new { mode = "Quatsch" }), (shutter.Id, new { slats = 10 }), (999, new { position = 0 }) })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.CommandAsync($"/home/devices/{id}", command)).StatusCode);
        // A foreign page cannot send commands with somebody's sign-in.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.CommandAsync($"/home/devices/{blind.Id}", new { position = 0 }, token: false)).StatusCode);
        Assert.Empty(app.Vendor.Orders);
        Assert.Empty(await app.EntriesAsync());
    }

    [Fact]
    public async Task All_blinds_up_is_one_order_without_the_shutter()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        // Also a hidden one: it is in the wind as well.
        await app.DbAsync(db => db.Devices.Where(d => d.Key == "k2").ExecuteUpdateAsync(s => s.SetProperty(d => d.Hidden, true)));
        var admin = await app.SignInAsync();
        await admin.CommandAsync("/home/blinds/up", null);
        Assert.Equal(["k1", "k2"], app.Vendor.Orders.Single().Devices.Select(d => d.DeviceKey).Order());
        Assert.All(app.Vendor.Orders.Single().Devices, d => Assert.Equal(new DeviceCommand { Position = 0 }, d.Command));
    }

    [Fact]
    public async Task A_newer_command_replaces_the_one_before()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var host = app.Services.GetRequiredService<SystemHost>();
        var device = await app.DeviceAsync("k1");
        await host.SendAsync([device.Id], new DeviceCommand { Position = 0 }, Origin.Of(null), default);
        await host.SendAsync([device.Id], new DeviceCommand { Stop = true }, Origin.Of(null), default);
        var (first, second) = (app.Vendor.Orders[0], app.Vendor.Orders[1]);
        app.Vendor.Say(new OrderEnded(first.Id, "Abgebrochen"), new OrderEnded(second.Id, null));
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync())[1].Outcome == EntryOutcome.Done);
        Assert.Equal(EntryOutcome.Replaced, (await app.EntriesAsync())[0].Outcome);
    }

    [Theory]
    [InlineData(CloudFailure.Rejected, EntryOutcome.Failed)]
    [InlineData(CloudFailure.Unavailable, EntryOutcome.Unknown)] // it may have arrived
    public async Task A_command_that_is_not_taken_says_so(CloudFailure failure, EntryOutcome expected)
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        app.Vendor.SendFails = new CloudException(failure, "Testfehler.");
        var admin = await app.SignInAsync();
        var device = await app.DeviceAsync("k1");
        Assert.StartsWith("Testfehler.", await HomeBrowser.ProblemAsync(await admin.CommandAsync($"/home/devices/{device.Id}", new { position = 0 })));
        Assert.Equal(expected, (await app.EntriesAsync()).Single().Outcome);
        Assert.False((await admin.StateAsync(device.Id)).GetProperty("busy").GetBoolean());
    }

    [Fact]
    public async Task A_hand_at_the_wall_switch_is_one_line()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        for (var position = 80; position >= 0; position -= 20) app.Vendor.Say(new StateReading("k1", new DeviceState { Position = position, Slats = 50 }, true));
        // Rounding of the motor and a value that only now became known are no hand.
        app.Vendor.Say(new StateReading("k2", new DeviceState { Position = 99, Slats = 50 }, true), new StateReading("k3", new DeviceState { Position = 0 }, true));
        await HomeApp.UntilAsync(async () => (await app.DeviceAsync("k3")).State.Contains("position"));
        var entry = Assert.Single(await app.EntriesAsync());
        Assert.Equal(("Büro Tür", "Jetzt oben", EntrySource.Outside), (entry.Subject, entry.Text, entry.Source));
    }
}

public class ConnectionTests
{
    [Fact]
    public async Task An_outage_is_noted_once_and_its_end_too()
    {
        await using var app = new HomeApp();
        var id = await app.AddSystemAsync();
        var device = await app.DeviceAsync("k1");
        await app.Services.GetRequiredService<SystemHost>().SendAsync([device.Id], new DeviceCommand { Position = 0 }, Origin.Of(null), default);
        for (var i = 0; i < 4; i++) app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.Unavailable, "Testausfall."));
        app.Vendor.Break(CloudFailure.Unavailable);
        await HomeApp.UntilAsync(async () => (await app.EntriesAsync()).Any(e => e.Text == "Wieder verbunden"));
        await app.PhaseAsync(id, SystemPhase.Online);
        Assert.Equal([("Ganz hoch", EntryOutcome.Unknown), ("Nicht erreichbar", EntryOutcome.Problem), ("Wieder verbunden", EntryOutcome.Note)],
            (await app.EntriesAsync()).Select(e => (e.Text, e.Outcome)));
        Assert.Equal(6, app.Vendor.Connects);
    }

    [Fact]
    public async Task A_short_interruption_is_no_outage()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        app.Vendor.Break(CloudFailure.SignedOut);
        await HomeApp.UntilAsync(() => Task.FromResult(app.Vendor.Connects == 2));
        Assert.Empty(await app.EntriesAsync());
    }

    [Fact]
    public async Task A_wrong_password_is_tried_once()
    {
        await using var app = new HomeApp();
        app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.BadCredentials, "Falsches Passwort."));
        var id = await app.AddSystemAsync(wait: false);
        await app.PhaseAsync(id, SystemPhase.Refused);
        await Task.Delay(300);
        Assert.Equal(1, app.Vendor.Connects);
        var admin = await app.SignInAsync();
        Assert.Contains("Falsches Passwort.", await admin.GetAsync("/Admin/Systems"));
        Assert.Contains("Testsystem ist nicht verbunden.", await admin.GetAsync("/"));
    }

    [Fact]
    public async Task Without_a_connection_nothing_is_sent_and_nothing_promised()
    {
        await using var app = new HomeApp();
        var id = await app.AddSystemAsync();
        app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.BadCredentials, "x"));
        app.Vendor.Break(CloudFailure.Unavailable);
        await app.PhaseAsync(id, SystemPhase.Refused);
        var admin = await app.SignInAsync();
        var device = await app.DeviceAsync("k1");
        Assert.Contains("nicht gesendet", await HomeBrowser.ProblemAsync(await admin.CommandAsync($"/home/devices/{device.Id}", new { position = 0 })));
        Assert.DoesNotContain(await app.EntriesAsync(), e => e.Source == EntrySource.App);
        var state = await admin.StateAsync(device.Id);
        Assert.False(state.GetProperty("ready").GetBoolean());
        Assert.StartsWith("Nicht verbunden, Stand von", state.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Reading_the_list_again_keeps_what_was_set_up_here()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        var device = await app.DeviceAsync("k1");
        await admin.PostAsync($"/Admin/Devices/Edit/{device.Id}", new() { ["Name"] = "Terrassentür", ["Kind"] = "Shutter" });
        app.Vendor.Say(new DevicesRead([app.Vendor.Devices[0] with { Name = "Neu benannt" }, app.Vendor.Devices[1] with { Name = "Fenster Süd" }]));
        await HomeApp.UntilAsync(async () => (await app.DeviceAsync("k3")).Gone);
        device = await app.DeviceAsync("k1");
        Assert.Equal(("Terrassentür", DeviceKind.Shutter, "Neu benannt"), (device.Name, device.Kind, device.VendorName));
        Assert.Equal("Fenster Süd", (await app.DeviceAsync("k2")).Name);
        Assert.DoesNotContain("Bad Fenster", await admin.GetAsync("/"));
        Assert.Contains("Nicht mehr vorhanden", await admin.GetAsync("/Admin/Devices"));

        // Emptied, the name follows the system again.
        await admin.PostAsync($"/Admin/Devices/Edit/{device.Id}", new() { ["Name"] = "", ["Kind"] = "" });
        device = await app.DeviceAsync("k1");
        Assert.Equal(("Neu benannt", DeviceKind.Blind), (device.Name, device.Kind));
    }

    [Fact]
    public async Task After_a_restart_the_last_state_is_there_and_open_orders_are_unclear()
    {
        var app = new HomeApp();
        var id = await app.AddSystemAsync();
        var device = await app.DeviceAsync("k1");
        app.Vendor.Say(new StateReading("k1", new DeviceState { Position = 40, Slats = 10 }, true));
        await HomeApp.UntilAsync(async () => (await app.DeviceAsync("k1")).State.Contains("40"));
        await app.Services.GetRequiredService<SystemHost>().SendAsync([device.Id], new DeviceCommand { Position = 0 }, Origin.Of(null), default);
        app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.BadCredentials, "x"));

        await using var again = await app.RestartAsync();
        await again.PhaseAsync(id, SystemPhase.Refused);
        var state = await (await again.SignInAsync()).StateAsync(device.Id);
        Assert.Equal("40 % unten, Lamellen 10 %", state.GetProperty("status").GetString());
        Assert.Equal(EntryOutcome.Unknown, (await again.EntriesAsync()).First(e => e.Source == EntrySource.App).Outcome);
        // The stored password still opens after the restart.
        Assert.Equal(HomeApp.VendorPassword, again.Vendor.Settings["password"]);
    }
}

public class SetupTests
{
    [Fact]
    public async Task Credentials_are_stored_encrypted_and_never_shown_again()
    {
        await using var app = new HomeApp();
        var admin = await app.SignInAsync();
        var form = new Dictionary<string, string> { ["Name"] = "Mein System", ["Fields[user]"] = "person@example.org", ["Fields[password]"] = HomeApp.VendorPassword };
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/Admin/Systems/Edit?type=fake", form)).StatusCode);
        var system = await app.DbAsync(db => db.Systems.SingleAsync());
        await app.PhaseAsync(system.Id, SystemPhase.Online);
        Assert.Equal(("person@example.org", HomeApp.VendorPassword), (app.Vendor.Settings["user"], app.Vendor.Settings["password"]));

        foreach (var page in new[] { "/Admin/Systems", $"/Admin/Systems/Edit/{system.Id}" })
        {
            var text = await admin.GetAsync(page);
            Assert.DoesNotContain(HomeApp.VendorPassword, text);
            Assert.DoesNotContain("person@example.org", text);
        }

        // Not the -shm file: it holds only an index, and Windows locks parts of it.
        foreach (var file in new[] { "nsghomecontrol.db", "nsghomecontrol.db-wal" }.Select(f => Path.Combine(app.DataDir, f)).Where(File.Exists))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            var raw = await reader.ReadToEndAsync();
            foreach (var secret in new[] { HomeApp.VendorPassword, "person@example.org", "token-geheim" }) Assert.DoesNotContain(secret, raw);
        }
    }

    [Fact]
    public async Task A_new_name_keeps_the_credentials_and_half_of_them_is_refused()
    {
        await using var app = new HomeApp();
        var id = await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        await admin.PostAsync($"/Admin/Systems/Edit/{id}", new() { ["Name"] = "Anders" });
        await HomeApp.UntilAsync(() => Task.FromResult(app.Vendor.Connects == 2));
        Assert.Equal(HomeApp.VendorPassword, app.Vendor.Settings["password"]);
        var answer = await admin.PostAsync($"/Admin/Systems/Edit/{id}", new() { ["Name"] = "Anders", ["Fields[user]"] = "jemand" });
        Assert.Contains("auch „Passwort“", WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync()));
        Assert.Equal(2, app.Vendor.Connects);
    }

    [Fact]
    public async Task A_removed_system_takes_its_devices_along_but_not_the_history()
    {
        await using var app = new HomeApp();
        var id = await app.AddSystemAsync();
        await app.Services.GetRequiredService<SystemHost>().SendAsync([(await app.DeviceAsync("k1")).Id], new DeviceCommand { Position = 0 }, Origin.Of(null), default);
        var admin = await app.SignInAsync();
        await admin.PostAsync($"/Admin/Systems/Edit/{id}?handler=Delete", [], $"/Admin/Systems/Edit/{id}");
        Assert.Equal((0, 0), await app.DbAsync(async db => (await db.Systems.CountAsync(), await db.Devices.CountAsync())));
        var entry = Assert.Single(await app.EntriesAsync());
        Assert.Equal(("Büro Tür", (int?)null), (entry.Subject, entry.DeviceId));
    }

    [Fact]
    public async Task Rooms_order_the_overview_and_their_end_leaves_the_devices()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var admin = await app.SignInAsync();
        await admin.PostAsync("/Admin/Places/Edit", new() { ["Name"] = "Zuhause", ["Latitude"] = "52.52", ["Longitude"] = "13.38" });
        await admin.PostAsync("/Admin/Places/Edit/1?handler=Room", new() { ["roomName"] = "Wohnzimmer" }, "/Admin/Places/Edit/1");
        await admin.PostAsync("/Admin/Places/Edit/1?handler=Room", new() { ["roomName"] = "wohnzimmer" }, "/Admin/Places/Edit/1");
        var room = await app.DbAsync(db => db.Rooms.SingleAsync());
        var device = await app.DeviceAsync("k1");
        await admin.PostAsync($"/Admin/Devices/Edit/{device.Id}", new() { ["RoomId"] = room.Id.ToString() });
        Assert.Contains(">Wohnzimmer</h3>", await admin.GetAsync("/"));

        // As they were added, then as they were sorted; the open overview notices it.
        await admin.PostAsync("/Admin/Places/Edit/1?handler=Room", new() { ["roomName"] = "Bad" }, "/Admin/Places/Edit/1");
        var bath = await app.DbAsync(db => db.Rooms.SingleAsync(r => r.Name == "Bad"));
        await admin.PostAsync($"/Admin/Devices/Edit/{(await app.DeviceAsync("k3")).Id}", new() { ["RoomId"] = bath.Id.ToString() });
        async Task<(bool BathFirst, string Layout)> OverviewAsync()
        {
            var home = await admin.GetAsync("/");
            return (home.IndexOf(">Bad</h3>", StringComparison.Ordinal) < home.IndexOf(">Wohnzimmer</h3>", StringComparison.Ordinal),
                System.Text.RegularExpressions.Regex.Match(home, "data-layout=\"([^\"]+)\"").Groups[1].Value);
        }

        var before = await OverviewAsync();
        await admin.PostAsync("/Admin/Places/Edit/1?handler=RoomUp", new() { ["room"] = bath.Id.ToString() }, "/Admin/Places/Edit/1");
        var after = await OverviewAsync();
        Assert.False(before.BathFirst);
        Assert.True(after.BathFirst);
        Assert.NotEqual(before.Layout, after.Layout);
        // The first one stays where it is.
        await admin.PostAsync("/Admin/Places/Edit/1?handler=RoomUp", new() { ["room"] = bath.Id.ToString() }, "/Admin/Places/Edit/1");
        Assert.True((await OverviewAsync()).BathFirst);
        await admin.PostAsync("/Admin/Places/Edit/1?handler=DeleteRoom", new() { ["room"] = room.Id.ToString() }, "/Admin/Places/Edit/1");
        Assert.Null((await app.DeviceAsync("k1")).RoomId);
        var abroad = await admin.PostAsync("/Admin/Places/Edit", new() { ["Name"] = "Paris", ["Latitude"] = "48.86", ["Longitude"] = "2.35" });
        Assert.Contains("in Deutschland", await abroad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_history_forgets_after_the_days_that_are_set()
    {
        await using var app = new HomeApp();
        await app.DbAsync(async db =>
        {
            db.Entries.AddRange(new Entry { Subject = "alt", AtUtc = DateTime.UtcNow.AddDays(-20) }, new Entry { Subject = "neu" });
            return await db.SaveChangesAsync();
        });
        var admin = await app.SignInAsync();
        await admin.PostAsync("/Admin/Settings", new() { ["KeepDays"] = "0" });
        Assert.Equal(2, (await app.EntriesAsync()).Count);
        await admin.PostAsync("/Admin/Settings", new() { ["KeepDays"] = "14" });
        Assert.Equal("neu", (await app.EntriesAsync()).Single().Subject);
    }
}

public class PlatformTests
{
    private static string Sprite()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "NsgHomeControl.slnx"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir!, "src", "NsgHomeControl.Web", "wwwroot", "matui", "matui-icons.svg");
    }

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void The_definition_at_api_is_valid(string language)
    {
        var definition = MatPlatformBuilder.Build(HomePlatform.Describe, language);
        // "notify" is a capability of MatPlatform itself (MatCapabilities); only the pattern of its validator does not know a name without a dot.
        Assert.DoesNotContain(MatPlatformValidator.Validate(definition, MatPlatformValidator.ReadSprite(Sprite())), p => !p.StartsWith("capability \"notify\"", StringComparison.Ordinal));
        Assert.Equal("nsghomecontrol", definition.App.Id);
    }

    [Fact]
    public async Task Only_the_platform_key_opens_the_state_for_matos()
    {
        await using var app = new HomeApp();
        await app.AddSystemAsync();
        var http = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api")).StatusCode);
        // Whether the blinds are down tells whether somebody is at home.
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/state")).StatusCode);
        http.DefaultRequestHeaders.Add("X-Api-Key", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/state")).StatusCode);
        http.DefaultRequestHeaders.Remove("X-Api-Key");
        http.DefaultRequestHeaders.Add("X-Api-Key", HomeApp.ApiKey);
        var answer = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("blinds", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_public_health_answer_names_no_vendor()
    {
        await using var app = new HomeApp();
        app.Vendor.Attempts.Enqueue(new CloudException(CloudFailure.BadCredentials, "Falsches Passwort."));
        await app.PhaseAsync(await app.AddSystemAsync(wait: false), SystemPhase.Refused);
        var answer = await app.CreateClient().GetAsync("/api/health");
        var text = await answer.Content.ReadAsStringAsync();
        // A vendor that is down is no reason to restart the app.
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("degraded", text);
        Assert.DoesNotContain("Testsystem", text);
        Assert.DoesNotContain("fake", text);
        Assert.DoesNotContain("Passwort", text);
    }
}

public class WordsTests
{
    [Fact]
    public void Commands_and_states_read_like_sentences()
    {
        Assert.Equal("Ganz hoch", Words.Of(new DeviceCommand { Position = 0, Slats = 20 }));
        Assert.Equal("Lamellen 20 %", Words.Of(new DeviceCommand { Slats = 20 }));
        Assert.Equal("Ein, Kühlen, 22 °C, Lüfter Leise", Words.Of(new DeviceCommand { On = true, Mode = AcMode.Cool, Target = 22, Fan = FanLevel.Quiet }));
        var air = new DeviceFeatures { Power = true };
        Assert.Equal("Heizt auf 21 °C", Words.State(air, new DeviceState { On = true, Mode = AcMode.Heat, Target = 21 }));
        Assert.Equal("Aus", Words.State(air, new DeviceState { On = false, Mode = AcMode.Heat, Target = 21 }));
        Assert.Equal("Position unbekannt", Words.State(FakeVendor.BlindFeatures, new DeviceState()));
        Assert.Equal("Oben", Words.State(FakeVendor.BlindFeatures, new DeviceState { Position = 0, Slats = 50 }));
        Assert.Equal("Vermutlich oben", Words.State(FakeVendor.BlindFeatures, new DeviceState { Position = 0, PositionAssumed = true }));
        Assert.Equal("Vermutlich 50 % unten, Lamellen 30 %", Words.State(FakeVendor.BlindFeatures, new DeviceState { Position = 50, PositionAssumed = true, Slats = 30, SlatsAssumed = true }));
        Assert.Equal("50 % unten, Lamellen vermutlich 30 %", Words.State(FakeVendor.BlindFeatures, new DeviceState { Position = 50, Slats = 30, SlatsAssumed = true }));
    }

    [Fact]
    public void The_waits_grow_and_stay_long()
    {
        Assert.Equal([1, 2, 5, 10, 15, 15], Enumerable.Range(0, 6).Select(i => (int)RetryPlan.After(CloudFailure.Unavailable, i).TotalMinutes));
        Assert.Equal([10, 20, 40, 60, 60], Enumerable.Range(0, 5).Select(i => (int)RetryPlan.After(CloudFailure.Rejected, i).TotalMinutes));
    }
}
