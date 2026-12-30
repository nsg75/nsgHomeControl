using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Pages.Admin.Devices;

/// <summary>Every device of every system, also the hidden ones and those that are gone.</summary>
public sealed class IndexModel(AppDbContext db, HomeState state) : PageModel
{
    public List<Device> Devices { get; private set; } = [];
    public List<DeviceGroup> Groups { get; private set; } = [];

    public string Status(Device device)
    {
        if (device.Gone) return "Nicht mehr vorhanden";
        var live = state.Device(device.Id);
        var text = Words.State(HomeJson.Read<DeviceFeatures>(device.Features), live?.State ?? HomeJson.Read<DeviceState>(device.State));
        if (state.System(device.SystemId)?.Phase != SystemPhase.Online) return "Nicht verbunden";
        return live?.Available == true ? text : "Nicht erreichbar";
    }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var order = StringComparer.Create(Ui.De, true);
        Devices = [.. (await db.Devices.AsNoTracking().Include(d => d.System).Include(d => d.Room).ThenInclude(r => r!.Place).ToListAsync(ct)).OrderBy(d => d.Gone).ThenBy(d => d.Name, order)];
        Groups = [.. (await db.Groups.AsNoTracking().Include(g => g.Devices).ToListAsync(ct)).OrderBy(g => g.Name, order)];
    }
}
