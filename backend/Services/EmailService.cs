using System.Text;
using System.Text.Json;
using BoardRoom.Api.Data;
using BoardRoom.Api.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace BoardRoom.Api.Services;

public record EmailLink(string Label, string Url);

/// <summary>A mail recipient: either a registered User or an ExternalContact.</summary>
public record EmailRecipient(Guid? UserId, Guid? ContactId, string Name, string Email)
{
    public static EmailRecipient ForUser(User u) => new(u.Id, null, u.Name, u.Email);
    public static EmailRecipient ForContact(ExternalContact c) => new(null, c.Id, c.Name, c.Email);
}

public interface IEmailService
{
    /// <summary>
    /// Sends ONE individual email per recipient (never BCC) using the OWNING COMPANY's active
    /// SMTP configuration or Transactional API from CompanyMailSettings.
    /// </summary>
    Task SendAsync(Guid companyId, EmailRecipient recipient, string subject, string templateKey, string htmlBody,
                   IReadOnlyList<EmailLink> links, IEnumerable<(string fileName, byte[] content, string mime)>? attachments = null,
                   Guid? senderUserId = null,
                   CancellationToken ct = default);

    /// <summary>
    /// Runs a live handshake check for custom settings (SMTP or API APIs) before saving.
    /// </summary>
    Task SendTestAsync(ResolvedMailSettings settings, EmailRecipient recipient, string subject, string htmlBody, CancellationToken ct = default);
}

/// <summary>Resolved, decrypted SMTP / API settings ready for use.</summary>
public record ResolvedMailSettings(
    string Provider, string Host, int Port, string Username, string Password,
    string FromAddress, string FromName,
    string? ReplyToAddress = null, string? ReplyToName = null);

/// <summary>Resolves a company's mail configuration at runtime: uses company settings when HasCustomMail is true, otherwise falls back to environment variables.</summary>
public class MailSettingsResolver
{
    public const string ProtectorPurpose = "BoardRoom.CompanyMailSettings.Password";
    private readonly AppDbContext _db;
    private readonly IDataProtector _protector;
    private readonly IConfiguration _cfg;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MailSettingsResolver> _log;

    public MailSettingsResolver(
        AppDbContext db,
        IDataProtectionProvider dp,
        IConfiguration cfg,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MailSettingsResolver> log)
    {
        _db = db;
        _protector = dp.CreateProtector(ProtectorPurpose);
        _cfg = cfg;
        _httpContextAccessor = httpContextAccessor;
        _log = log;
    }

    public string Protect(string plaintext) => string.IsNullOrEmpty(plaintext) ? "" : _protector.Protect(plaintext);
    public string Unprotect(string cipher) => string.IsNullOrEmpty(cipher) ? "" : _protector.Unprotect(cipher);

