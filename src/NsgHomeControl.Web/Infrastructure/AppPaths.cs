namespace NsgHomeControl.Web.Infrastructure;

/// <summary>
/// Where nsgHomeControl keeps what it keeps: <c>/data</c> in the container (<c>NSGHOMECONTROL_DATA_DIR</c>), <c>&lt;content root&gt;/appdata</c> on a
/// development machine – the database and the keys of the cookies and of the stored credentials.
/// </summary>
public sealed class AppPaths(string dataRoot)
{
    public string DataRoot { get; } = Path.GetFullPath(dataRoot);
    public string DatabaseFile => Path.Combine(DataRoot, "nsghomecontrol.db");
    public string KeysDirectory => Path.Combine(DataRoot, "keys");
    public string ConnectionString => $"Data Source={DatabaseFile}";

    public static AppPaths Resolve(IConfiguration configuration, string contentRoot)
        => new(configuration["NSGHOMECONTROL_DATA_DIR"] is { Length: > 0 } dir ? dir : Path.Combine(contentRoot, "appdata"));

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(KeysDirectory);
    }
}
