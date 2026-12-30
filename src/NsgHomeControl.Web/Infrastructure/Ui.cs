using System.Globalization;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Infrastructure;

/// <summary>The icons of every page, inline: the sprite of MatUi, read once, and the few signs MatUi does not have (blind, snowflake ...).</summary>
public sealed class IconSprite(IWebHostEnvironment env)
{
    private readonly Lazy<HtmlString> _sprite = new(() => new HtmlString(
        File.ReadAllText(Path.Combine(env.WebRootPath, "matui", "matui-icons.svg")) + File.ReadAllText(Path.Combine(env.WebRootPath, "icons-home.svg"))));

    public HtmlString Html => _sprite.Value;
}

/// <summary>Small helpers for the markup of MatUi and the numbers of the pages (German).</summary>
public static class Ui
{
    public static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>The icons of wwwroot/icons-home.svg; every other name is one of MatUi's.</summary>
    private static readonly HashSet<string> Own = ["blind", "shutter", "ac", "snow", "flame", "drop", "wind"];

    public static HtmlString Icon(string name, string? cssClass = null)
        => new($"<svg class=\"mat-icon{(cssClass is null ? "" : " " + cssClass)}\" aria-hidden=\"true\"><use href=\"#{(Own.Contains(name) ? "nsh" : "mat")}-i-{HtmlEncoder.Default.Encode(name)}\"></use></svg>");

    /// <summary>A time in the time zone of the app (TZ, Europe/Berlin in the container).</summary>
    public static DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    /// <summary>"14:10" today, else "28.12. 14:10".</summary>
    public static string Moment(DateTime? utc)
    {
        if (utc is null) return "–";
        var local = ToLocal(utc.Value);
        return local.ToString(local.Date == DateTime.Now.Date ? "HH:mm" : "dd.MM. HH:mm", De);
    }

    public static string Moment(DateTimeOffset? at) => Moment(at?.UtcDateTime);

    public static string Day(DateTime local)
        => (DateTime.Now.Date - local.Date).Days switch { 0 => "Heute", 1 => "Gestern", _ => local.ToString("dddd, d. MMMM", De) };

    public static string Whole(double? value, string unit) => value is { } v ? Math.Round(v, MidpointRounding.AwayFromZero).ToString("0", De) + " " + unit : "–";

    /// <summary>How a line of the history ended, as a small pill; nothing for a mere note.</summary>
    public static IHtmlContent Outcome(EntryOutcome outcome)
    {
        var (css, text) = outcome switch
        {
            EntryOutcome.Sent => ("mat-pill--busy mat-pill--info", "Läuft"),
            EntryOutcome.Done => ("mat-pill--ok", "Bestätigt"),
            EntryOutcome.Failed => ("mat-pill--error", "Fehlgeschlagen"),
            EntryOutcome.Replaced => ("", "Abgelöst"),
            EntryOutcome.Unknown => ("mat-pill--warn", "Unklar"),
            EntryOutcome.Problem => ("mat-pill--error", "Störung"),
            EntryOutcome.Observed => ("mat-pill--accent", "Beobachtet"),
            _ => ("", ""),
        };
        return text.Length == 0 ? HtmlString.Empty : new HtmlString($"<span class=\"mat-pill {css}\">{HtmlEncoder.Default.Encode(text)}</span>");
    }
}
