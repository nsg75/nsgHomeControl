using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Services;

/// <summary>
/// Reaches the administrators outside the app: a notification of MatOS (capability <c>notify</c>: <c>MATOS_NOTIFY_URL</c>,
/// <c>MATOS_NOTIFY_TOKEN</c>) and a mail through MatSMTP (<c>MATSMTP_*</c>). Without these variables it does nothing, quietly. Nothing waits for
/// it: a message must not hold up the wind protection.
/// </summary>
public sealed class Notifier(IConfiguration configuration, IHttpClientFactory http, IServiceScopeFactory scopes, MatPlatformSettings platform, ILogger<Notifier> logger)
{
    private string? NotifyUrl => configuration["MATOS_NOTIFY_URL"] is { Length: > 0 } u ? u.TrimEnd('/') : null;
    private string? NotifyToken => configuration["MATOS_NOTIFY_TOKEN"] is { Length: > 0 } t ? t : null;
    private string? Link => platform.AppPublicUrl is { Length: > 0 } url ? url.TrimEnd('/') + "/" : null;

    public bool CanNotify => NotifyUrl is not null && NotifyToken is not null;
    public bool CanMail => MatSmtpSettings.From(configuration) is { IsConfigured: true, UseTls: false };

    /// <summary>Sends a message in the background.</summary>
    /// <param name="key">A second message with the same key goes into the open notification.</param>
    public void Post(string key, string title, string text, string severity = "warning") => _ = QuietlyAsync(async () =>
    {
        logger.LogInformation("Message: {Title}", title);
        await Task.WhenAll(QuietlyAsync(() => NotifyAsync(key, title, text, severity)), QuietlyAsync(() => MailAsync(title, text)));
    });

    /// <summary>What a message was about is over.</summary>
    public void Resolve(string key) => _ = QuietlyAsync(async () =>
    {
        if (!CanNotify) return;
        using var client = Client();
        using var response = await client.PostAsJsonAsync(NotifyUrl + "/resolve", new { key });
        if (!response.IsSuccessStatusCode) logger.LogWarning("MatOS did not take the end of a notification: {Status}", (int)response.StatusCode);
    });

    private async Task NotifyAsync(string key, string title, string text, string severity)
    {
        if (!CanNotify) return;
        using var client = Client();
        using var response = await client.PostAsJsonAsync(NotifyUrl, new { title, text, severity, link = Link, key, audience = "admins" });
        if (!response.IsSuccessStatusCode) logger.LogWarning("MatOS did not take the notification: {Status}", (int)response.StatusCode);
    }

    private async Task MailAsync(string subject, string text)
    {
        // System.Net.Mail knows STARTTLS only; MatSMTP inside the Docker network uses none or starttls.
        if (!CanMail) return;
        var smtp = MatSmtpSettings.From(configuration);
        List<string> recipients;
        await using (var scope = scopes.CreateAsyncScope())
        {
            recipients = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Role == Roles.Admin && u.Email != null && u.Email != "").Select(u => u.Email!).Distinct().ToListAsync();
        }

        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseStartTls, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 15000 };
        if (smtp.HasCredentials) client.Credentials = new NetworkCredential(smtp.Username, smtp.Password);
        foreach (var to in recipients)
        {
            using var message = new MailMessage(smtp.FromAddress ?? "nsghomecontrol@localhost", to, subject, text + (Link is { } link ? $"\n\n{link}" : "") + "\n\n– nsgHomeControl");
            await client.SendMailAsync(message);
        }
    }

    private async Task QuietlyAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            logger.LogWarning("A message could not be sent: {Error}", ex.Message);
        }
    }

    private HttpClient Client()
    {
        var client = http.CreateClient("notify");
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", NotifyToken);
        return client;
    }
}