    /// <summary>
    /// Formats a company name so that each word's first letter is capitalized (Title Case).
    /// </summary>
    public static string FormatTitleCase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var words = text.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Length == 1)
                words[i] = char.ToUpper(w[0], culture).ToString();
            else
                words[i] = char.ToUpper(w[0], culture) + w.Substring(1).ToLower(culture);
        }
        return string.Join(" ", words);
    }

    private Guid? GetCurrentUserId()
    {
        try
        {
            var user = _httpContextAccessor.HttpContext?.User;
            if (user is null) return null;
            var val = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(val, out var id) ? id : null;
        }
        catch
        {
            return null;
        }
    }

    private string? GetCurrentUserEmail()
    {
        try
        {
            var user = _httpContextAccessor.HttpContext?.User;
            if (user is null) return null;
            return user.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;
        }
        catch
        {
            return null;
        }
    }

    private string? GetCurrentUserName()
    {
        try
        {
            var user = _httpContextAccessor.HttpContext?.User;
            if (user is null) return null;
            return user.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
        }
        catch
        {
            return null;
        }
    }

    private string? FirstNonEmptyConfig(params string[] keys)
    {
        foreach (var k in keys)
        {
            var val = _cfg[k];
            if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
        }
        return null;
    }

    /// <summary>
    /// Resolves the system-wide default mail configuration from environment variables.
    /// For the environment mailing option:
    /// - FromAddress uses the configured SMTP_FROM_ADDRESS (so SPF/DKIM/DMARC pass on Gmail/Outlook).
    /// - FromName uses the company name in Title Case.
    /// - ReplyToAddress uses the active user's email so replies go directly to the user.
    /// </summary>
    public ResolvedMailSettings? GetSystemDefaultSettings(string? companyName = null, string? activeUserEmail = null, string? activeUserName = null)
    {
        var provider = FirstNonEmptyConfig("Mail:Provider", "MAIL_PROVIDER") ?? "SMTP";
        var host = FirstNonEmptyConfig("Mail:Host", "SMTP_HOST", "MAIL_HOST") ?? "";

        var portStr = FirstNonEmptyConfig("Mail:Port", "SMTP_PORT", "MAIL_PORT") ?? "587";
        int.TryParse(portStr, out var port);
        if (port <= 0) port = 587;

        var username = FirstNonEmptyConfig("Mail:Username", "SMTP_USERNAME", "SMTP_USER", "MAIL_USERNAME") ?? "";
        var password = FirstNonEmptyConfig("Mail:Password", "SMTP_PASSWORD", "SMTP_PASS", "MAIL_PASSWORD") ?? "";

        var envFromAddress = FirstNonEmptyConfig("Mail:FromAddress", "SMTP_FROM_ADDRESS", "SMTP_FROM_EMAIL", "MAIL_FROM_ADDRESS", "MAIL_FROM")
            ?? (username.Contains('@') ? username : "");

        var effectiveUserEmail = !string.IsNullOrWhiteSpace(activeUserEmail)
            ? activeUserEmail.Trim()
            : GetCurrentUserEmail()?.Trim();

        var effectiveUserName = !string.IsNullOrWhiteSpace(activeUserName)
            ? activeUserName.Trim()
            : GetCurrentUserName()?.Trim();

        var fromAddress = !string.IsNullOrWhiteSpace(envFromAddress)
            ? envFromAddress
            : (effectiveUserEmail ?? "");

        // Display name: company name in Title Case, falling back to env FromName
        var envFromName = FirstNonEmptyConfig("Mail:FromName", "SMTP_FROM_NAME", "MAIL_FROM_NAME") ?? "BoardRoom";
        var formattedCompanyName = FormatTitleCase(companyName);
        var fromName = !string.IsNullOrWhiteSpace(formattedCompanyName)
            ? formattedCompanyName
            : FormatTitleCase(envFromName);

        // Reply-To: active user's real email so replies go straight to the user
        var hasRealUserEmail = !string.IsNullOrWhiteSpace(effectiveUserEmail)
            && !effectiveUserEmail.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase);
        var replyToAddress = hasRealUserEmail ? effectiveUserEmail : fromAddress;
        var replyToName = hasRealUserEmail && !string.IsNullOrWhiteSpace(effectiveUserName)
            ? effectiveUserName
            : fromName;

        if (string.IsNullOrWhiteSpace(fromAddress))
        {
            return null;
        }

        if ((provider.Equals("SMTP", StringComparison.OrdinalIgnoreCase) || provider.Equals("Mailgun", StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        return new ResolvedMailSettings(provider, host, port, username, password, fromAddress, fromName, replyToAddress, replyToName);
    }

    public async Task<ResolvedMailSettings?> ResolveAsync(Guid companyId, Guid? senderUserId = null, CancellationToken ct = default)
    {
        var company = await _db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId, ct);
        if (company is not null && company.HasCustomMail)
        {
            var s = await _db.CompanyMailSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CompanyId == companyId && x.IsActive, ct);
            if (s is not null && !string.IsNullOrWhiteSpace(s.FromAddress))
            {
                return new ResolvedMailSettings(s.Provider.Trim(), s.Host.Trim(), s.Port, s.Username.Trim(), Unprotect(s.PasswordEncrypted), s.FromAddress.Trim(), s.FromName.Trim());
            }

            _log.LogWarning("Company {CompanyId} has HasCustomMail=true, but active custom mail settings are missing or invalid.", companyId);
            return null;
        }

        // For ONLY the environment mailing option:
        var effectiveUserId = senderUserId ?? GetCurrentUserId();
        string? activeUserEmail = null;
        string? activeUserName = null;
        if (effectiveUserId.HasValue)
        {
            var u = await _db.Users.AsNoTracking()
                .Where(x => x.Id == effectiveUserId.Value)
                .Select(x => new { x.Email, x.Name })
                .FirstOrDefaultAsync(ct);
            activeUserEmail = u?.Email;
            activeUserName = u?.Name;
        }

        var defaultSettings = GetSystemDefaultSettings(company?.Name, activeUserEmail, activeUserName);
        if (defaultSettings is null)
        {
            _log.LogWarning("Company {CompanyId} is set to use system mail (HasCustomMail=false), but default mail environment variables are not configured.", companyId);
        }
        return defaultSettings;
    }

    public async Task<ResolvedMailSettings?> ResolveSystemDefaultSettingsAsync(Guid companyId, Guid? senderUserId = null, CancellationToken ct = default)
    {
        var company = await _db.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == companyId, ct);
        var effectiveUserId = senderUserId ?? GetCurrentUserId();
        string? activeUserEmail = null;
        string? activeUserName = null;
        if (effectiveUserId.HasValue)
        {
            var u = await _db.Users.AsNoTracking()
                .Where(x => x.Id == effectiveUserId.Value)
                .Select(x => new { x.Email, x.Name })
                .FirstOrDefaultAsync(ct);
            activeUserEmail = u?.Email;
            activeUserName = u?.Name;
        }
        return GetSystemDefaultSettings(company?.Name, activeUserEmail, activeUserName);
    }
}

