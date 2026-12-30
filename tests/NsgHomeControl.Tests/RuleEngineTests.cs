using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Tests;

/// <summary>A house in Berlin on a summer day whose weather and devices the test decides; the time goes on minute by minute.</summary>
internal sealed class Bench
{
    public static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly Radiation Bright = new(800, 100, 700);

    public DateTimeOffset Now { get; set; } = At(12, 0);
    public List<HomeRule> Rules { get; } = [];
    public DeviceMemory Memory { get; private set; } = new();
    public DateTimeOffset? PausedUntil { get; set; }
    /// <summary>Every command: when and where to.</summary>
    public List<(DateTimeOffset At, Goal Goal)> Sent { get; } = [];
    public List<Step> Loud { get; } = [];
    public Decision Decision { get; private set; } = null!;
    /// <summary>How the rules stood at the last look.</summary>
    public IReadOnlyList<Judged> Judged { get; private set; } = [];
    /// <summary>False: the device takes orders and does nothing.</summary>
    public bool Obeys { get; set; } = true;
    public double? Gust { get; set; } = 10;
    public IReadOnlyList<WeatherAlert>? Alerts { get; set; } = [];
    public double? Temperature { get; set; } = 28;
    public double? Max { get; set; } = 31;
    public bool Sunny { get; set; } = true;
    public bool Blind { get; set; }
    /// <summary>What the sun sends on a bright day.</summary>
    public Radiation Haze { get; set; } = Bright;

    public RuleDevice Device { get; set; } = new(1, "Jalousie", DeviceKind.Blind, new DeviceFeatures { UpDown = true, Position = true, Stop = true, Slats = true },
        new DeviceState { Position = 0, Slats = 0 }) { Facing = 180 };

    public static RuleDevice Shutter => new(2, "Rollladen", DeviceKind.Shutter, new DeviceFeatures { UpDown = true, Position = true, Stop = true }, new DeviceState { Position = 0 }) { Facing = 180 };

    public static DateTimeOffset At(int hour, int minute, int day = 15) => new(2026, 7, day, hour, minute, 0, TimeSpan.FromHours(2));

    public Bench With(string template, Func<RuleSpec, RuleSpec>? change = null, RuleMode mode = RuleMode.Active)
    {
        var t = RuleTemplates.All.Single(t => t.Id == template);
        Rules.Add(new HomeRule(Rules.Count + 1, t.Name, t.Level, mode, change?.Invoke(t.Spec) ?? t.Spec));
        return this;
    }

    public Bench Run(int minutes)
    {
        for (var end = Now.AddMinutes(minutes); Now < end; Now = Now.AddMinutes(1)) Minute();
        return this;
    }

    public Bench RunTo(DateTimeOffset end) => Run((int)(end - Now).TotalMinutes);

    /// <summary>Somebody at the wall switch.</summary>
    public void Hand(int position)
    {
        Memory.HandAt = Now;
        Device = Device with { State = Device.State with { Position = position } };
    }

    public int? Position => Device.State.Position;

    private void Minute()
    {
        // What is remembered survives a restart at any moment.
        Memory = HomeJson.Read<DeviceMemory>(HomeJson.Write(Memory));
        var device = Device with
        {
            Sky = new Sky(52.52, 13.41) { Gust = _ => Gust, Alerts = Alerts, Temperature = Temperature, MaxToday = Max, Sun = Sunny ? Haze : new Radiation(0, 100, 100), Blind = Blind },
        };
        Judged = RuleEngine.Judge(device, Rules, Memory, Now, Berlin);
        var step = RuleEngine.Drive(device, Judged, Memory, Memory.Real, new RuleSettings(TimeSpan.FromHours(4), PausedUntil, Berlin), Now);
        Decision = step.Decision;
        if (step.Trouble || step.GaveUp) Loud.Add(step);
        if (step.Send is not { } goal) return;
        Sent.Add((Now, goal));
        if (Obeys) Device = Device with { State = goal.Applied(Device.State), EndedAt = Now, EndedWell = true };
    }
}

