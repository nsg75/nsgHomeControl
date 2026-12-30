using System.Text.Json;
using NsgHomeControl.Probe;

namespace NsgHomeControl.Tests;

public class ProbeTests
{
    private static ProbeRun Run(ScriptedScreen screen, FakeClouds clouds, FakeHub? hub = null, double limit = 5) => new(screen, new ProbeOptions(
        clouds.Tahoma, clouds.Toshiba, hub is null ? (_, _) => throw new InvalidOperationException("no hub") : hub.OpenAsync,
        TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(limit)));

    private static Outcome Result(ProbeRun run, string step) => run.Findings.Single(f => f.Step == step).Outcome;

    [Fact]
    public async Task Tahoma_from_sign_in_to_a_confirmed_command()
    {
        var clouds = new FakeClouds();
        var screen = new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "1", "2", "ja");
        var run = Run(screen, clouds);
        await run.RunAsync(true, false, CancellationToken.None);

        Assert.All(run.Findings, f => Assert.Equal(Outcome.Ok, f.Outcome));
        Assert.Contains("Jalousie Wohnzimmer: ExteriorVenetianBlind, io, Position 100 %, Lamellen 50 %", screen.All);
        Assert.Contains("Rollladen Bad: RollerShutter, io, Position unbekannt, genaue Position", screen.All);
        Assert.DoesNotContain("Pod", screen.All);
        Assert.DoesNotContain("ProtocolGateway", screen.All);
        var action = JsonDocument.Parse(clouds.Commands.Single().Body).RootElement.GetProperty("actions")[0];
        Assert.Equal("io://1234-5678-9012/111", action.GetProperty("deviceURL").GetString());
        Assert.Equal("up", action.GetProperty("commands")[0].GetProperty("name").GetString());
        Assert.Contains(clouds.Requests, r => r.Path.EndsWith("/unregister", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")] // no device
    [InlineData("1", "")] // no command
    [InlineData("1", "2", "nein")]
    [InlineData("1", "2", "")] // Enter is not a yes
    [InlineData("9")]
    public async Task Tahoma_sends_nothing_without_a_clear_yes(params string[] answers)
    {
        var clouds = new FakeClouds();
        var run = Run(new ScriptedScreen([FakeClouds.Mail, FakeClouds.Password, .. answers]), clouds);
        await run.RunAsync(true, false, CancellationToken.None);
        Assert.Empty(clouds.Commands);
        Assert.Equal(Outcome.Skipped, Result(run, "Befehl ausführen"));
    }

    [Fact]
    public async Task Tahoma_never_offers_to_open_a_window()
    {
        var clouds = new FakeClouds();
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "2", "1", "ja"), clouds);
        await run.RunAsync(true, false, CancellationToken.None);
        Assert.Empty(clouds.Commands);
    }

