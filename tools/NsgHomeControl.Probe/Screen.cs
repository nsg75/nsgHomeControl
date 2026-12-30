using System.Text;
using System.Text.RegularExpressions;

namespace NsgHomeControl.Probe;

public interface IScreen
{
    void Line(string text = "");

    /// <summary>A visible answer, trimmed; empty for just Enter.</summary>
    string Ask(string question);

    /// <summary>An answer that never appears on the screen.</summary>
    string AskSecret(string question);
}

public sealed class ConsoleScreen : IScreen
{
    public void Line(string text = "") => Console.WriteLine(text);

    public string Ask(string question)
    {
        Console.Write(question + " ");
        return Console.ReadLine()?.Trim() ?? "";
    }

    public string AskSecret(string question)
    {
        if (Console.IsInputRedirected) throw new InvalidOperationException("Zugangsdaten nimmt das Programm nur direkt in einem Terminal an (ssh -t).");
        Console.Write(question + " (Eingabe bleibt unsichtbar) ");
        var secret = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0) secret.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return secret.ToString();
    }
}

/// <summary>Everything the program prints passes here, so the output can be shown to someone else.</summary>
public sealed partial class RedactingScreen(IScreen inner) : IScreen
{
    private readonly HashSet<string> _secrets = [];

    public void Line(string text = "") => inner.Line(Clean(text));

    public string Ask(string question) => inner.Ask(Clean(question));

    public string AskSecret(string question)
    {
        var secret = inner.AskSecret(Clean(question));
        Hide(secret);
        return secret;
    }

    public void Hide(string secret)
    {
        if (secret.Length > 0) _secrets.Add(secret);
    }

    public string Clean(string text)
    {
        foreach (var secret in _secrets.OrderByDescending(s => s.Length)) text = text.Replace(secret, "***", StringComparison.OrdinalIgnoreCase);
        return Mail().Replace(BoxPin().Replace(text, "****-****-****"), "***@***");
    }

    [GeneratedRegex(@"\b\d{4}-\d{4}-\d{4}\b")]
    private static partial Regex BoxPin();

    [GeneratedRegex(@"[\w.+-]+@[\w-]+\.[\w.-]+")]
    private static partial Regex Mail();
}