public class RuleEngineTests
{
    [Fact]
    public void Protection_does_not_rely_on_an_assumed_position()
    {
        // It was sent up in the morning and never said that it arrived; meanwhile somebody may have lowered it at the wall.
        var bench = new Bench { Gust = 60 }.With("wind");
        bench.Device = bench.Device with { State = new DeviceState { Position = 0, PositionAssumed = true } };
        bench.Obeys = false;
        bench.Run(1);
        Assert.Equal(new Goal(0), Assert.Single(bench.Sent).Goal);
        // Confirmed by the system: once is enough, for nobody can tell it better.
        bench.Device = bench.Device with { EndedAt = bench.Now, EndedWell = true };
        bench.Run(60);
        Assert.Single(bench.Sent);
    }

    [Fact]
    public void Comfort_takes_the_assumed_position_and_tries_an_unconfirmed_order_again()
    {
        var bench = new Bench().With("wind").With("sun");
        bench.Device = bench.Device with { State = new DeviceState { Position = 0, PositionAssumed = true } };
        bench.Obeys = false;
        // Up is where it is assumed to be: nothing needs to move.
        bench.Run(5);
        Assert.Empty(bench.Sent);
        bench.Run(8);
        Assert.Equal(100, Assert.Single(bench.Sent).Goal.Position);
        // Sent, assumed to be down, but not confirmed.
        bench.Device = bench.Device with { State = bench.Device.State with { Position = 100, Slats = 50, SlatsAssumed = true }, EndedAt = bench.Now, EndedWell = false };
        bench.Run(6);
        Assert.Equal(2, bench.Sent.Count);
        bench.Device = bench.Device with { EndedAt = bench.Now, EndedWell = true };
        bench.Run(60);
        Assert.Equal(2, bench.Sent.Count);
    }

    private static WeatherAlert Alert(string name, DateTimeOffset from, DateTimeOffset until) => new("1", name, "Amtliche WARNUNG", null, "moderate", from, until);

    [Fact]
    public void Shade_comes_after_ten_minutes_of_sun_and_goes_after_thirty_without()
    {
        var b = new Bench().With("wind").With("sun").Run(10);
        Assert.Empty(b.Sent);
        b.Run(1);
        Assert.Equal((Bench.At(12, 10), new Goal(100, 50)), b.Sent.Single());
        Assert.StartsWith("Unten, weil die Sonne mit ", b.Decision.Why);
        Assert.EndsWith("W/m² aufs Fenster scheint und es draußen 28 °C warm ist.", b.Decision.Why);

        // A cloud of twenty minutes moves nothing.
        b.Sunny = false;
        b.Run(20).Sunny = true;
        Assert.Single(b.Run(60).Sent);
        b.Sunny = false;
        b.Run(30);
        Assert.Single(b.Sent);
        b.Run(1);
        Assert.Equal(new Goal(0), b.Sent[1].Goal);
        Assert.Equal(2, b.Run(120).Sent.Count);
    }

    [Fact]
    public void Each_window_gets_its_shade_when_the_sun_is_there()
    {
        DateTimeOffset Down(int facing)
        {
            var b = new Bench { Now = Bench.At(5, 0), Temperature = 18 };
            b.Device = b.Device with { Facing = facing };
            return b.With("wind").With("sun").RunTo(Bench.At(20, 0)).Sent[0].At;
        }

        // In the morning it is still cool: the heat that is expected counts.
        Assert.InRange(Down(90), Bench.At(5, 0), Bench.At(7, 0));
        Assert.InRange(Down(180), Bench.At(9, 30), Bench.At(12, 0));
        var north = new Bench { Now = Bench.At(8, 0) };
        north.Device = north.Device with { Facing = 0 };
        Assert.Empty(north.With("wind").With("sun").RunTo(Bench.At(18, 0)).Sent);
    }

    [Fact]
    public void A_hazy_sky_keeps_no_blind_down_once_the_sun_is_behind_the_house()
    {
        // East: the sun is gone from 13:10 on, and the sky alone would still give more than the 150 W/m² that end the shade.
        var b = new Bench { Now = Bench.At(7, 0), Haze = new Radiation(300, 380, 700) };
        b.Device = b.Device with { Facing = 90 };
        b.With("wind").With("sun").RunTo(Bench.At(20, 0));
        Assert.Equal([100, 0], b.Sent.Select(s => s.Goal.Position));
        Assert.InRange(b.Sent[1].At, Bench.At(13, 30), Bench.At(13, 50));
    }

    [Fact]
    public void A_cool_day_needs_no_shade()
        => Assert.Empty(new Bench { Temperature = 15, Max = 19 }.With("wind").With("sun").Run(240).Sent);

