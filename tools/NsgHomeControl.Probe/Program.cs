using System.Net;
using System.Text;
using NsgHomeControl.Connectors.Tahoma;
using NsgHomeControl.Connectors.Toshiba;
using NsgHomeControl.Probe;

Console.OutputEncoding = Encoding.UTF8;
var only = args is ["--nur", var name] ? name.ToLowerInvariant() : null;
if (args.Length > 0 && only is not ("tahoma" or "toshiba"))
{
    Console.WriteLine("Aufruf: nsghomecontrol-probe [--nur tahoma | --nur toshiba]");
    return 2;
}

Console.WriteLine("nsgHomeControl Vorprüfung: Funktionieren TaHoma und Toshiba von diesem Rechner aus?");
Console.WriteLine("Zugangsdaten bleiben im Arbeitsspeicher und gehen nur an Somfy und Toshiba. Strg+C bricht jederzeit ab.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // The first Ctrl+C lets the run tidy up (put the temperature back), the second ends it at once.
    e.Cancel = !stop.IsCancellationRequested;
    stop.Cancel();
};

// No cookies: the TaHoma cloud refuses a request that carries a session cookie and a token at once.
using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.All });
http.Timeout = TimeSpan.FromSeconds(20);

var run = new ProbeRun(new ConsoleScreen(), new ProbeOptions(
    () => new TahomaCloud(http), () => new ToshibaCloud(http), ToshibaLink.OpenAsync, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60)));
try
{
    await run.RunAsync(only != "toshiba", only != "tahoma", stop.Token);
    return run.Findings.Any(f => f.Outcome == Outcome.Failed) ? 1 : 0;
}
catch (OperationCanceledException)
{
    Console.WriteLine("Abgebrochen.");
    return 130;
}
