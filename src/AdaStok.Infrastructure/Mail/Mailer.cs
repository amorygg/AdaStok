using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Logging;

namespace AdaStok.Infrastructure.Mail;

public interface IMailer
{
    Task SendAsync(string to, string subject, string body, CancellationToken cancel = default);
}

public sealed class SmtpSettings
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 587;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = "";
}

public sealed class SmtpMailer(SmtpSettings settings) : IMailTransport
{
    public async Task DeliverAsync(string to, string subject, string body, CancellationToken cancel)
    {
        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = true, Timeout = 30_000, Credentials = new NetworkCredential(settings.User, settings.Password) };
        using var message = new MailMessage(settings.From, to, subject, body);
        await client.SendMailAsync(message, cancel);
    }
}

/// <summary>Development only. Prints the message, including its secret link, in the server window.</summary>
public sealed class LogMailer(ILogger<LogMailer> log) : IMailTransport
{
    public Task DeliverAsync(string to, string subject, string body, CancellationToken cancel)
    {
        log.LogInformation("Email to {To}\n{Subject}\n\n{Body}", to, subject, body);
        return Task.CompletedTask;
    }
}