    [Fact]
    public void Wind_brings_the_blind_up_at_once_and_the_sun_down_again_after_an_hour_of_calm()
    {
        var b = new Bench().With("wind").With("sun").Run(30);
        Assert.Equal(100, b.Position);
        b.Gust = 38;
        b.Run(1);
        Assert.Equal(0, b.Position);
        Assert.Equal("Oben, weil Böen bis 38 km/h erwartet werden.", b.Decision.Why);

        // Between the two thresholds it stays up, and the hour of calm starts anew after every gust.
        b.Gust = 30;
        b.Run(180).Gust = 20;
        b.Run(50).Gust = 27;
        b.Run(5).Gust = 20;
        b.Run(60);
        Assert.Equal(0, b.Position);
        b.Run(2);
        Assert.Equal([100, 0, 100], b.Sent.Select(s => s.Goal.Position));
    }

    [Fact]
    public void A_thunderstorm_warning_counts_three_hours_ahead()
    {
        var b = new Bench().With("wind").With("sun").Run(30);
        b.Alerts = [Alert("STARKES GEWITTER", Bench.At(16, 0), Bench.At(18, 0)), Alert("HITZE", Bench.At(12, 0), Bench.At(23, 0))];
        b.RunTo(Bench.At(13, 0));
        Assert.Equal(100, b.Position);
        b.Run(1);
        Assert.Equal(0, b.Position);
        Assert.StartsWith("Oben, weil vor Starkes Gewitter gewarnt wird. Frei frühestens um ", b.Decision.Why);
        b.RunTo(Bench.At(18, 30));
        Assert.Equal(0, b.Position);
    }

    [Fact]
    public void Protection_goes_before_a_hand_and_comfort_does_not()
    {
        var b = new Bench().With("wind").With("sun").Run(30);
        b.Hand(0);
        b.Run(239);
        Assert.Equal(0, b.Position);
        Assert.Equal(DecisionLevel.Hand, b.Decision.Level);
        b.Run(5);
        Assert.Equal(100, b.Position);

        b.Gust = 50;
        b.Run(1);
        b.Hand(100);
        // It does not fight the hand at the switch second by second.
        Assert.Equal(100, b.Run(1).Position);
        Assert.Equal(0, b.Run(2).Position);
    }

    [Fact]
    public void Without_wind_protection_no_blind_comes_down()
    {
        var b = new Bench().With("wind", mode: RuleMode.Off).With("sun").Run(60);
        Assert.Empty(b.Sent);
        Assert.Contains("kein Windschutz", b.Decision.Why);
        // A shutter does not need it.
        var shutter = new Bench { Device = Bench.Shutter }.With("shutter-heat").Run(60);
        Assert.Equal(new Goal(70), shutter.Sent.Single().Goal);
    }

    [Fact]
    public void Without_fresh_weather_nothing_comes_down_and_in_the_end_everything_goes_up()
    {
        var b = new Bench { Gust = null }.With("wind").With("sun").Run(30);
        Assert.Empty(b.Sent);
        Assert.Contains("frische Wetterdaten fehlen", b.Decision.Why);

        b.Gust = 10;
        b.Run(5);
        Assert.Equal(100, b.Position);
        (b.Gust, b.Alerts) = (null, null);
        b.Run(20);
        Assert.Equal(100, b.Position);
        b.Blind = true;
        b.Run(1);
        Assert.Equal(0, b.Position);
        Assert.Equal("Oben, weil es zu lange keine frischen Wetterdaten gibt.", b.Decision.Why);
    }

    [Fact]
    public void Right_after_a_start_protection_goes_on_and_says_why()
    {
        var b = new Bench { Gust = 60 }.With("wind").Run(5);
        (b.Gust, b.Alerts) = (null, null);
        b.Hand(100);
        Assert.Equal(0, b.Run(3).Position);
        Assert.Equal("Oben, weil gerade frische Werte fehlen.", b.Decision.Why);
        Assert.Equal("frische Werte fehlen noch", b.Judged.Single().Brief);
    }

    [Fact]
    public void The_makers_limit_makes_it_only_more_careful()
    {
        Bench With(int limit) { var b = new Bench { Gust = 30 }; b.Device = b.Device with { WindLimit = limit, State = new DeviceState { Position = 100 } }; return b.With("wind").Run(1); }
        Assert.Equal(0, With(28).Position);
        Assert.Equal(100, With(60).Position);
    }

