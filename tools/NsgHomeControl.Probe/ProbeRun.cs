using System.Diagnostics;
using System.Globalization;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Tahoma;
using NsgHomeControl.Connectors.Toshiba;

namespace NsgHomeControl.Probe;

public enum Outcome { Ok, Failed, Skipped }

public sealed record Finding(string System, string Step, Outcome Outcome, string Detail);

/// <summary>The clouds and the patience of a run; a test puts its own here.</summary>
public sealed record ProbeOptions(
    Func<TahomaCloud> Tahoma,
    Func<ToshibaCloud> Toshiba,
    Func<ToshibaLinkAccess, CancellationToken, Task<ToshibaLink>> OpenLink,
    TimeSpan EventPause,
    TimeSpan CommandLimit);

/// <summary>
/// The check before nsgHomeControl is built: do both clouds work from this machine? Reads first, then sends at most one harmless command per system
/// and only after a "ja". Blinds are never lowered, the temperature of the air conditioner is put back. Nothing is stored.
/// </summary>
public sealed class ProbeRun(IScreen output, ProbeOptions options)
{
    private const string Tahoma = "TaHoma", Toshiba = "Toshiba";

    // The box itself and its bridges to other systems: nothing that could be moved.
    private static bool IsRealDevice(TahomaDevice d) => d.Protocol != "internal" && d.UiClass != "ProtocolGateway";

    // Only for these "up" surely means the safe position.
    private static readonly HashSet<string> Raisable = ["RollerShutter", "ExteriorVenetianBlind"];

    private readonly RedactingScreen _screen = new(output);
    private readonly List<Finding> _findings = [];

    public IReadOnlyList<Finding> Findings => _findings;

    public async Task RunAsync(bool tahoma, bool toshiba, CancellationToken ct)
    {
        if (tahoma) await SystemAsync(Tahoma, TahomaAsync, ct);
        if (toshiba) await SystemAsync(Toshiba, ToshibaAsync, ct);
        Summary();
    }

