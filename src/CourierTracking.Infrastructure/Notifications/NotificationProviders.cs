using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CourierTracking.Application.Features.Notifications;
using CourierTracking.Domain;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace CourierTracking.Infrastructure.Notifications;

/// <summary>The providers registered at start-up, one per channel at most.</summary>
public sealed class NotificationProviderRegistry(IEnumerable<INotificationProvider> providers) : INotificationProviderRegistry
{
    private readonly Dictionary<NotificationChannel, INotificationProvider> byChannel = providers.GroupBy(p => p.Channel).ToDictionary(g => g.Key, g => g.Last());

    public INotificationProvider? For(NotificationChannel channel) => byChannel.GetValueOrDefault(channel);
}

/// <summary>
/// Development stand-in: writes messages to the log instead of sending them, so the outbox can be tried end to end.
/// Refused outside Development (see NotificationRegistration), because message text can contain codes and names.
/// </summary>
public sealed class LogNotificationProvider(NotificationChannel channel, ILogger<LogNotificationProvider> log) : INotificationProvider
{
    public NotificationChannel Channel => channel;
    public string Name => "Log (development)";
    public bool IsDevelopmentOnly => true;

    public Task<NotificationSendResult> SendAsync(OutgoingNotification m, CancellationToken ct)
    {
        log.LogInformation("DEVELOPMENT ONLY - {Channel} to {Recipient} ({Reference}): {Subject} {Body}", m.Channel, m.Recipient, m.Reference, m.Subject, m.Body);
        return Task.FromResult(NotificationSendResult.Sent("log-" + Guid.NewGuid().ToString("N")[..12]));
    }
}

/// <summary>Email over SMTP (MailKit). Plain-text messages; the server certificate is validated and TLS is required unless configured otherwise.</summary>
public sealed class SmtpEmailProvider(IOptions<EmailProviderOptions> options, ILogger<SmtpEmailProvider> log) : INotificationProvider
{
    public NotificationChannel Channel => NotificationChannel.Email;
    public string Name => "SMTP";
    public bool IsDevelopmentOnly => false;

    public async Task<NotificationSendResult> SendAsync(OutgoingNotification m, CancellationToken ct)
    {
        var o = options.Value;
        var message = new MimeMessage();
        // Host and sender are checked at start-up (NotificationRegistration).
        message.From.Add(new MailboxAddress(o.FromName ?? "", o.FromAddress!));
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId();
        if (!MailboxAddress.TryParse(m.Recipient, out var to)) return NotificationSendResult.Rejected("The recipient email address is not valid.");
        message.To.Add(to);
        message.Subject = m.Subject ?? "";
        message.Body = new TextPart("plain") { Text = m.Body };
        message.Headers.Add("X-Courier-Reference", m.Reference);

        using var client = new SmtpClient { Timeout = o.TimeoutSeconds * 1000 };
        try
        {
            var security = o.Security.ToUpperInvariant() switch
            {
                "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
                "NONE" => SecureSocketOptions.None,
                _ => SecureSocketOptions.StartTls,
            };
            await client.ConnectAsync(o.Host!, o.Port, security, ct);
            if (!string.IsNullOrEmpty(o.Username)) await client.AuthenticateAsync(o.Username, o.Password ?? "", ct);
            await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);
            return NotificationSendResult.Sent(message.MessageId);
        }
        catch (AuthenticationException ex)
        {
            log.LogError(ex, "SMTP authentication failed. Check Notifications:Email credentials.");
            return NotificationSendResult.Transient("The email server rejected the configured credentials.");
        }
        catch (SmtpCommandException ex) when ((int)ex.StatusCode >= 500 && ex.ErrorCode is SmtpErrorCode.RecipientNotAccepted)
        {
            return NotificationSendResult.Rejected($"The email server refused the recipient ({(int)ex.StatusCode}).");
        }
        catch (SmtpCommandException ex)
        {
            // 4xx replies are temporary; other 5xx replies are usually about the message or account and may clear after a fix.
            return (int)ex.StatusCode >= 500 && ex.ErrorCode == SmtpErrorCode.MessageNotAccepted
                ? NotificationSendResult.Rejected($"The email server refused the message ({(int)ex.StatusCode}).")
                : NotificationSendResult.Transient($"The email server returned {(int)ex.StatusCode}.");
        }
        catch (Exception ex) when (ex is SmtpProtocolException or IOException or SocketException or TimeoutException or ServiceNotConnectedException or SslHandshakeException)
        {
            log.LogWarning(ex, "SMTP send failed for {Reference}", m.Reference);
            return NotificationSendResult.Transient("The email server could not be reached.");
        }
    }
}

/// <summary>
/// SMS through the Twilio Programmable Messaging REST API (POST /2010-04-01/Accounts/{sid}/Messages.json, HTTP basic auth).
/// Called with HttpClient so no vendor SDK is needed. 4xx answers other than 429 are permanent; 429 and 5xx are retried.
/// </summary>
public sealed class TwilioSmsProvider(IHttpClientFactory httpFactory, IOptions<SmsProviderOptions> options, ILogger<TwilioSmsProvider> log) : INotificationProvider
{
    public const string HttpClientName = "twilio";

    public NotificationChannel Channel => NotificationChannel.Sms;
    public string Name => "Twilio";
    public bool IsDevelopmentOnly => false;

    public async Task<NotificationSendResult> SendAsync(OutgoingNotification m, CancellationToken ct)
    {
        var o = options.Value;
        var form = new List<KeyValuePair<string, string>> { new("To", m.Recipient), new("Body", m.Body) };
        form.Add(string.IsNullOrWhiteSpace(o.MessagingServiceSid) ? new("From", o.From!) : new("MessagingServiceSid", o.MessagingServiceSid));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"2010-04-01/Accounts/{Uri.EscapeDataString(o.AccountSid!)}/Messages.json")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{o.AccountSid}:{o.AuthToken}")));
        try
        {
            var http = httpFactory.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode) return NotificationSendResult.Sent(ReadString(body, "sid"));
            var detail = $"SMS gateway returned {(int)response.StatusCode}{(ReadString(body, "code") is { } code ? $" (error {code})" : "")}.";
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                log.LogError("Twilio rejected the configured credentials ({Status}). Check Notifications:Sms.", (int)response.StatusCode);
                return NotificationSendResult.Transient(detail);
            }
            return (int)response.StatusCode is >= 400 and < 500 and not 429 ? NotificationSendResult.Rejected(detail) : NotificationSendResult.Transient(detail);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning(ex, "SMS send failed for {Reference}", m.Reference);
            return NotificationSendResult.Transient("The SMS gateway could not be reached.");
        }
    }

    private static string? ReadString(string json, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(property, out var v) ? v.ToString() : null;
        }
        catch (JsonException) { return null; }
    }
}

internal static class Stopwatches
{
    public static int ElapsedMs(long start) => (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
}