    [Fact]
    public void A_lock_stops_everything_and_ends_by_itself()
    {
        var b = new Bench { Gust = 60 };
        b.Device = b.Device with { LockedUntil = Bench.At(13, 0), State = new DeviceState { Position = 100 } };
        b.With("wind").RunTo(Bench.At(13, 0));
        Assert.Empty(b.Sent);
        Assert.Equal(DecisionLevel.Locked, b.Decision.Level);
        Assert.Equal(0, b.Run(1).Position);
    }

    [Fact]
    public void In_front_of_a_door_it_never_comes_down_by_itself()
    {
        var b = new Bench();
        b.Device = b.Device with { NeverDown = true };
        Assert.Empty(b.With("wind").With("sun").Run(60).Sent);
        b.Gust = 60;
        b.Hand(100);
        Assert.Equal(0, b.Run(1).Position);
    }

    [Fact]
    public void Protection_insists_and_says_once_that_it_does_not_work()
    {
        var b = new Bench { Gust = 60, Obeys = false };
        b.Device = b.Device with { State = new DeviceState { Position = 100 } };
        b.With("wind").Run(40);
        Assert.InRange(b.Sent.Count, 4, 6);
        Assert.True(b.Loud.Single().Trouble);
        b.Obeys = true;
        b.Run(30);
        Assert.Equal(0, b.Position);

        // The same when the system is not connected: nothing is sent, but somebody has to know.
        var offline = new Bench { Gust = 60 };
        offline.Device = offline.Device with { Ready = false, State = new DeviceState { Position = 100 } };
        offline.With("wind").Run(30);
        Assert.Empty(offline.Sent);
        Assert.Single(offline.Loud);
    }

    [Fact]
    public void A_blind_that_does_not_say_where_it_is_goes_up_once()
    {
        var b = new Bench { Gust = 60, Obeys = false };
        b.Device = b.Device with { State = DeviceState.Unknown };
        b.With("wind").Run(1);
        b.Device = b.Device with { EndedAt = b.Now, EndedWell = true };
        b.Run(120);
        Assert.Single(b.Sent);
        Assert.Empty(b.Loud);
    }

    [Fact]
    public void Comfort_gives_up_after_three_tries()
    {
        var b = new Bench { Obeys = false }.With("wind").With("sun").Run(120);
        Assert.Equal(3, b.Sent.Count);
        Assert.True(b.Loud.Single().GaveUp);
    }

    [Fact]
    public void A_shutter_goes_back_to_where_it_was()
    {
        var b = new Bench { Device = Bench.Shutter };
        b.Device = b.Device with { State = new DeviceState { Position = 20 } };
        b.With("shutter-heat").Run(30).Sunny = false;
        b.Run(60);
        Assert.Equal([70, 20], b.Sent.Select(s => s.Goal.Position));
    }

    [Fact]
    public void The_night_closes_the_shutters_and_the_weekend_sleeps_longer()
    {
        // 15 July 2026 is a Wednesday; the sun sets at about 21:22.
        var b = new Bench { Device = Bench.Shutter, Now = Bench.At(12, 0) }.With("shutter-night").RunTo(Bench.At(12, 0, 20));
        Assert.Equal([100, 0, 100, 0, 100, 0, 100, 0, 100, 0], b.Sent.Select(s => s.Goal.Position));
        Assert.InRange(b.Sent[0].At, Bench.At(21, 30), Bench.At(21, 45));
        Assert.Equal([Bench.At(7, 0, 16), Bench.At(7, 0, 17), Bench.At(9, 0, 18), Bench.At(9, 0, 19), Bench.At(7, 0, 20)], b.Sent.Where(s => s.Goal.Position == 0).Select(s => s.At));
    }

    [Fact]
    public void No_motor_starts_in_the_middle_of_the_night_because_a_pause_is_over()
    {
        // Opened by hand in the evening: stays open, also when the four hours are over at one o'clock.
        var b = new Bench { Device = Bench.Shutter, Now = Bench.At(21, 0) }.With("shutter-night");
        b.Hand(0);
        b.RunTo(Bench.At(6, 0, 16));
        Assert.Empty(b.Sent);

        // Closed by the rule, opened for a moment, closed again by hand: the morning opens it all the same.
        b = new Bench { Device = Bench.Shutter, Now = Bench.At(21, 0) }.With("shutter-night").RunTo(Bench.At(22, 0));
        b.Hand(100);
        b.RunTo(Bench.At(8, 0, 16));
        Assert.Equal([100, 0], b.Sent.Select(s => s.Goal.Position));
        Assert.Equal(Bench.At(7, 0, 16), b.Sent[1].At);
    }