    private async Task SystemAsync(string system, Func<CancellationToken, Task> check, CancellationToken ct)
    {
        _screen.Line();
        _screen.Line($"=== {system} ===");
        try
        {
            await check(ct);
        }
        catch (CloudException ex)
        {
            Note(system, "Abbruch", Outcome.Failed, ex.Message + Hint(ex.Failure));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Note(system, "Abbruch", Outcome.Failed, $"Fehler im Testprogramm: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task TahomaAsync(CancellationToken ct)
    {
        var cloud = options.Tahoma();
        if (!await SignInAsync(Tahoma, "E-Mail des Somfy-Kontos (Enter = überspringen):", cloud.SignInAsync, ct)) return;

        var boxes = await cloud.CountGatewaysAsync(ct);
        Note(Tahoma, "Box finden", boxes > 0 ? Outcome.Ok : Outcome.Failed, $"{boxes} gefunden");

        var devices = (await cloud.GetDevicesAsync(ct)).Where(IsRealDevice).ToList();
        Note(Tahoma, "Geräte lesen", devices.Count > 0 ? Outcome.Ok : Outcome.Failed, $"{devices.Count} gefunden");
        for (var i = 0; i < devices.Count; i++) _screen.Line($"  {i + 1,2}. {Describe(devices[i])}");

        var listener = await cloud.RegisterListenerAsync(ct);
        try
        {
            await cloud.FetchEventsAsync(listener, ct);
            Note(Tahoma, "Änderungen abrufen", Outcome.Ok, "Ereignis-Abruf steht");
            await TahomaCommandAsync(cloud, listener, devices, ct);
        }
        finally
        {
            await QuietlyAsync(token => cloud.UnregisterListenerAsync(listener, token));
        }
    }

    private async Task TahomaCommandAsync(TahomaCloud cloud, string listener, List<TahomaDevice> devices, CancellationToken ct)
    {
        const string step = "Befehl ausführen";
        _screen.Line();
        _screen.Line("Jetzt ein Befehl zur Probe. Das Programm fährt nie etwas herunter.");
        if (!int.TryParse(_screen.Ask("Nummer des Geräts (Enter = überspringen):"), out var number) || number < 1 || number > devices.Count)
        {
            Note(Tahoma, step, Outcome.Skipped, "übersprungen");
            return;
        }

        var device = devices[number - 1];
        var choices = new List<(string Text, TahomaCommand Command)>();
        if (device.Commands.Contains("identify")) choices.Add(("kurz melden, das Gerät bewegt sich ein kleines Stück", new TahomaCommand("identify")));
        if (Raisable.Contains(device.UiClass) && new[] { "up", "open" }.FirstOrDefault(device.Commands.Contains) is { } raise)
            choices.Add(("ganz hochfahren", new TahomaCommand(raise)));
        if (choices.Count == 0)
        {
            Note(Tahoma, step, Outcome.Skipped, "für dieses Gerät gibt es keinen ungefährlichen Testbefehl");
            return;
        }

        for (var i = 0; i < choices.Count; i++) _screen.Line($"  {i + 1} = {choices[i].Text}");
        if (!int.TryParse(_screen.Ask("Welcher Befehl (Enter = überspringen)?"), out var pick) || pick < 1 || pick > choices.Count
            || !Confirm($"„{device.Label}“ {choices[pick - 1].Text}: Ist der Weg frei?"))
        {
            Note(Tahoma, step, Outcome.Skipped, "übersprungen");
            return;
        }

        var watch = Stopwatch.StartNew();
        var execution = await cloud.ExecuteAsync("nsgHomeControl Vorprüfung", device.Url, [choices[pick - 1].Command], ct);
        _screen.Line("  gesendet, warte auf die Rückmeldung …");
        while (watch.Elapsed < options.CommandLimit)
        {
            await Task.Delay(options.EventPause, ct);
            foreach (var e in (await cloud.FetchEventsAsync(listener, ct)).Where(e => e.ExecutionId == execution))
            {
                if (e.NewState == "COMPLETED")
                {
                    Note(Tahoma, step, Outcome.Ok, $"„{device.Label}“ hat nach {watch.Elapsed.TotalSeconds:0} s bestätigt");
                    return;
                }

                if (e.NewState == "FAILED")
                {
                    Note(Tahoma, step, Outcome.Failed, $"„{device.Label}“ meldet einen Fehler: {e.FailureType ?? "ohne Angabe"}");
                    return;
                }
            }
        }

        Note(Tahoma, step, Outcome.Failed, $"nach {watch.Elapsed.TotalSeconds:0} s keine Rückmeldung");
    }

    private async Task ToshibaAsync(CancellationToken ct)
    {
        var cloud = options.Toshiba();
        try
        {
            if (!await SignInAsync(Toshiba, "Benutzername des Toshiba-Kontos (Enter = überspringen):", cloud.SignInAsync, ct)) return;

            var devices = await cloud.GetDevicesAsync(ct);
            Note(Toshiba, "Geräte lesen", devices.Count > 0 ? Outcome.Ok : Outcome.Failed, $"{devices.Count} gefunden");
            foreach (var device in devices)
            {
                _screen.Line($"  {device.Name}: {Describe(device.State)}");
                _screen.Line($"     Modellreihe {device.Model}, Firmware {device.Firmware}");
            }

            var access = await cloud.RegisterAsync(ct);
            _screen.Hide(access.Token);
            await using var link = await options.OpenLink(access, ct);
            Note(Toshiba, "Live-Verbindung", Outcome.Ok, link.Way);
            if (devices.Count > 0) await ToshibaCommandAsync(cloud, link, devices[0], ct);
        }
        finally
        {
            if (cloud.Rejections > 0) Note(Toshiba, "Abweisungen", Outcome.Failed, $"{cloud.Rejections}-mal HTTP 403 in diesem Lauf");
        }
    }

    private async Task ToshibaCommandAsync(ToshibaCloud cloud, ToshibaLink link, ToshibaDevice device, CancellationToken ct)
    {
        const string step = "Befehl ausführen";
        if (device.State.TargetTemperature is not ({ } before and >= ToshibaState.MinTarget and <= ToshibaState.MaxTarget))
        {
            Note(Toshiba, step, Outcome.Skipped, "keine übliche Zieltemperatur gemeldet, darum kein Versuch");
            return;
        }

        var other = before < ToshibaState.MaxTarget ? before + 1 : before - 1;
        _screen.Line();
        _screen.Line("Jetzt ein Befehl zur Probe. Die Klimaanlage wird dabei weder ein- noch ausgeschaltet.");
        if (!Confirm($"Zieltemperatur von „{device.Name}“ kurz von {before} auf {other} °C stellen und wieder zurück?"))
        {
            Note(Toshiba, step, Outcome.Skipped, "übersprungen");
            return;
        }

        try
        {
            await link.SendAsync(device.UniqueId, ToshibaState.OnlyTarget(other), ct);
            _screen.Line("  gesendet, warte auf die Rückmeldung …");
            var answer = await WaitForTargetAsync(cloud, link, device, other, ct);
            Note(Toshiba, step, answer is null ? Outcome.Failed : Outcome.Ok, answer ?? $"{other} °C wurde nicht bestätigt");
        }
        finally
        {
            // Also after Ctrl+C or an error: the setting of the user comes back.
            using var limit = new CancellationTokenSource(options.CommandLimit + TimeSpan.FromSeconds(30));
            string? answer = null;
            await QuietlyAsync(async _ =>
            {
                await link.SendAsync(device.UniqueId, ToshibaState.OnlyTarget(before), limit.Token);
                answer = await WaitForTargetAsync(cloud, link, device, before, limit.Token);
            });
            Note(Toshiba, "Zurückstellen", answer is null ? Outcome.Failed : Outcome.Ok,
                answer is null ? $"nicht bestätigt. Bitte sieh in der Toshiba-App nach, ob wieder {before} °C eingestellt sind" : $"wieder {before} °C");
        }
    }

    /// <summary>Waits for the unit's own report; if none comes, asks the web interface once.</summary>
    private async Task<string?> WaitForTargetAsync(ToshibaCloud cloud, ToshibaLink link, ToshibaDevice device, int target, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(options.CommandLimit);
        try
        {
            await foreach (var update in link.Updates.ReadAllAsync(limit.Token))
            {
                if (string.Equals(update.DeviceUniqueId, device.UniqueId, StringComparison.OrdinalIgnoreCase) && update.State.TargetTemperature == target)
                    return $"{target} °C nach {watch.Elapsed.TotalSeconds:0} s live bestätigt";
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Time is up: the web interface has the last word.
        }

        return (await cloud.GetStateAsync(device.Id, ct)).TargetTemperature == target ? $"{target} °C bestätigt, aber nur auf Nachfrage und nicht live" : null;
    }

    /// <summary>Asks for the account; a wrong password may be corrected once, more could lock the account.</summary>
    private async Task<bool> SignInAsync(string system, string question, Func<string, string, CancellationToken, Task> signIn, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Not even the user name appears: the output is meant to be passed on.
            var user = _screen.AskSecret(question).Trim();
            if (user.Length == 0)
            {
                Note(system, "Anmelden", Outcome.Skipped, "übersprungen");
                return false;
            }

            _screen.Hide(user);
            var password = _screen.AskSecret("Passwort:");
            try
            {
                await signIn(user, password, ct);
                Note(system, "Anmelden", Outcome.Ok, "angemeldet");
                return true;
            }
            catch (CloudException ex) when (ex.Failure == CloudFailure.BadCredentials && attempt == 1)
            {
                _screen.Line($"  {ex.Message} Ein zweiter Versuch ist möglich.");
            }
        }
    }

    private bool Confirm(string question) => _screen.Ask(question + " [ja/nein]").Equals("ja", StringComparison.OrdinalIgnoreCase);

    private void Note(string system, string step, Outcome outcome, string detail)
    {
        _findings.Add(new Finding(system, step, outcome, _screen.Clean(detail)));
        _screen.Line($"{Mark(outcome)} {step}: {detail}");
    }

    private void Summary()
    {
        _screen.Line();
        _screen.Line("=== Ergebnis ===");
        foreach (var f in _findings) _screen.Line($"{Mark(f.Outcome)} {f.System,-8} {f.Step,-20} {f.Detail}");
        _screen.Line();
        _screen.Line("Gespeichert wurde nichts. Die Ausgabe enthält keine Zugangsdaten, du kannst sie weitergeben.");
    }

    private static async Task QuietlyAsync(Func<CancellationToken, Task> action)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await action(limit.Token);
        }
        catch (Exception)
        {
            // Tidying up; what matters is reported where it is called.
        }
    }

    private static string Mark(Outcome outcome) => outcome switch { Outcome.Ok => "[ok]    ", Outcome.Failed => "[FEHLER]", _ => "[--]    " };

    private static string Hint(CloudFailure failure) => failure switch
    {
        CloudFailure.Rejected => " Bitte erst nach einer Stunde wieder versuchen.",
        CloudFailure.BadCredentials => " Bitte prüfe die Anmeldung in der App des Herstellers, bevor du es erneut versuchst.",
        _ => "",
    };

    private static string Describe(TahomaDevice d)
    {
        var parts = new List<string> { $"{d.Label.Trim()}: {d.UiClass}, {d.Protocol}" };
        if (d.Commands.Contains("setClosure") || d.State("core:ClosureState") is not null) parts.Add("Position " + Percent(d.State("core:ClosureState")));
        if (d.Commands.Contains("setOrientation") || d.State("core:SlateOrientationState") is not null) parts.Add("Lamellen " + Percent(d.State("core:SlateOrientationState")));
        if (d.State("io:PriorityLockOriginatorState") is { } locked and not "unknown") parts.Add($"gesperrt durch {locked}");
        if (d.State("core:DiscreteRSSILevelState") is { } signal) parts.Add($"Funk {signal}");
        if (d.Commands.Contains("setClosureAndOrientation")) parts.Add("Position und Lamellen in einem Befehl");
        else if (d.Commands.Contains("setClosure")) parts.Add("genaue Position");
        if (!d.Available) parts.Add("NICHT ERREICHBAR");
        return string.Join(", ", parts);
    }

    /// <summary>io devices report 124 % for "I do not know".</summary>
    private static string Percent(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) && percent is >= 0 and <= 100 ? $"{percent:0} %" : "unbekannt";

    private static string Describe(ToshibaState s) => string.Join(", ", new[]
    {
        s.IsOn switch { true => "an", false => "aus", _ => "Zustand unbekannt" },
        s.Mode is { } mode ? $"Betriebsart {mode}" : null,
        s.TargetTemperature is { } target ? $"Ziel {target} °C" : null,
        s.IndoorTemperature is { } indoor ? $"innen {indoor} °C" : null,
        s.OutdoorTemperature is { } outdoor ? $"außen {outdoor} °C" : null,
        s.Fan is { } fan ? $"Lüfter {fan}" : null,
    }.OfType<string>());
}
