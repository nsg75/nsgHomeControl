using System.Reflection;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using NsgHome.Connectors;
using NsgHome.Web.Data;
using NsgHome.Web.Home;
using NsgHome.Web.Infrastructure;

namespace NsgHome.Web.Platform;

/// <summary>
/// nsgHome as the Mat apps describe themselves (MatDesign docs/PLATFORM.md): the MatApiDefinition at <c>/api</c> with the tiles MatOS shows, the
/// health of the app and that it signs people in through MatIdentity.
/// </summary>
public sealed class HomePlatform(AppDbContext db, HomeState state, AppPaths paths) : IMatPlatformState, IMatPlatformHealth
{
    public const string AppId = "nsghome";
    public const string Accent = "#9a5412";

    public static string Version
        => typeof(HomePlatform).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
           ?? typeof(HomePlatform).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static void Describe(MatPlatformBuilder o)
    {
        o.App(AppId, "nsgHome", o.T("Jalousien, Rollläden und Klimaanlage an einer Stelle bedienen.", "Operate blinds, shutters and the air conditioner in one place."),
            Version, "/icon.svg", Accent);
        o.Tile("blinds", o.T("Jalousien unten", "Blinds down"), icon: "sidebar");
        o.Tile("gust", o.T("Böen", "Gusts"), icon: "activity", unit: "km/h");
        o.LinkAction("open", o.T("Geräte bedienen", "Operate devices"), "sliders", "/");
        o.Page("overview", o.T("Übersicht", "Overview"), "dashboard",
            MatSection.Tiles("blinds", "gust"),
            MatSection.Actions("open"));
        o.Role("admin", o.T("Administrator", "Administrator"));
        o.Role("user", o.T("Benutzer", "User"));
        o.Consumes("identity.oidc", optional: true, label: o.T("Anmeldung", "Sign-in"));
        o.Consumes("mail.smtp", optional: true, label: o.T("Nachrichten per Mail", "Messages by mail"));
        o.Consumes("notify", optional: true, label: o.T("Benachrichtigungen", "Notifications"));
        o.Launcher(AppId, "nsgHome", "/icon.svg", "/");
    }

    public async Task<IReadOnlyDictionary<string, MatStateValue>> GetStateAsync(MatPlatformCall call, CancellationToken ct)
    {
        var devices = (await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct)).Where(d => d.Kind == DeviceKind.Blind).ToList();
        var positions = devices.Select(d => state.Device(d.Id)?.State.Position).ToList();
        var gusts = (await db.Places.AsNoTracking().Select(p => p.Id).ToListAsync(ct)).Select(id => state.Weather(id)?.Gust).Max();
        return new Dictionary<string, MatStateValue>
        {
            // A blind that does not say where it is counts as down.
            ["blinds"] = new(positions.Count(p => p is not 0)),
            ["gust"] = new(gusts is { } g ? (int)Math.Round(g) : null),
        };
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
