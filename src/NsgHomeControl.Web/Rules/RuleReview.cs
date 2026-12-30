using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Rules;

/// <summary>The time a look back covers.</summary>
public enum ReviewSpan { Month, Quarter, Summer }

public sealed record ReviewEvent(DateTimeOffset At, Goal Goal, string? Rule, string? Reason);

/// <summary>What a device would have done.</summary>
/// <param name="Alarms">How often protection began, also when the device was already up.</param>
public sealed record DeviceReview(string Name, int Downs, TimeSpan Down, int Alarms, TimeSpan Protected, IReadOnlyList<ReviewEvent> Events);

public static class RuleReview
{
    private static readonly TimeSpan Pace = TimeSpan.FromMinutes(10);

    /// <summary>The days of a span, seen from today. The summer is the last one that is over.</summary>
    public static (DateOnly From, DateOnly To) Days(ReviewSpan span, DateOnly today) => span switch
    {
        ReviewSpan.Summer => today.Month > 8 ? (new DateOnly(today.Year, 6, 1), new DateOnly(today.Year, 8, 31)) : (new DateOnly(today.Year - 1, 6, 1), new DateOnly(today.Year - 1, 8, 31)),
        ReviewSpan.Quarter => (today.AddDays(-90), today.AddDays(-1)),
        _ => (today.AddDays(-30), today.AddDays(-1)),
    };

    /// <summary>
    /// Lets the rules run through weather that is over, with the same engine as the real ones. The device starts at the top, obeys at once and
    /// nobody touches it. Official warnings of the past are not known, and how warm the room was neither: such a condition counts as met.
    /// </summary>
    public static DeviceReview Run(RuleDevice device, IReadOnlyList<HomeRule> all, IReadOnlyList<PastHour> hours, double latitude, double longitude, TimeZoneInfo zone)
    {
        var rules = all.Select(r => r with { Spec = r.Spec with { When = [.. r.Spec.When.Where(c => c.Kind != ConditionKind.Indoor)] } }).ToList();
        var state = new DeviceState { Position = 0, Slats = 0 };
        var memory = new DeviceMemory();
        var settings = new RuleSettings(TimeSpan.Zero, null, zone);
        var warmest = hours.GroupBy(h => DayOf(h.At)).ToDictionary(g => g.Key, g => g.Max(h => h.Temperature));
        var events = new List<ReviewEvent>();
        var (downs, down, alarms, protectedFor, alarmed) = (0, TimeSpan.Zero, 0, TimeSpan.Zero, false);

        for (var i = 0; i < hours.Count; i++)
        {
            var hour = hours[i];
            for (var now = hour.At.AddHours(-1) + Pace; now <= hour.At; now += Pace)
            {
                var at = i;
                var seen = device with
                {
                    State = state, LockedUntil = null,
                    Sky = new Sky(latitude, longitude)
                    {
                        Gust = ahead => hours.Skip(at).Take(ahead + 1).Max(h => h.Gust), Alerts = [], Temperature = hour.Temperature, Sun = hour.Sun,
                        MaxToday = warmest[DayOf(hour.At)],
                    },
                };
                var judged = RuleEngine.Judge(seen, rules, memory, now, zone);
                var step = RuleEngine.Drive(seen, judged, memory, memory.Real, settings, now);
                if (step.Decision.By is { } by) memory.Real.Name = by.Rule.Name;
                var alarm = step.Decision.Level == DecisionLevel.Protection;
                if (alarm) protectedFor += Pace;
                if (alarm && !alarmed) alarms++;
                alarmed = alarm;
                if (state.Position > 0) down += Pace;
                if (step.Send is not { } goal) continue;
                if (goal.Position > state.Position) downs++;
                state = goal.Applied(state);
                events.Add(new ReviewEvent(now, goal, step.Decision.By?.Rule.Name ?? memory.Real.Name, step.Decision.By?.Brief ?? "Vorbei"));
            }
        }

        return new DeviceReview(device.Name, downs, down, alarms, protectedFor, events);

        // The value of midnight still belongs to the day before.
        DateTime DayOf(DateTimeOffset end) => TimeZoneInfo.ConvertTime(end.AddMinutes(-1), zone).Date;
    }
}

/// <summary>Past weather, kept for an hour: whoever adjusts a rule looks back again and again.</summary>
public sealed class PastWeather(OpenMeteo openMeteo)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(double, double, DateOnly, DateOnly), (DateTime ReadUtc, IReadOnlyList<PastHour> Hours)> _kept = [];

    public async Task<IReadOnlyList<PastHour>> ReadAsync(Place place, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var key = (place.Latitude, place.Longitude, from, to);
        lock (_gate)
        {
            foreach (var old in _kept.Where(k => DateTime.UtcNow - k.Value.ReadUtc > TimeSpan.FromHours(1)).Select(k => k.Key).ToList()) _kept.Remove(old);
            if (_kept.TryGetValue(key, out var known)) return known.Hours;
        }

        var hours = await openMeteo.GetPastAsync(place.Latitude, place.Longitude, from, to, ct);
        lock (_gate) _kept[key] = (DateTime.UtcNow, hours);
        return hours;
    }
}