public class SmtpEmailService : IEmailService
{
    private readonly AppDbContext _db;
    private readonly MailSettingsResolver _resolver;
    private readonly IHttpClientFactory _clientFactory;
    private readonly ILogger<SmtpEmailService> _log;

    public SmtpEmailService(AppDbContext db, MailSettingsResolver resolver, IHttpClientFactory clientFactory, ILogger<SmtpEmailService> log)
    {
        _db = db;
        _resolver = resolver;
        _clientFactory = clientFactory;
        _log = log;
    }

    public async Task SendAsync(Guid companyId, EmailRecipient recipient, string subject, string templateKey,
        string htmlBody, IReadOnlyList<EmailLink> links,
        IEnumerable<(string fileName, byte[] content, string mime)>? attachments = null,
        Guid? senderUserId = null,
        CancellationToken ct = default)
    {
        var log = new EmailLog
        {
            RecipientUserId = recipient.UserId,
            RecipientContactId = recipient.ContactId,
            RecipientEmail = recipient.Email,
            Subject = subject,
            TemplateKey = templateKey,
            LinksJson = JsonSerializer.Serialize(links.Select(l => l.Url))
        };

        var settings = await _resolver.ResolveAsync(companyId, senderUserId, ct);
        if (settings is null)
        {
            log.Status = "Skipped";
            log.Error = "No active mail configuration for company.";
            _log.LogWarning("Email to {Email} skipped: company {Company} has no active mail settings", recipient.Email, companyId);
        }
        else
        {
            try
            {
                var provider = settings.Provider.Trim();
                if (provider.Equals("SMTP", StringComparison.OrdinalIgnoreCase))
                {
                    var msg = new MimeMessage();
                    msg.From.Add(new MailboxAddress(settings.FromName, settings.FromAddress));
                    var replyToAddr = !string.IsNullOrWhiteSpace(settings.ReplyToAddress) ? settings.ReplyToAddress : settings.FromAddress;
                    var replyToName = !string.IsNullOrWhiteSpace(settings.ReplyToName) ? settings.ReplyToName : settings.FromName;
                    msg.ReplyTo.Add(new MailboxAddress(replyToName, replyToAddr));
                    msg.To.Add(new MailboxAddress(recipient.Name, recipient.Email)); // individual send — no BCC
                    msg.Subject = subject;
                    var builder = new BodyBuilder { HtmlBody = htmlBody, TextBody = HtmlToText(htmlBody) };
                    if (attachments is not null)
                    {
                        foreach (var att in attachments)
                            builder.Attachments.Add(att.fileName, att.content, ContentType.Parse(att.mime));
                    }
                    msg.Body = builder.ToMessageBody();

                    await SendViaSmtpAsync(settings, msg, ct);
                }
                else if (provider.Equals("Mailgun", StringComparison.OrdinalIgnoreCase))
                {
                    await SendViaMailgunAsync(settings, recipient, subject, htmlBody, attachments, ct);
                }
                else if (provider.Equals("SendGrid", StringComparison.OrdinalIgnoreCase))
                {
                    await SendViaSendGridAsync(settings, recipient, subject, htmlBody, attachments, ct);
                }
                else if (provider.Equals("Brevo", StringComparison.OrdinalIgnoreCase))
                {
                    await SendViaBrevoAsync(settings, recipient, subject, htmlBody, attachments, ct);
                }
                else
                {
                    throw new NotSupportedException($"Provider {settings.Provider} is not supported.");
                }
            }
            catch (Exception ex)
            {
                log.Status = "Failed";
                log.Error = ex.Message;
                _log.LogError(ex, "Email to {Email} failed", recipient.Email);
            }
        }

        _db.EmailLogs.Add(log);
        _db.AuditLogs.Add(new AuditLog
        {
            Action = "email.sent",
            ResourceType = "Email",
            DetailsJson = JsonSerializer.Serialize(new { companyId, recipient = recipient.Email, subject, templateKey,
                from = settings?.FromAddress, replyTo = settings?.ReplyToAddress,
                links = links.Select(l => l.Url), status = log.Status, error = log.Error })
        });
        await _db.SaveChangesAsync(ct);
    }

