using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using NsgHome.Connectors;
using NsgHome.Web.Data;
using NsgHome.Web.Home;
using NsgHome.Web.Rules;

namespace NsgHome.Web.Endpoints;

/// <summary>What the overview asks for and sends while it is open. Everyone who may sign in may operate the devices.</summary>
public static class HomeEndpoints
{
    public const string CommandLimit = "commands";

    public static void MapHomeEndpoints(this WebApplication app)
    {
        var home = app.MapGroup("/home").RequireAuthorization();

        home.MapGet("/state", async (HomeViewer viewer, CancellationToken ct) =>
        {
            var overview = await viewer.ReadAsync(ct);
            return Results.Json(new { overview.Layout, overview.Top, devices = overview.Cards.Select(c => c.Now) }, HomeJson.Options);
        });

        var commands = home.MapGroup("").RequireRateLimiting(CommandLimit).AddEndpointFilter(async (context, next) =>
        {
            try
            {
                await context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Refused("Die Seite ist veraltet. Bitte lade sie neu.");
            }

            return await next(context);
        });

        commands.MapPost("/devices/{id:int}", async (int id, HttpContext http, SystemHost systems, HomeState state, CancellationToken ct) =>
        {
            DeviceCommand? command;
            try
            {
                command = await JsonSerializer.DeserializeAsync<DeviceCommand>(http.Request.Body, HomeJson.Options, ct);
            }
            catch (JsonException)
            {
                command = null;
            }

            if (command is null) return Refused("Diesen Befehl versteht nsgHome nicht.");
            // Up is always allowed under protection, but not for a locked device. Stop works whatever happens.
            if (state.Rules(id) is { Protected: { } reason } rules && !command.Stop && (rules.Locked || command.Position is not 0)) return Refused(reason);
            return Answer(await systems.SendAsync([id], command, Origin.Of(Person(http.User)), ct));
        });

        // The rules take a device over again that somebody had operated.
        commands.MapPost("/devices/{id:int}/resume", async (int id, RuleHost rules, CancellationToken ct) =>
        {
            await rules.ResumeAsync(id, ct);
            return Results.NoContent();
        });

        // Everyone may let the comfort rules rest; protection goes on.
        commands.MapPost("/automation/{hours:int:range(0,72)}", async (int hours, HttpContext http, RuleHost rules, CancellationToken ct) =>
        {
            await rules.PauseAsync(hours == 0 ? null : DateTime.UtcNow.AddHours(hours), Person(http.User), ct);
            return Results.NoContent();
        });

        commands.MapPost("/automation/off", async (HttpContext http, RuleHost rules, CancellationToken ct) =>
        {
            await rules.PauseAsync(new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc), Person(http.User), ct);
            return Results.NoContent();
        });

        commands.MapPost("/blinds/up", async (HttpContext http, AppDbContext db, SystemHost systems, CancellationToken ct) =>
        {
            // Also the hidden ones: this is what one presses when the wind comes up.
            var blinds = (await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct)).Where(d => d.Kind == DeviceKind.Blind).ToList();
            if (blinds.Count == 0) return Refused("Es gibt keine Jalousien.");
            // Somebody may be standing on a ladder in front of a locked one.
            var free = blinds.Where(d => !(d.LockedUntilUtc > DateTime.UtcNow)).ToList();
            if (free.Count == 0) return Refused("Alle Jalousien sind gesperrt.");
            var problem = await systems.SendAsync([.. free.Select(d => d.Id)], new DeviceCommand { Position = 0 }, Origin.Of(Person(http.User)), ct);
            return Answer(problem ?? (free.Count < blinds.Count ? $"Gesperrt und nicht gefahren: {Words.List(blinds.Except(free).Select(d => d.Name))}." : null));
        });
    }

    private static string? Person(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    private static IResult Answer(string? problem) => problem is null ? Results.NoContent() : Refused(problem);

    private static IResult Refused(string problem) => Results.Json(new { problem }, HomeJson.Options, statusCode: StatusCodes.Status400BadRequest);
}
