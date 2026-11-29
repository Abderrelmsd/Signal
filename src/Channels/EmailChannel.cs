using System.Net;
using System.Net.Mail;

namespace Signal.Channels;

public sealed class SmtpOptions
{
    /// <summary>e.g. <c>email-smtp.eu-west-1.amazonaws.com</c> for SES.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseStartTls { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "";
    public string? FromName { get; set; }
    public string? MessageIdDomain { get; set; }
    /// <summary>SES configuration set name (sent as <c>X-SES-CONFIGURATION-SET</c>) so delivery events can be routed back to <c>RecordProviderStatusAsync</c>.</summary>
    public string? SesConfigurationSet { get; set; }
}

public interface ISmtpTransport
{
    Task SendAsync(MailMessage message, CancellationToken ct);
}

internal sealed class SystemNetSmtpTransport(SmtpOptions o) : ISmtpTransport
{
    public async Task SendAsync(MailMessage message, CancellationToken ct)
    {
        using var client = new SmtpClient(o.Host, o.Port) { EnableSsl = o.UseStartTls, DeliveryMethod = SmtpDeliveryMethod.Network };
        if (o.Username is not null) client.Credentials = new NetworkCredential(o.Username, o.Password);
        await client.SendMailAsync(message, ct);
    }
}

/// <summary>Email over SMTP (SES-compatible: STARTTLS on 587 with SMTP credentials). The provider message id is the <c>Message-ID</c> we generate.</summary>
public sealed class SmtpEmailChannel(SmtpOptions options, ISmtpTransport? transport = null) : INotificationChannel
{
    private readonly ISmtpTransport _transport = transport ?? new SystemNetSmtpTransport(options);
    public NotificationChannelType Channel => NotificationChannelType.Email;

    public bool IsValidRecipient(string recipient)
        => recipient.Length <= 320 && !recipient.Any(char.IsControl) && MailAddress.TryCreate(recipient, out var a) && a.Address == recipient.Trim();

    public async Task<ChannelSendResult> SendAsync(RenderedMessage message, CancellationToken ct)
    {
        MailMessage mail;
        string messageId;
        try { (mail, messageId) = Build(message); }
        catch (FormatException ex) { throw new ChannelPermanentException($"Invalid email address: {ex.Message}", ex); }

        using (mail)
        {
            try { await _transport.SendAsync(mail, ct); }
            catch (SmtpFailedRecipientException ex) { throw new ChannelPermanentException($"Recipient rejected: {ex.Message}", ex); }
            catch (SmtpException ex) when (IsPermanent(ex.StatusCode)) { throw new ChannelPermanentException($"SMTP {ex.StatusCode}: {ex.Message}", ex); }
        }
        return new ChannelSendResult(messageId);
    }

    internal (MailMessage Mail, string MessageId) Build(RenderedMessage m)
    {
        var domain = options.MessageIdDomain ?? new MailAddress(options.FromAddress).Host;
        var messageId = $"<{Guid.NewGuid():N}@{domain}>";
        var mail = new MailMessage
        {
            From = new MailAddress(options.FromAddress, m.SenderName ?? options.FromName),
            Subject = (m.Subject ?? "").ReplaceLineEndings(" "), // no header injection through subjects
            Body = m.Body, IsBodyHtml = m.IsHtml,
        };
        mail.To.Add(new MailAddress(m.Recipient));
        if (m.ReplyTo is not null) mail.ReplyToList.Add(new MailAddress(m.ReplyTo));
        foreach (var file in m.Attachments ?? [])
        {
            mail.Attachments.Add(new Attachment(new MemoryStream(file.Content, writable: false), file.FileName, file.ContentType));
        }
        mail.Headers.Add("Message-ID", messageId);
        if (options.SesConfigurationSet is not null) mail.Headers.Add("X-SES-CONFIGURATION-SET", options.SesConfigurationSet);
        return (mail, messageId);
    }

    internal static bool IsPermanent(SmtpStatusCode code) => code is SmtpStatusCode.MailboxUnavailable or SmtpStatusCode.UserNotLocalTryAlternatePath
        or SmtpStatusCode.UserNotLocalWillForward or SmtpStatusCode.MailboxNameNotAllowed or SmtpStatusCode.ExceededStorageAllocation
        or SmtpStatusCode.SyntaxError or SmtpStatusCode.CommandUnrecognized or SmtpStatusCode.CommandParameterNotImplemented or SmtpStatusCode.CommandNotImplemented;
}
