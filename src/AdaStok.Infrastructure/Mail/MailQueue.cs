using System.Text.Json;
using System.Threading.Channels;
using AdaStok.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdaStok.Infrastructure.Mail;

/// <summary>Hands one message to a mail server. Throws when the server did not take it.</summary>
public interface IMailTransport
{
    Task DeliverAsync(string to, string subject, string body, CancellationToken cancel);
}

/// <summary>A message that is not sent yet. The text holds secret links, so it is stored encrypted and removed once it is sent.</summary>
public sealed class OutgoingMail
{
    public Guid Id { get; set; }
    public required string Sealed { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextTryAt { get; set; }
    public int Tries { get; set; }
}

/// <summary>
/// Pages only leave a message here. They answer equally fast whether or not an address is known, and a mail server that is
/// down neither breaks a page nor loses the message.
/// </summary>
public sealed class MailQueue(IServiceScopeFactory scopes, IDataProtectionProvider protection, TimeProvider clock) : IMailer
{
    private readonly Channel<bool> _news = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly IDataProtector _protector = protection.CreateProtector("mail");
    private sealed record Letter(string To, string Subject, string Body);

    /// <summary>The links inside work for a day, so a message is worthless after that.</summary>
    private static readonly TimeSpan Life = TimeSpan.FromDays(1);

    public async Task SendAsync(string to, string subject, string body, CancellationToken cancel = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var now = clock.GetUtcNow();
        db.OutgoingMail.Add(new OutgoingMail { Id = Guid.CreateVersion7(), Sealed = _protector.Protect(JsonSerializer.Serialize(new Letter(to, subject, body))), CreatedAt = now, NextTryAt = now });
        await db.SaveChangesAsync(cancel);
        _news.Writer.TryWrite(true);
    }

    /// <summary>Waits until a page leaves a message or some time passed.</summary>
    internal async Task WaitAsync(TimeSpan longest, CancellationToken stop)
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(stop);
        enough.CancelAfter(longest);
        try { await _news.Reader.ReadAsync(enough.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
    }

    /// <summary>Sends what is due, one message at a time. A second copy of the app skips a message that is being sent.</summary>
    public async Task<int> SendDueAsync(IMailTransport transport, ILogger log, CancellationToken cancel = default)
    {
        for (var sent = 0; ;)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancel);
            var now = clock.GetUtcNow();
            var mail = await db.OutgoingMail.FromSql($"SELECT * FROM identity.outgoing_mail WHERE next_try_at <= {now} ORDER BY next_try_at LIMIT 1 FOR UPDATE SKIP LOCKED").SingleOrDefaultAsync(cancel);
            if (mail is null) return sent;
            if (now - mail.CreatedAt > Life)
            {
                log.LogError("A message from {CreatedAt} was given up after {Tries} tries.", mail.CreatedAt, mail.Tries);
                db.Remove(mail);
            }
            else
            {
                try
                {
                    var letter = JsonSerializer.Deserialize<Letter>(_protector.Unprotect(mail.Sealed))!;
                    await transport.DeliverAsync(letter.To, letter.Subject, letter.Body, cancel);
                    db.Remove(mail);
                    sent++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    mail.Tries++;
                    mail.NextTryAt = now + TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, mail.Tries - 1)));
                    // The address and the text stay out of the log.
                    log.LogWarning("A message could not be sent, try {Tries}: {Problem}", mail.Tries, e.GetType().Name);
                }
            }
            await db.SaveChangesAsync(cancel);
            await transaction.CommitAsync(cancel);
        }
    }
}

public sealed class MailSender(MailQueue queue, IMailTransport transport, ILogger<MailSender> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try { await queue.SendDueAsync(transport, log, stopping); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Messages could not be read. The next try is in half a minute."); }
            await queue.WaitAsync(TimeSpan.FromSeconds(30), stopping);
        }
    }
}