    [Fact]
    public async Task Tahoma_shows_why_a_motor_refused()
    {
        var clouds = new FakeClouds { ExecutionEnd = """{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"FAILED","failureType":"WIND"}""" };
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "1", "1", "ja"), clouds);
        await run.RunAsync(true, false, CancellationToken.None);
        Assert.Contains("WIND", run.Findings.Single(f => f.Outcome == Outcome.Failed).Detail);
    }

    [Fact]
    public async Task A_wrong_password_is_tried_twice_at_most()
    {
        var clouds = new FakeClouds();
        var run = Run(new ScriptedScreen(FakeClouds.Mail, "falsch1", FakeClouds.Mail, "falsch2", FakeClouds.Mail, FakeClouds.Password), clouds);
        await run.RunAsync(true, false, CancellationToken.None);
        Assert.Equal(2, clouds.Requests.Count);
        Assert.Equal(Outcome.Failed, run.Findings.Single().Outcome);
    }

    [Fact]
    public async Task Toshiba_changes_the_temperature_and_puts_it_back()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "ja"), clouds, hub);
        await run.RunAsync(false, true, CancellationToken.None);

        Assert.All(run.Findings, f => Assert.Equal(Outcome.Ok, f.Outcome));
        Assert.Equal([23, 22], hub.Targets);
        Assert.Equal(ToshibaTests.Cooling22, clouds.ToshibaState);
    }

    [Fact]
    public async Task Toshiba_sends_nothing_without_a_yes()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, ""), clouds, hub);
        await run.RunAsync(false, true, CancellationToken.None);
        Assert.Empty(hub.Messages);
        Assert.Equal(Outcome.Skipped, Result(run, "Befehl ausführen"));
    }

    [Fact]
    public async Task Toshiba_accepts_a_change_only_the_web_interface_shows()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        hub.Reports = false;
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "ja"), clouds, hub, limit: 0.3);
        await run.RunAsync(false, true, CancellationToken.None);
        Assert.Contains("nicht live", run.Findings.Single(f => f.Step == "Befehl ausführen").Detail);
        Assert.Equal(ToshibaTests.Cooling22, clouds.ToshibaState);
    }

    [Fact]
    public async Task Toshiba_reports_a_lost_command_and_still_restores()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        hub.Obeys = false;
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "ja"), clouds, hub, limit: 0.3);
        await run.RunAsync(false, true, CancellationToken.None);
        Assert.Equal(Outcome.Failed, Result(run, "Befehl ausführen"));
        Assert.Equal([23, 22], hub.Targets);
    }

    [Fact]
    public async Task Ctrl_c_during_the_test_puts_the_temperature_back()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        hub.Reports = false;
        using var stop = new CancellationTokenSource();
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "ja"), clouds, hub, limit: 1);
        var running = run.RunAsync(false, true, stop.Token);
        while (hub.Messages.Count == 0) await Task.Delay(10);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal([23, 22], hub.Targets);
        Assert.Equal(ToshibaTests.Cooling22, clouds.ToshibaState);
    }

    [Fact]
    public async Task A_rejected_toshiba_does_not_stop_tahoma()
    {
        var clouds = new FakeClouds { ToshibaRejections = 99 };
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "", FakeClouds.Mail, FakeClouds.Password), clouds);
        await run.RunAsync(true, true, CancellationToken.None);
        Assert.Equal(Outcome.Ok, Result(run, "Geräte lesen"));
        Assert.Contains(run.Findings, f => f is { System: "Toshiba", Step: "Abbruch", Outcome: Outcome.Failed } && f.Detail.Contains("403"));
    }

    [Fact]
    public async Task A_braking_toshiba_is_asked_once_and_quoted()
    {
        var clouds = new FakeClouds { ToshibaBrakes = true };
        var run = Run(new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password), clouds);
        await run.RunAsync(false, true, CancellationToken.None);
        Assert.Single(clouds.Requests);
        Assert.Contains("HTTP 429: Too many requests. Try again in 60 seconds.", run.Findings.Single().Detail);
    }

    [Fact]
    public async Task The_output_carries_no_secret()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        var screen = new ScriptedScreen(FakeClouds.Mail, FakeClouds.Password, "1", "1", "ja", FakeClouds.Mail, FakeClouds.Password, "ja");
        await Run(screen, clouds, hub).RunAsync(true, true, CancellationToken.None);
        foreach (var secret in new[] { FakeClouds.Mail, FakeClouds.Password, FakeClouds.SomfyToken, FakeClouds.ToshibaToken, "c2lnbmF0dXI", "1234-5678-9012", "consumer-1" })
            Assert.DoesNotContain(secret, screen.All, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Redacts_mail_addresses_and_box_numbers_from_error_texts()
    {
        var screen = new RedactingScreen(new ScriptedScreen("Geheim"));
        screen.AskSecret("?");
        Assert.Equal("*** an ***@*** auf ****-****-****", screen.Clean("geheim an a.b@c.de auf 1234-5678-9012"));
    }
}
