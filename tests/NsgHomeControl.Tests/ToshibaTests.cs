using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Toshiba;

namespace NsgHomeControl.Tests;

public class ToshibaTests
{
    // on, cooling, target 22, fan auto, swing 0x31, power 100 %, merit B 0 / A 0, ion off, indoor 24, outdoor 31, 4 x free, cleaning off, 4 x free
    public const string Cooling22 = "30421641316400" + "10181f" + "ffffffff" + "10" + "ffffffff";

    [Fact]
    public void Reads_a_state()
    {
        var state = ToshibaState.Parse(Cooling22 + "00aa"); // newer units append bytes
        Assert.True(state.IsOn);
        Assert.Equal("Kühlen", state.Mode);
        Assert.Equal("Auto", state.Fan);
        Assert.Equal(22, state.TargetTemperature);
        Assert.Equal(24, state.IndoorTemperature);
        Assert.Equal(31, state.OutdoorTemperature);
        Assert.Equal(Cooling22, state.ToHex());
    }

    [Theory]
    [InlineData("ff", null)] // not said
    [InlineData("7f", null)] // no sensor value
    [InlineData("80", null)]
    [InlineData("7e", -1)]
    [InlineData("fb", -5)]
    [InlineData("00", 0)]
    public void Reads_outdoor_temperatures_around_zero(string raw, int? expected)
        => Assert.Equal(expected, ToshibaState.Parse(Cooling22[..18] + raw + Cooling22[20..]).OutdoorTemperature);

    [Fact]
    public void A_temperature_command_says_nothing_else()
        => Assert.Equal("ffff17" + new string('f', 32), ToshibaState.OnlyTarget(23).ToHex());

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    public void Refuses_a_temperature_out_of_range(int celsius) => Assert.Throws<ArgumentOutOfRangeException>(() => ToshibaState.OnlyTarget(celsius));

    [Fact]
    public void An_update_keeps_what_it_does_not_say()
    {
        var state = ToshibaState.Parse(Cooling22).With(ToshibaState.OnlyTarget(23));
        Assert.Equal(Cooling22.Replace("304216", "304217"), state.ToHex());
    }

    [Theory]
    [InlineData("")]
    [InlineData("3042")]
    public void A_short_state_is_an_error(string hex) => Assert.Throws<FormatException>(() => ToshibaState.Parse(hex));

    [Fact]
    public void Reads_the_access_to_the_live_connection()
    {
        var access = ToshibaLinkAccess.FromToken(FakeClouds.SasToken);
        Assert.Equal(("hub.example", "person@example.org_abc", FakeClouds.SasToken), (access.Host, access.ClientId, access.Token));
        Assert.Throws<CloudException>(() => ToshibaLinkAccess.FromToken("something else"));
    }

    [Fact]
    public async Task Waits_out_a_rejection_and_sends_no_user_agent()
    {
        var clouds = new FakeClouds { ToshibaRejections = 2 };
        var cloud = clouds.Toshiba();
        await cloud.SignInAsync(FakeClouds.Mail, FakeClouds.Password, CancellationToken.None);
        Assert.Equal(2, cloud.Rejections);
        Assert.DoesNotContain(clouds.Requests, r => r.HasUserAgent);
    }

    [Fact]
    public async Task Sends_the_same_device_id_with_every_request_and_every_start()
    {
        var clouds = new FakeClouds();
        foreach (var user in new[] { FakeClouds.Mail, FakeClouds.Mail })
        {
            var cloud = clouds.Toshiba();
            await cloud.SignInAsync(user, FakeClouds.Password, CancellationToken.None);
            await cloud.GetDevicesAsync(CancellationToken.None);
            await cloud.RegisterAsync(CancellationToken.None);
        }

        Assert.Equal(6, clouds.Requests.Count);
        Assert.Matches("^[0-9a-f]{16}$", Assert.Single(clouds.Requests.Select(r => r.DeviceId).Distinct()));
    }

    [Fact]
    public async Task Gives_up_after_three_rejections()
    {
        var clouds = new FakeClouds { ToshibaRejections = 99 };
        var error = await Assert.ThrowsAsync<CloudException>(() => clouds.Toshiba().SignInAsync(FakeClouds.Mail, FakeClouds.Password, CancellationToken.None));
        Assert.Equal(CloudFailure.Rejected, error.Failure);
        Assert.Equal(3, clouds.Requests.Count);
    }

    [Fact]
    public async Task Signs_in_to_the_hub_the_way_azure_expects_and_answers_its_calls()
    {
        var clouds = new FakeClouds();
        await using var hub = await FakeHub.StartAsync(clouds);
        await using var link = await hub.OpenAsync(ToshibaLinkAccess.FromToken(FakeClouds.SasToken), CancellationToken.None);
        await link.SendAsync("unit-1", ToshibaState.OnlyTarget(23), CancellationToken.None);

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var update = await link.Updates.ReadAsync(limit.Token);
        Assert.Equal(("unit-1", 23), (update.DeviceUniqueId, update.State.TargetTemperature));
        Assert.Equal(("person@example.org_abc", "hub.example/person@example.org_abc/?api-version=2019-10-01", FakeClouds.SasToken), hub.SignIn);
        Assert.Equal("devices/person@example.org_abc/messages/events/%24.ct=application%2Fjson&%24.ce=utf-8&type=mob", hub.Messages.Single().Topic);
        while (hub.Answers.Count == 0) await Task.Delay(20, limit.Token);
        Assert.Equal("$iothub/methods/res/0/?$rid=7", hub.Answers.Single());
    }
}
