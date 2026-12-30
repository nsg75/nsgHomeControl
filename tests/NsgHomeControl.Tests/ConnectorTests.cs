using System.Text.Json;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Demo;
using NsgHomeControl.Connectors.Tahoma;
using NsgHomeControl.Connectors.Toshiba;

namespace NsgHomeControl.Tests;

public sealed class Memory(string? value = null) : IConnectorMemory
{
    public string? Value { get; private set; } = value;
    public string? Load() => Value;
    public void Save(string? value) => Value = value;
}

public class CommandTests
{
    private static readonly DeviceFeatures Blind = new() { UpDown = true, Position = true, Stop = true, Slats = true };
    private static readonly DeviceFeatures Simple = new() { UpDown = true };
    private static readonly DeviceFeatures Air = new() { Power = true, Modes = [AcMode.Cool], Target = new(17, 30), Fans = [FanLevel.Auto], AirFlows = [AirFlow.Still] };

    [Fact]
    public void What_a_device_can_do_is_allowed()
    {
        Assert.Null(new DeviceCommand { Position = 40, Slats = 50 }.Problem(Blind));
        Assert.Null(new DeviceCommand { Stop = true }.Problem(Blind));
        Assert.Null(new DeviceCommand { Position = 100 }.Problem(Simple));
        Assert.Null(new DeviceCommand { On = true, Mode = AcMode.Cool, Target = 17, Fan = FanLevel.Auto, Air = AirFlow.Still }.Problem(Air));
    }

    [Fact]
    public void What_it_cannot_do_is_refused()
    {
        DeviceCommand[] blind = [new(), new() { Position = 101 }, new() { Slats = -1 }, new() { Stop = true, Position = 0 }, new() { On = true }, new() { Target = 20 }];
        Assert.All(blind, c => Assert.NotNull(c.Problem(Blind)));
        DeviceCommand[] simple = [new() { Position = 50 }, new() { Stop = true }, new() { Slats = 10 }];
        Assert.All(simple, c => Assert.NotNull(c.Problem(Simple)));
        DeviceCommand[] air = [new() { Target = 16 }, new() { Target = 31 }, new() { Mode = AcMode.Heat }, new() { Fan = FanLevel.High }, new() { Air = AirFlow.Both }, new() { Position = 0 }];
        Assert.All(air, c => Assert.NotNull(c.Problem(Air)));
    }

    [Fact]
    public void The_my_position_goes_alone_and_only_where_there_is_one()
    {
        var my = Blind with { My = true, SetMy = true };
        Assert.Null(new DeviceCommand { My = true }.Problem(my));
        Assert.Null(new DeviceCommand { MyPosition = 60 }.Problem(my));
        Assert.Null(new DeviceCommand { MyPosition = 60, MySlats = 40 }.Problem(my with { SetMySlats = true }));
        DeviceCommand[] wrong = [new() { My = true, Position = 0 }, new() { MyPosition = 60, Position = 0 }, new() { MyPosition = 101 }, new() { MyPosition = 60, MySlats = 40 }];
        Assert.All(wrong, c => Assert.NotNull(c.Problem(my)));
        Assert.All([new DeviceCommand { My = true }, new DeviceCommand { MyPosition = 60 }], c => Assert.NotNull(c.Problem(Blind)));
    }
}

public class TahomaConnectorTests
{
    private const string Blind = "io://1234-5678-9012/111", Shutter = "io://1234-5678-9012/333";
    private static readonly TahomaTimes Fast = new(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(20));

    private static TahomaConnector Connector(FakeClouds clouds, Memory? memory = null, TahomaTimes? times = null, string password = FakeClouds.Password, Action<string>? trace = null)
        => new(clouds.Tahoma(), FakeClouds.Mail, password, memory ?? new Memory(), times ?? Fast, trace);

    /// <summary>As fast, and it asks at once when the feed says nothing.</summary>
    private static readonly TahomaTimes Curious = Fast with { Check = TimeSpan.FromMilliseconds(30), Settle = TimeSpan.FromMilliseconds(50) };

    private static int Asked(FakeClouds clouds) { lock (clouds.Requests) return clouds.Requests.Count(r => r.Path.EndsWith("/states/refresh", StringComparison.Ordinal)); }