    [Fact]
    public void A_pause_holds_comfort_but_not_protection()
    {
        var b = new Bench { PausedUntil = Bench.At(14, 0) }.With("wind").With("sun").RunTo(Bench.At(14, 0));
        Assert.Empty(b.Sent);
        Assert.Equal(DecisionLevel.Paused, b.Decision.Level);
        Assert.Equal(100, b.Run(1).Position);
        b.PausedUntil = Bench.At(20, 0);
        b.Gust = 60;
        Assert.Equal(0, b.Run(1).Position);
    }

    [Fact]
    public void Switching_a_rule_off_undoes_what_it_did()
    {
        var b = new Bench().With("wind").With("sun").Run(30);
        b.Rules[1] = b.Rules[1] with { Mode = RuleMode.Off };
        Assert.Equal(0, b.Run(1).Position);
        Assert.Equal(2, b.Run(60).Sent.Count);

        // Somebody who closes a blind by hand is left alone when only the wind is watched.
        b.Hand(100);
        b.Run(600);
        Assert.Equal(100, b.Position);
    }

    [Fact]
    public void Times_and_months_limit_comfort()
    {
        var b = new Bench().With("wind").With("sun", s => s with { From = new TimeOnly(14, 0), To = new TimeOnly(15, 0), Months = [7], Days = [DayOfWeek.Wednesday] }).RunTo(Bench.At(17, 0));
        Assert.Equal([Bench.At(14, 10), Bench.At(15, 0)], b.Sent.Select(s => s.At));
        Assert.Empty(new Bench().With("wind").With("sun", s => s with { Months = [6] }).Run(60).Sent);
        Assert.Empty(new Bench().With("wind").With("sun", s => s with { Days = [DayOfWeek.Monday] }).Run(60).Sent);
    }

    [Fact]
    public void Not_at_a_place_means_no_weather_and_no_rule()
    {
        var device = new Bench().Device with { Sky = null };
        var rule = new HomeRule(1, "Wind", RuleLevel.Protection, RuleMode.Active, RuleTemplates.All[0].Spec);
        var memory = new DeviceMemory();
        var step = RuleEngine.Drive(device, RuleEngine.Judge(device, [rule], memory, Bench.At(12, 0), Bench.Berlin), memory, memory.Real, new RuleSettings(TimeSpan.FromHours(4), null, Bench.Berlin), Bench.At(12, 0));
        Assert.Null(step.Send);
    }

    [Theory]
    [InlineData("WINDBÖEN", true)]
    [InlineData("SCHWERE STURMBÖEN", true)]
    [InlineData("ORKANARTIGE BÖEN", true)]
    [InlineData("STARKES GEWITTER", true)]
    [InlineData("FROST", false)]
    [InlineData("LEITERSEILSCHWINGUNGEN", false)]
    [InlineData("STARKE WÄRMEBELASTUNG", false)]
    public void Only_warnings_of_wind_concern_the_blinds(string name, bool wind)
        => Assert.Equal(wind, new WeatherAlert("1", name, "Amtliche WARNUNG vor " + name, null, "minor", null, null).IsWind);

    [Theory]
    // Checked against the service's own values for upright walls in the summer of 2026 (Berlin).
    [InlineData(6, 21, 13, 8, 60.9, 180)]
    [InlineData(12, 21, 12, 5, 14.1, 180)]
    public void The_sun_is_highest_in_the_south(int month, int day, int hour, int minute, double elevation, double azimuth)
    {
        var (e, a) = Sun.Position(new DateTimeOffset(new DateTime(2026, month, day, hour, minute, 0), Bench.Berlin.GetUtcOffset(new DateTime(2026, month, day))), 52.52, 13.41);
        Assert.Equal(elevation, e, 0.15);
        Assert.Equal(azimuth, a, 1.0);
        Assert.Equal(0, Sun.OnWall(new Radiation(800, 0, 0), new DateTimeOffset(2026, 6, 21, 11, 0, 0, TimeSpan.Zero), 52.52, 13.41, 0), 0.001);
    }
}
