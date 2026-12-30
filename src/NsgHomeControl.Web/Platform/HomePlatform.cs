using System.Reflection;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Platform;

/// <summary>
/// nsgHomeControl as the Mat apps describe themselves (MatDesign docs/PLATFORM.md): the MatApiDefinition at <c>/api</c> with the tiles MatOS shows, the
/// health of the app, the few things one does in a hurry and that it signs people in through MatIdentity.
/// </summary>
public sealed class HomePlatform(AppDbContext db, HomeState state, AppPaths paths, Operator op, RuleHost rules) : IMatPlatformState, IMatPlatformHealth, IMatPlatformActions
{
    /// <summary>For so long the button in MatOS lets the comfort rules rest.</summary>
    private const int PauseHours = 8;

    public const string AppId = "nsghomecontrol";
    public const string Accent = "#9a5412";

    public static string Version
        => typeof(HomePlatform).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
           ?? typeof(HomePlatform).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static void Describe(MatPlatformBuilder o)
    {
        o.App(AppId, "nsgHomeControl", o.T("Jalousien, Rollläden und Klimaanlage an einer Stelle bedienen.", "Operate blinds, shutters and the air conditioner in one place."),
            Version, "/icon.svg", Accent);
        o.Tile("blinds", o.T("Jalousien unten", "Blinds down"), icon: "sidebar");
        o.Tile("gust", o.T("Böen", "Gusts"), icon: "activity", unit: "km/h");
        o.Tile("protection", o.T("Schutz aktiv", "Protection active"), "text", "shield");
        o.Tile("indoor", o.T("Raumtemperatur", "Room temperature"), icon: "home", unit: "°C");
        o.LinkAction("open", o.T("Geräte bedienen", "Operate devices"), "sliders", "/");
        o.PostAction("blindsUp", o.T("Alle Jalousien hoch", "Raise all blinds"), "arrow-up", o.T("Alle Außenjalousien fahren ganz hoch.", "All outside blinds go all the way up."));
        o.PostAction("pause", o.T($"Automatik {PauseHours} Stunden pausieren", $"Pause automation for {PauseHours} hours"), "pause");
        o.PostAction("resume", o.T("Automatik fortsetzen", "Resume automation"), "play");
        o.Page("overview", o.T("Übersicht", "Overview"), "dashboard",
            MatSection.Tiles("blinds", "gust", "protection", "indoor"),
            MatSection.Actions("open", "blindsUp", "pause", "resume"));
        o.Role("admin", o.T("Administrator", "Administrator"));
        o.Role("user", o.T("Benutzer", "User"));
        o.Consumes("identity.oidc", optional: true, label: o.T("Anmeldung", "Sign-in"));
        o.Consumes("mail.smtp", optional: true, label: o.T("Nachrichten per Mail", "Messages by mail"));
        o.Consumes("notify", optional: true, label: o.T("Benachrichtigungen", "Notifications"));
        o.Launcher(AppId, "nsgHomeControl", "/icon.svg", "/");
        o.QuickAction(AppId, o.T("Alle Jalousien hoch", "Raise all blinds"), "arrow-up", action: "blindsUp");
        o.QuickAction(AppId, o.T($"Automatik {PauseHours} Stunden pausieren", $"Pause automation for {PauseHours} hours"), "pause", action: "pause");
    }

    public async Task<IReadOnlyDictionary<string, MatStateValue>> GetStateAsync(MatPlatformCall call, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct);
        var positions = devices.Where(d => d.Kind == DeviceKind.Blind).Select(d => state.Device(d.Id)?.State.Position).ToList();
        // What was measured before an outage says nothing about now. With several rooms the warmest counts.
        var indoor = devices.Where(d => state.System(d.SystemId)?.Phase == SystemPhase.Online && state.Device(d.Id)?.Available == true).Max(d => state.Device(d.Id)!.State.Indoor);
        var held = state.Protected;
        var gusts = (await db.Places.AsNoTracking().Select(p => p.Id).ToListAsync(ct)).Select(id => state.Weather(id)?.Gust).Max();
        return new Dictionary<string, MatStateValue>
        {
            // A blind that does not say where it is counts as down.
            ["blinds"] = new(positions.Count(p => p is not 0)),
            ["gust"] = new(gusts is { } g ? (int)Math.Round(g) : null),
            ["protection"] = held > 0 ? new(call.T(held == 1 ? "1 Gerät" : $"{held} Geräte", held == 1 ? "1 device" : $"{held} devices"), "warn") : new(call.T("Nein", "No")),
            ["indoor"] = new(indoor),
        };
    }

    /// <summary>What one does in a hurry, without opening the app. In the history it stands as done by MatOS.</summary>
    public async Task<MatActionResult?> RunActionAsync(string id, MatPlatformCall call, CancellationToken ct)
    {
        switch (id)
        {
            case "blindsUp":
                var problem = await op.BlindsUpAsync("MatOS", ct);
                return new MatActionResult(problem is null, problem ?? call.T("Alle Jalousien fahren hoch.", "All blinds are going up."));
            case "pause":
                var until = DateTime.UtcNow.AddHours(PauseHours);
                await rules.PauseAsync(until, "MatOS", ct);
                return new MatActionResult(true, call.T($"Die Automatik ist bis {Ui.Moment(until)} pausiert. Der Windschutz läuft weiter.", $"Automation is paused until {Ui.Moment(until)}. Wind protection goes on."));
            case "resume":
                await rules.PauseAsync(null, "MatOS", ct);
                return new MatActionResult(true, call.T("Die Automatik läuft wieder.", "Automation is running again."));
            default:
                return null;
        }
    }

    public async Task<IReadOnlyList<MatHealthCheck>> CheckHealthAsync(MatPlatformCall call, CancellationToken ct)
    {
        var checks = new List<MatHealthCheck>();
        try
        {
            var probe = Path.Combine(paths.DataRoot, ".health");
            await File.WriteAllTextAsync(probe, "ok", ct);
            File.Delete(probe);
            checks.Add(new MatHealthCheck("data", "ok"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            checks.Add(new MatHealthCheck("data", "down", call.T("Der Datenordner ist nicht beschreibbar: ", "The data folder is not writable: ") + ex.Message));
        }

        // An outage at a vendor is not a broken app: "degraded", and MatOS does not restart it for that. Anyone can read this answer, so it
        // does not say which vendor.
        var bad = (await db.Systems.AsNoTracking().Select(s => s.Id).ToListAsync(ct)).Any(id => state.System(id)?.Phase is SystemPhase.Waiting or SystemPhase.Refused);
        checks.Add(new MatHealthCheck("systems", bad ? "degraded" : "ok", bad ? call.T("Ein System ist nicht verbunden.", "A system is not connected.") : null));
        return checks;
    }
}