    public async Task SendTestAsync(ResolvedMailSettings s, EmailRecipient recipient, string subject, string htmlBody, CancellationToken ct = default)
    {
        var provider = s.Provider.Trim();
        if (provider.Equals("SMTP", StringComparison.OrdinalIgnoreCase))
        {
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress(s.FromName, s.FromAddress));
            var replyToAddr = !string.IsNullOrWhiteSpace(s.ReplyToAddress) ? s.ReplyToAddress : s.FromAddress;
            var replyToName = !string.IsNullOrWhiteSpace(s.ReplyToName) ? s.ReplyToName : s.FromName;
            msg.ReplyTo.Add(new MailboxAddress(replyToName, replyToAddr));
            msg.To.Add(new MailboxAddress(recipient.Name, recipient.Email));
            msg.Subject = subject;
            msg.Body = new BodyBuilder { HtmlBody = htmlBody, TextBody = HtmlToText(htmlBody) }.ToMessageBody();
            await SendViaSmtpAsync(s, msg, ct);
        }
        else if (provider.Equals("Mailgun", StringComparison.OrdinalIgnoreCase))
        {
            await SendViaMailgunAsync(s, recipient, subject, htmlBody, null, ct);
        }
        else if (provider.Equals("SendGrid", StringComparison.OrdinalIgnoreCase))
        {
            await SendViaSendGridAsync(s, recipient, subject, htmlBody, null, ct);
        }
        else if (provider.Equals("Brevo", StringComparison.OrdinalIgnoreCase))
        {
            await SendViaBrevoAsync(s, recipient, subject, htmlBody, null, ct);
        }
        else
        {
            throw new NotSupportedException($"Provider {s.Provider} is not supported.");
        }
    }

    public static async Task SendViaSmtpAsync(ResolvedMailSettings s, MimeMessage msg, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var client = new SmtpClient();
                client.Timeout = 20_000;
                client.ServerCertificateValidationCallback = (_, _, _, _) => true;
                var options = s.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;
                await client.ConnectAsync(s.Host, s.Port, options, ct);
                if (!string.IsNullOrEmpty(s.Username))
                    await client.AuthenticateAsync(s.Username, s.Password, ct);
                await client.SendAsync(msg, ct);
                await client.DisconnectAsync(true, ct);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientSmtpError(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }

    private static bool IsTransientSmtpError(Exception ex) =>
        ex is System.Net.Sockets.SocketException
        || ex is IOException
        || ex is TimeoutException
        || (ex is SmtpCommandException sce && (int)sce.StatusCode >= 400 && (int)sce.StatusCode < 500);

    private async Task SendViaMailgunAsync(ResolvedMailSettings s, EmailRecipient recipient, string subject, string htmlBody,
        IEnumerable<(string fileName, byte[] content, string mime)>? attachments, CancellationToken ct)
    {
        using var client = _clientFactory.CreateClient();
        var region = string.Equals(s.Username, "EU", StringComparison.OrdinalIgnoreCase) ? "eu." : "";
        var domain = s.Host;
        var url = $"https://api.{region}mailgun.net/v3/{domain}/messages";

        var authToken = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"api:{s.Password}"));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", authToken);

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent($"{s.FromName} <{s.FromAddress}>"), "from");
        if (!string.IsNullOrWhiteSpace(s.ReplyToAddress))
            content.Add(new StringContent($"{s.ReplyToName ?? s.FromName} <{s.ReplyToAddress}>"), "h:Reply-To");
        content.Add(new StringContent($"{recipient.Name} <{recipient.Email}>"), "to");
        content.Add(new StringContent(subject), "subject");
        content.Add(new StringContent(htmlBody), "html");
        content.Add(new StringContent(HtmlToText(htmlBody)), "text");

        if (attachments is not null)
        {
            foreach (var att in attachments)
            {
                var fileContent = new ByteArrayContent(att.content);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(att.mime);
                content.Add(fileContent, "attachment", att.fileName);
            }
        }

        var res = await client.PostAsync(url, content, ct);
        if (!res.IsSuccessStatusCode)
        {
            var errBody = await res.Content.ReadAsStringAsync(ct);
            throw new Exception($"Mailgun API returned status {res.StatusCode}: {errBody}");
        }
    }

    private async Task SendViaSendGridAsync(ResolvedMailSettings s, EmailRecipient recipient, string subject, string htmlBody,
        IEnumerable<(string fileName, byte[] content, string mime)>? attachments, CancellationToken ct)
    {
        using var client = _clientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", s.Password);

        var payload = new
        {
            personalizations = new[]
            {
                new
                {
                    to = new[]
                    {
                        new { email = recipient.Email, name = recipient.Name }
                    }
                }
            },
            from = new { email = s.FromAddress, name = s.FromName },
            reply_to = !string.IsNullOrWhiteSpace(s.ReplyToAddress)
                ? new { email = s.ReplyToAddress, name = s.ReplyToName ?? s.FromName }
                : null,
            subject = subject,
            content = new[]
            {
                new { type = "text/plain", value = HtmlToText(htmlBody) },
                new { type = "text/html", value = htmlBody }
            },
            attachments = attachments?.Select(att => new
            {
                content = Convert.ToBase64String(att.content),
                filename = att.fileName,
                type = att.mime
            }).ToArray()
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var res = await client.PostAsync("https://api.sendgrid.com/v3/mail/send", content, ct);
        if (!res.IsSuccessStatusCode)
        {
            var errBody = await res.Content.ReadAsStringAsync(ct);
            throw new Exception($"SendGrid API returned status {res.StatusCode}: {errBody}");
        }
    }

    private async Task SendViaBrevoAsync(ResolvedMailSettings s, EmailRecipient recipient, string subject, string htmlBody,
        IEnumerable<(string fileName, byte[] content, string mime)>? attachments, CancellationToken ct)
    {
        using var client = _clientFactory.CreateClient();
        client.DefaultRequestHeaders.Add("api-key", s.Password);

        var payload = new
        {
            sender = new { name = s.FromName, email = s.FromAddress },
            replyTo = !string.IsNullOrWhiteSpace(s.ReplyToAddress)
                ? new { name = s.ReplyToName ?? s.FromName, email = s.ReplyToAddress }
                : null,
            to = new[]
            {
                new { email = recipient.Email, name = recipient.Name }
            },
            subject = subject,
            htmlContent = htmlBody,
            textContent = HtmlToText(htmlBody),
            attachment = attachments?.Select(att => new
            {
                name = att.fileName,
                content = Convert.ToBase64String(att.content)
            }).ToArray()
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var res = await client.PostAsync("https://api.brevo.com/v3/smtp/email", content, ct);
        if (!res.IsSuccessStatusCode)
        {
            var errBody = await res.Content.ReadAsStringAsync(ct);
            throw new Exception($"Brevo API returned status {res.StatusCode}: {errBody}");
        }
    }

    private static string HtmlToText(string html) =>
        System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ").Replace("&nbsp;", " ").Trim();
}

public static class EmailTemplates
{
    /// <summary>Human-readable venue line based on the meeting mode.</summary>
    public static string ModeLine(Meeting m) => m.Mode switch
    {
        MeetingMode.Online => $"Online Meeting (<a href=\"{System.Net.WebUtility.HtmlEncode(m.VideoLink ?? "")}\">Online Link</a>)",
        MeetingMode.Hybrid => $"Hybrid Meeting (Location: {System.Net.WebUtility.HtmlEncode(m.Location)} &middot; <a href=\"{System.Net.WebUtility.HtmlEncode(m.VideoLink ?? "")}\">Online Link</a>)",
        _ => $"Physical Location: {System.Net.WebUtility.HtmlEncode(m.Location)}"
    };

    /// <summary>Metadata-only body: meeting name, date, links. Never content.</summary>
    public static string Layout(string heading, string bodyHtml, IReadOnlyList<EmailLink> links)
    {
        var sb = new StringBuilder();
        sb.Append($"""
            <div style="font-family:Georgia,serif;max-width:560px;margin:0 auto;color:#1e222a;">
              <div style="border-top:3px solid #8a6d3b;padding:24px 0 8px;">
                <p style="font-size:11px;letter-spacing:2px;text-transform:uppercase;color:#8a6d3b;margin:0;">BoardRoom</p>
                <h2 style="margin:8px 0 16px;font-weight:normal;">{heading}</h2>
              </div>
              <div style="font-size:15px;line-height:1.6;">{bodyHtml}</div>
              <div style="margin:24px 0;">
            """);
        foreach (var l in links)
            sb.Append($"""<p><a href="{l.Url}" style="display:inline-block;background:#1e222a;color:#fff;text-decoration:none;padding:10px 18px;border-radius:4px;font-family:Arial,sans-serif;font-size:14px;">{l.Label}</a></p>""");
        sb.Append("""
              </div>
              <p style="font-size:12px;color:#777;border-top:1px solid #e5e0d5;padding-top:12px;">
                This link is personal to you and expires automatically. Please do not forward it.
                Meeting content is available only inside the secure workspace.
              </p>
            </div>
            """);
        return sb.ToString();
    }
}

public static class IcsService
{
    /// <summary>Calendar LOCATION mapped from the meeting mode.</summary>
    public static string IcsLocation(Meeting m) => m.Mode switch
    {
        MeetingMode.Online => m.VideoLink ?? "",
        MeetingMode.Hybrid => string.Join(" / ", new[] { m.Location, m.VideoLink }.Where(x => !string.IsNullOrWhiteSpace(x))),
        _ => m.Location
    };

    public static byte[] BuildInvite(Meeting m, string workspaceUrl, bool isUpdate)
    {
        static string Esc(string s) => s.Replace(@"\", @"\\").Replace(",", @"\,").Replace(";", @"\;").Replace("\n", @"\n");
        var start = m.ScheduledAtUtc.ToString("yyyyMMdd'T'HHmmss'Z'");
        var end = m.ScheduledAtUtc.AddMinutes(m.DurationMinutes).ToString("yyyyMMdd'T'HHmmss'Z'");
        var desc = "Agenda and papers: " + workspaceUrl
                 + (m.Mode != MeetingMode.Physical && !string.IsNullOrWhiteSpace(m.VideoLink) ? @"\nJoin online: " + m.VideoLink : "");
        var ics = $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//BoardRoom//EN
            METHOD:{(isUpdate ? "REQUEST" : "PUBLISH")}
            BEGIN:VEVENT
            UID:{m.Id}@boardroom
            SEQUENCE:{(isUpdate ? 1 : 0)}
            DTSTAMP:{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}
            DTSTART:{start}
            DTEND:{end}
            SUMMARY:{Esc(m.Title)} ({m.MeetingCode})
            LOCATION:{Esc(IcsLocation(m))}
            DESCRIPTION:{Esc(desc)}
            URL:{workspaceUrl}
            END:VEVENT
            END:VCALENDAR
            """.Replace("\r\n", "\n").Replace("\n", "\r\n");
        return Encoding.UTF8.GetBytes(ics);
    }
}
