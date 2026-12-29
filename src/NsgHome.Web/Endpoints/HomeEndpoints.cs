using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using NsgHome.Connectors;
using NsgHome.Web.Data;
using NsgHome.Web.Home;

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

        commands.MapPost("/devices/{id:int}", async (int id, HttpContext http, SystemHost systems, CancellationToken ct) =>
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
            return Answer(await systems.SendAsync([id], command, Person(http.User), ct));
        });

        commands.MapPost("/blinds/up", async (HttpContext http, AppDbContext db, SystemHost systems, CancellationToken ct) =>
        {
            // Also the hidden ones: this is what one presses when the wind comes up.
            var blinds = (await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct)).Where(d => d.Kind == DeviceKind.Blind).Select(d => d.Id).ToList();
            if (blinds.Count == 0) return Refused("Es gibt keine Jalousien.");
            return Answer(await systems.SendAsync(blinds, new DeviceCommand { Position = 0 }, Person(http.User), ct));
        });
    }

    private static string? Person(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    private static IResult Answer(string? problem) => problem is null ? Results.NoContent() : Refused(problem);

    private static IResult Refused(string problem) => Results.Json(new { problem }, HomeJson.Options, statusCode: StatusCodes.Status400BadRequest);
}