    private static TahomaDevice Device(params string[] commands)
        => new("io://x/1", "x", "ExteriorVenetianBlind", "x", true, commands.ToHashSet(), new Dictionary<string, string>());

    private static string Say(TahomaDevice device, DeviceCommand command)
        => string.Join(" ", TahomaConnector.Translate(device, command).Select(c => $"{c.Name}({string.Join(",", c.Parameters)})"));

    /// <summary>Reads until something comes that fits, for ten seconds at most.</summary>
    internal static async Task<List<Reading>> UntilAsync(IConnector connector, Func<Reading, bool> last)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readings = new List<Reading>();
        await foreach (var reading in connector.ReadAsync(limit.Token))
        {
            readings.Add(reading);
            if (last(reading)) break;
        }

        return readings;
    }

    private static Order Order(string device, DeviceCommand command, string id = "order-1") => new(id, [new DeviceOrder(device, command)]);

    [Fact]
    public void Position_and_slats_go_out_as_one_command()
    {
        var device = Device("up", "down", "stop", "setClosure", "setOrientation", "setClosureAndOrientation");
        Assert.Equal("setClosureAndOrientation(60,30)", Say(device, new DeviceCommand { Position = 60, Slats = 30 }));
        Assert.Equal("setClosure(60)", Say(device, new DeviceCommand { Position = 60 }));
        Assert.Equal("setOrientation(30)", Say(device, new DeviceCommand { Slats = 30 }));
        Assert.Equal("stop()", Say(device, new DeviceCommand { Stop = true }));
        Assert.Equal("my()", Say(device, new DeviceCommand { My = true }));
        Assert.Equal("setMemorized1Position(60) setMemorized1Orientation(40)", Say(device, new DeviceCommand { MyPosition = 60, MySlats = 40 }));
    }

    [Fact]
    public void All_the_way_uses_the_plain_commands()
    {
        var device = Device("up", "down", "setClosure", "setOrientation", "setClosureAndOrientation");
        Assert.Equal("up()", Say(device, new DeviceCommand { Position = 0, Slats = 30 }));
        Assert.Equal("down()", Say(device, new DeviceCommand { Position = 100 }));
        Assert.Equal("open()", Say(Device("open", "close"), new DeviceCommand { Position = 0 }));
        Assert.Equal("setClosure(60) setOrientation(30)", Say(Device("setClosure", "setOrientation"), new DeviceCommand { Position = 60, Slats = 30 }));
    }

    [Fact]
    public async Task Shows_blinds_and_shutters_but_never_a_window()
    {
        await using var connector = Connector(new FakeClouds());
        var devices = await connector.ConnectAsync(CancellationToken.None);
        Assert.Equal([("Jalousie Wohnzimmer", DeviceKind.Blind), ("Rollladen Bad", DeviceKind.Shutter)], devices.Select(d => (d.Name, d.Kind)));
        Assert.Equal(new DeviceState { Position = 100, Slats = 50 }, devices[0].State);
        Assert.True(devices[0].Features is { UpDown: true, Slats: true, Stop: false, Position: false });
        // 124 percent: the motor never learned its running time.
        Assert.Null(devices[1].State.Position);
        Assert.Equal(70, devices[1].State.MyPosition);
        Assert.True(devices[1].Features is { My: true, SetMy: true, SetMySlats: false });
        Assert.False(devices[0].Features.My);
        Assert.All(devices, d => Assert.True(d.Available));
    }

    [Fact]
    public async Task A_box_without_connection_makes_its_devices_unavailable()
    {
        await using var connector = Connector(new FakeClouds { BoxAlive = false });
        Assert.All(await connector.ConnectAsync(CancellationToken.None), d => Assert.False(d.Available));
    }

    [Fact]
    public async Task The_second_start_needs_no_password()
    {
        var clouds = new FakeClouds();
        var memory = new Memory();
        await using (var first = Connector(clouds, memory)) await first.ConnectAsync(CancellationToken.None);
        Assert.Equal("refresh-1", memory.Value);

        await using var second = Connector(clouds, memory, password: "wrong");
        await second.ConnectAsync(CancellationToken.None);
        // Every token works once: the new one has to be kept.
        Assert.Equal("refresh-2", memory.Value);
        Assert.Single(clouds.Requests, r => r.Body.Contains("grant_type=password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stored_sign_in_that_ran_out_falls_back_to_the_password_once()
    {
        var clouds = new FakeClouds();
        var memory = new Memory("old");
        await using var connector = Connector(clouds, memory);
        await connector.ConnectAsync(CancellationToken.None);
        Assert.Equal("refresh-1", memory.Value);

        var refused = Connector(clouds, new Memory("old"), password: "wrong");
        var error = await Assert.ThrowsAsync<CloudException>(() => refused.ConnectAsync(CancellationToken.None));
        Assert.Equal(CloudFailure.BadCredentials, error.Failure);
    }

    [Fact]
    public async Task A_token_that_runs_out_in_between_is_renewed_and_the_command_sent_once()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        var memory = new Memory();
        await using var connector = Connector(clouds, memory);
        await connector.ConnectAsync(CancellationToken.None);
        clouds.Expired.Add(clouds.CurrentSomfyToken);
        await connector.ExecuteAsync(Order(Blind, new DeviceCommand { Position = 0 }), CancellationToken.None);
        Assert.Equal("refresh-2", memory.Value);
        Assert.Equal(["Bearer " + FakeClouds.SomfyToken, "Bearer " + clouds.CurrentSomfyToken], clouds.Commands.Select(c => c.Authorization));
    }

    [Fact]
    public async Task An_order_ends_after_its_last_state()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds);
        await connector.ConnectAsync(CancellationToken.None);
        clouds.Events.Enqueue("""[{"name":"ExecutionRegisteredEvent","execId":"exec-1"}]""");
        clouds.Events.Enqueue("""
            [{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"},
             {"name":"DeviceStateChangedEvent","deviceURL":"io://1234-5678-9012/111","deviceStates":[{"name":"core:ClosureState","type":1,"value":"0"}]}]
            """);
        await connector.ExecuteAsync(Order(Blind, new DeviceCommand { Position = 0 }), CancellationToken.None);
        var readings = await UntilAsync(connector, r => r is OrderEnded);
        Assert.Equal(new StateReading(Blind, new DeviceState { Position = 0, Slats = 50 }, true), readings[^2]);
        Assert.Equal(new OrderEnded("order-1", null), readings[^1]);
    }

    [Fact]
    public async Task Several_devices_go_out_in_one_execution()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds);
        await connector.ConnectAsync(CancellationToken.None);
        var up = new DeviceCommand { Position = 100 };
        await connector.ExecuteAsync(new Order("order-1", [new DeviceOrder(Blind, up), new DeviceOrder(Shutter, new DeviceCommand { Position = 50 })]), CancellationToken.None);
        var actions = JsonDocument.Parse(clouds.Commands.Single().Body).RootElement.GetProperty("actions");
        Assert.Equal([Blind, Shutter], actions.EnumerateArray().Select(a => a.GetProperty("deviceURL").GetString()));
    }

    [Theory]
    [InlineData("COMMAND_CANCELLED", "anderer Befehl")]
    [InlineData("WIND_PRIORITY_LOCK", "gesperrt")]
    [InlineData("NOANSWER", "antwortet nicht")]
    [InlineData("SOMETHING", "SOMETHING")]
    public async Task A_refused_command_says_why(string failure, string expected)
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds);
        await connector.ConnectAsync(CancellationToken.None);
        await connector.ExecuteAsync(Order(Blind, new DeviceCommand { Position = 0 }), CancellationToken.None);
        clouds.Events.Enqueue($$"""[{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"FAILED","failureType":"{{failure}}"}]""");
        var ended = (OrderEnded)(await UntilAsync(connector, r => r is OrderEnded))[^1];
        Assert.Contains(expected, ended.Problem);
    }

    [Fact]
    public async Task An_order_nobody_answers_ends_too()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds, times: Fast with { OrderLimit = TimeSpan.FromMilliseconds(50) });
        await connector.ConnectAsync(CancellationToken.None);
        await connector.ExecuteAsync(Order(Blind, new DeviceCommand { Position = 0 }), CancellationToken.None);
        Assert.True((OrderEnded)(await UntilAsync(connector, r => r is OrderEnded))[^1] is { Problem: not null, Unsure: true });
    }

    [Theory]
    [InlineData("""[{"id":"other","state":"FAILED"},{"id":"exec-1","state":"COMPLETED"}]""", null, false)]
    [InlineData("""[{"id":"exec-1","state":"FAILED","failureType":"NOANSWER"}]""", "Der Motor antwortet nicht.", false)]
    [InlineData("[]", "TaHoma hat nicht gemeldet, ob der Befehl ausgeführt wurde.", true)]
    public async Task An_end_the_feed_lost_is_looked_up(string history, string? problem, bool unsure)
    {
        var clouds = new FakeClouds { QuietFeed = true, Current = """{"id":"exec-1","state":"IN_PROGRESS"}""", History = history };
        await using var connector = Connector(clouds, times: Curious);
        await connector.ConnectAsync(CancellationToken.None);
        await connector.ExecuteAsync(Order(Blind, new DeviceCommand { Position = 0 }), CancellationToken.None);
        // While it runs nothing is said, however often it is asked.
        var reading = UntilAsync(connector, r => r is OrderEnded);
        await Task.Delay(200);
        Assert.False(reading.IsCompleted);
        clouds.Current = "";
        Assert.Equal(new OrderEnded("order-1", problem, unsure), (await reading)[^1]);
        Assert.Single(clouds.Commands);
    }

    [Fact]
    public async Task A_motor_that_does_not_say_where_it_is_gets_asked()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds, times: Curious);
        await connector.ConnectAsync(CancellationToken.None);
        // Once after the start, for nobody knows where it is.
        await UntilAsync(connector, r => r is DevicesRead);
        Assert.Equal(1, Asked(clouds));

        clouds.ShutterAsked = 50;
        clouds.Events.Enqueue("""[{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"}]""");
        await connector.ExecuteAsync(Order(Shutter, new DeviceCommand { Position = 50 }), CancellationToken.None);
        var readings = await UntilAsync(connector, r => r is DevicesRead);
        Assert.Contains(new OrderEnded("order-1", null), readings);
        Assert.Equal(50, ((DevicesRead)readings[^1]).Devices.Single(d => d.Key == Shutter).State.Position);
        Assert.Equal(2, Asked(clouds));

        // Now it stands where it shall: no reason to ask.
        clouds.Events.Enqueue("""[{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"}]""");
        await connector.ExecuteAsync(Order(Shutter, new DeviceCommand { Position = 52 }, "order-2"), CancellationToken.None);
        await UntilAsync(connector, r => r is OrderEnded);
        Assert.Equal(2, Asked(clouds));
    }

    [Fact]
    public async Task A_motor_that_never_answers_is_left_alone()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds, times: Curious);
        await connector.ConnectAsync(CancellationToken.None);
        await UntilAsync(connector, r => r is DevicesRead);
        for (var i = 1; i <= 5; i++)
        {
            clouds.Events.Enqueue("""[{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"}]""");
            await connector.ExecuteAsync(Order(Shutter, new DeviceCommand { Position = 50 }, $"order-{i}"), CancellationToken.None);
            await UntilAsync(connector, r => r is OrderEnded);
            await Task.Delay(100);
        }

        Assert.Equal(3, Asked(clouds));
    }

    [Fact]
    public async Task The_log_tells_what_the_motor_says_but_no_secret()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        var lines = new List<string>();
        await using var connector = Connector(clouds, trace: lines.Add);
        await connector.ConnectAsync(CancellationToken.None);
        clouds.Events.Enqueue("""
            [{"name":"DeviceStateChangedEvent","deviceURL":"io://1234-5678-9012/333","deviceStates":[{"name":"core:ClosureState","type":1,"value":"124"},{"name":"core:RSSILevelState","type":1,"value":"40"}]},
             {"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"}]
            """);
        await connector.ExecuteAsync(Order(Shutter, new DeviceCommand { Position = 50 }), CancellationToken.None);
        await UntilAsync(connector, r => r is OrderEnded);
        Assert.Contains("Order exec-1 sent: Rollladen Bad setClosure(50)", lines);
        Assert.Contains("Rollladen Bad reports core:ClosureState=124", lines);
        Assert.Contains("Order exec-1 COMPLETED", lines);
        Assert.DoesNotContain(lines, l => l.Contains("1234-5678") || l.Contains(FakeClouds.Mail) || l.Contains(FakeClouds.Password) || l.Contains(FakeClouds.SomfyToken) || l.Contains("refresh-"));
        Assert.Equal("124", connector.Raw(Shutter)!.States["core:ClosureState"]);
        Assert.Null(connector.Raw("io://1234-5678-9012/222"));
    }

    [Fact]
    public async Task A_feed_that_ended_is_opened_again_and_the_list_read()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds);
        await connector.ConnectAsync(CancellationToken.None);
        clouds.ListenerGone = true;
        var read = (DevicesRead)(await UntilAsync(connector, r => r is DevicesRead))[^1];
        Assert.Equal(2, read.Devices.Count);
        Assert.Equal(2, clouds.Requests.Count(r => r.Path.EndsWith("events/register", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task One_hiccup_is_no_outage_but_three_are()
    {
        var clouds = new FakeClouds { QuietFeed = true };
        await using var connector = Connector(clouds);
        await connector.ConnectAsync(CancellationToken.None);
        clouds.Down = true;
        var before = clouds.Requests.Count;
        var error = await Assert.ThrowsAsync<CloudException>(() => UntilAsync(connector, _ => false));
        Assert.Equal(CloudFailure.Unavailable, error.Failure);
        Assert.Equal(3, clouds.Requests.Count - before);
    }
}

public class ToshibaConnectorTests
{
    private const string Cleaning = "31421641316400" + "10181f" + "ffffffff" + "18" + "ffffffff";
    private static readonly ToshibaTimes Fast = new(TimeSpan.FromMilliseconds(400), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));

    private static ToshibaConnector Connector(FakeClouds clouds, FakeHub hub, Memory? memory = null, string password = FakeClouds.Password)
        => new(clouds.Toshiba(), FakeClouds.Mail, password, memory ?? new Memory(), Fast, hub.OpenAsync);

    private static string Say(string state, DeviceCommand command) => ToshibaState.Parse(state).CommandFor(command).ToHex();

    [Fact]
    public void A_command_says_only_what_shall_change()
    {
        Assert.Equal("31" + new string('f', 36), Say(ToshibaTests.Cooling22, new DeviceCommand { On = false }));
        Assert.Equal("ff43ff" + new string('f', 32), Say(ToshibaTests.Cooling22, new DeviceCommand { Mode = AcMode.Heat }));
        Assert.Equal("ffffff3241" + new string('f', 28), Say(ToshibaTests.Cooling22, new DeviceCommand { Fan = FanLevel.Low, Air = AirFlow.Vertical }));
        Assert.Equal("ffff17" + new string('f', 32), Say(ToshibaTests.Cooling22, new DeviceCommand { Target = 23 }));
    }

    [Fact]
    public void Switching_on_ends_the_self_cleaning()
        => Assert.Equal("30" + new string('f', 26) + "10" + new string('f', 8), Say(Cleaning, new DeviceCommand { On = true }));

    [Fact]
    public void An_extra_that_does_not_exist_in_the_new_mode_goes_with_the_old_one()
    {
        // Eco (3) exists for cooling, not for the fan alone.
        var eco = ToshibaTests.Cooling22[..12] + "03" + ToshibaTests.Cooling22[14..];
        Assert.Equal("f0", Say(eco, new DeviceCommand { Mode = AcMode.Fan })[12..14]);
        Assert.Equal("ff", Say(eco, new DeviceCommand { Target = 23 })[12..14]);
    }

    [Theory]
    [InlineData("3", "0000", 5, 2)]
    [InlineData("3", "4002", 5, 9)] // swings sideways and has fixed positions
    [InlineData("1", "4002", 5, 2)] // an older series does not
    [InlineData("2", "0200", 4, 2)] // cools only
    public void What_a_unit_has_follows_from_its_bits(string model, string merit, int modes, int flows)
    {
        var can = ToshibaConnector.FeaturesOf(model, merit);
        Assert.Equal((modes, flows), (can.Modes.Count, can.AirFlows.Count));
    }

    [Fact]
    public async Task Carries_out_a_command_and_reports_it()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        await using var connector = Connector(clouds, hub);
        var unit = Assert.Single(await connector.ConnectAsync(CancellationToken.None));
        Assert.Equal(new DeviceState { On = true, Mode = AcMode.Cool, Target = 22, Fan = FanLevel.Auto, Air = AirFlow.Still, Indoor = 24, Outdoor = 31 }, unit.State);

        await connector.ExecuteAsync(new Order("order-1", [new DeviceOrder("unit-1", new DeviceCommand { Mode = AcMode.Heat, Target = 21 })]), CancellationToken.None);
        var readings = await TahomaConnectorTests.UntilAsync(connector, r => r is OrderEnded);
        Assert.Equal((AcMode.Heat, 21), ((StateReading)readings[^2]).State is var s ? (s.Mode!.Value, s.Target!.Value) : default);
        Assert.Equal(new OrderEnded("order-1", null), readings[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_report_it_looks_itself_whether_the_command_arrived(bool obeys)
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        (hub.Reports, hub.Obeys) = (false, obeys);
        await using var connector = Connector(clouds, hub);
        await connector.ConnectAsync(CancellationToken.None);
        await connector.ExecuteAsync(new Order("order-1", [new DeviceOrder("unit-1", new DeviceCommand { On = false })]), CancellationToken.None);
        var ended = (OrderEnded)(await TahomaConnectorTests.UntilAsync(connector, r => r is OrderEnded))[^1];
        Assert.Equal(obeys, ended.Problem is null);
        // Never sent twice.
        Assert.Single(hub.Messages);
    }

    [Fact]
    public async Task The_second_start_uses_the_stored_sign_in_until_it_runs_out()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        var memory = new Memory();
        int SignIns() => clouds.Requests.Count(r => r.Path.EndsWith("/Login", StringComparison.Ordinal));
        for (var i = 0; i < 2; i++)
        {
            await using var connector = Connector(clouds, hub, memory);
            await connector.ConnectAsync(CancellationToken.None);
        }

        Assert.Equal(1, SignIns());
        Assert.DoesNotContain(FakeClouds.Password, memory.Value);

        var stored = memory.Value!.Replace(FakeClouds.ToshibaToken, "outdated");
        clouds.Expired.Add("outdated");
        await using var third = Connector(clouds, hub, new Memory(stored));
        await third.ConnectAsync(CancellationToken.None);
        Assert.Equal(2, SignIns());
    }
}

public class DemoTests
{
    [Fact]
    public async Task A_demo_blind_moves_step_by_step_and_arrives()
    {
        await using var demo = new DemoConnector(TimeSpan.FromMilliseconds(1));
        await demo.ConnectAsync(CancellationToken.None);
        await demo.ExecuteAsync(new Order("order-1", [new DeviceOrder("demo-1", new DeviceCommand { Position = 20, Slats = 30 })]), CancellationToken.None);
        var readings = await TahomaConnectorTests.UntilAsync(demo, r => r is OrderEnded);
        Assert.Equal([5, 10, 15, 20], readings.OfType<StateReading>().Select(r => r.State.Position!.Value));
        Assert.Equal(30, readings.OfType<StateReading>().Last().State.Slats);
        Assert.Null(((OrderEnded)readings[^1]).Problem);
    }

    [Fact]
    public async Task A_demo_blind_keeps_and_finds_its_my_position()
    {
        await using var demo = new DemoConnector(TimeSpan.FromMilliseconds(1));
        await demo.ConnectAsync(CancellationToken.None);
        await demo.ExecuteAsync(new Order("order-1", [new DeviceOrder("demo-1", new DeviceCommand { MyPosition = 15, MySlats = 70 })]), CancellationToken.None);
        Assert.Equal(0, (await TahomaConnectorTests.UntilAsync(demo, r => r is OrderEnded)).OfType<StateReading>().Last().State.Position);
        await demo.ExecuteAsync(new Order("order-2", [new DeviceOrder("demo-1", new DeviceCommand { My = true })]), CancellationToken.None);
        Assert.True((await TahomaConnectorTests.UntilAsync(demo, r => r is OrderEnded)).OfType<StateReading>().Last().State is { Position: 15, Slats: 70 });
        Assert.Equal("15", ((IConnector)demo).Raw("demo-1")!.States["demo:PositionState"]);
    }
}
