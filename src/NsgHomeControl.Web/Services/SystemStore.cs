using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Services;

/// <summary>
/// The credentials of the systems. They are stored encrypted (ASP.NET Data Protection, its keys are in the data folder) and leave this class
/// only towards a connector, never towards a page.
/// </summary>
public sealed class SystemStore(IServiceScopeFactory scopes, IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("nsghomecontrol.systems.v1");

    public string Protect(IReadOnlyDictionary<string, string> settings) => _protector.Protect(JsonSerializer.Serialize(settings));

    /// <summary>What was entered; empty when nothing is stored or the keys of the data folder are gone (a new volume): then it has to be entered again.</summary>
    public IReadOnlyDictionary<string, string> Settings(HomeSystem system)
        => Open(system.Settings) is { } json ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [] : [];

    public bool IsComplete(HomeSystem system, ConnectorType type)
    {
        var settings = Settings(system);
        return type.Fields.All(f => !string.IsNullOrEmpty(settings.GetValueOrDefault(f.Key)));
    }

    public IConnectorMemory Memory(int systemId) => new StoredMemory(this, systemId);

    private string? Open(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        try
        {
            return _protector.Unprotect(secret);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private sealed class StoredMemory(SystemStore store, int systemId) : IConnectorMemory
    {
        public string? Load()
        {
            using var scope = store.CreateScope(out var db);
            return store.Open(db.Systems.AsNoTracking().Where(s => s.Id == systemId).Select(s => s.Memory).FirstOrDefault());
        }

        public void Save(string? value)
        {
            var secret = value is null ? null : store._protector.Protect(value);
            using var scope = store.CreateScope(out var db);
            db.Systems.Where(s => s.Id == systemId).ExecuteUpdate(s => s.SetProperty(x => x.Memory, secret));
        }
    }

    private IServiceScope CreateScope(out AppDbContext db)
    {
        var scope = scopes.CreateScope();
        db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return scope;
    }
}
