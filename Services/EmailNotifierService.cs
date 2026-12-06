using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using QuestDay.Models;

namespace QuestDay.Services;

/// <summary>
/// Sends daily RPG & upcoming-week school summary emails via .NET built-in SmtpClient (smtp.gmail.com:587 SSL).
/// </summary>
public class EmailNotifierService
{
    private static readonly CultureInfo TrCulture = new("tr-TR");
    private const string SmtpHost = "smtp.gmail.com";
    private const int SmtpPort = 587;

    public async Task SendTestEmailAsync(MailAutomationSettings settings, SecretBundle secrets)
    {
        ValidateSmtpConfig(settings, secrets, out string fromEmail, out string toEmail);

        string html = """
            <div style="font-family:'Segoe UI',sans-serif;background:#1E1F22;color:#DBDEE1;padding:24px;border-radius:12px;max-width:560px;">
              <h2 style="margin:0 0 8px 0;color:#C4BFFA;">QuestDay · Bağlantı Testi Başarılı</h2>
              <p style="margin:0 0 12px 0;color:#949BA4;">Gmail SMTP bildirim sistemi sorunsuz çalışıyor! Günlük görevlerin ve yapay zeka ile yakalanan okul teslimlerin bu adrese özet olarak gönderilecek.</p>
              <div style="padding:10px 14px;background:#2B2D31;border-left:4px solid #06B6D4;border-radius:8px;font-size:13px;">
                QuestDay • Günlük RPG Takvim &amp; Okul Mail Asistanı
              </div>
            </div>
            """;

        await SendHtmlEmailAsync(fromEmail, secrets.GmailAppPassword, toEmail, "QuestDay · Test Bildirimi Başarılı", html);
    }

    public async Task SendDailySummaryAsync(AppData data, SecretBundle secrets, DateOnly? todayOverride = null)
    {
        ValidateSmtpConfig(data.MailSettings, secrets, out string fromEmail, out string toEmail);

        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        string todayKey = RpgEngine.ToDateKey(today);
        var profile = RpgEngine.CalculateProfile(data, today);
        var todaySummary = RpgEngine.CalculateDaySummary(data, today, today);

        var todayTasks = data.Tasks
            .Where(t => t.DateKey == todayKey)
            .OrderBy(t => RpgEngine.GetStartTimeSortKey(t.StartTime))
            .ThenBy(t => t.IsOptionalBonus)
            .ThenByDescending(t => t.Priority)
            .ToList();

        DateOnly weekEnd = today.AddDays(7);
        var upcomingMandatory = data.Tasks
            .Where(t => !t.IsOptionalBonus && !t.IsCompleted)
            .Select(t => (Task: t, Date: RpgEngine.ParseDateKey(t.DateKey)))
            .Where(x => x.Date > today && x.Date <= weekEnd)
            .OrderBy(x => x.Date)
            .ThenBy(x => RpgEngine.GetStartTimeSortKey(x.Task.StartTime))
            .ToList();

        var upcomingBonus = data.Tasks
            .Where(t => t.IsOptionalBonus && !t.IsCompleted)
            .Select(t => (Task: t, Date: RpgEngine.ParseDateKey(t.DateKey)))
            .Where(x => x.Date >= today && x.Date <= weekEnd)
            .OrderBy(x => x.Date)
            .ThenBy(x => RpgEngine.GetStartTimeSortKey(x.Task.StartTime))
            .ToList();

        var pendingMail = data.PendingMailItems.OrderBy(i => i.DateKey).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("<div style=\"font-family:'Segoe UI',Arial,sans-serif;background:#1E1F22;color:#DBDEE1;padding:24px;border-radius:14px;max-width:620px;\">");
        sb.AppendLine($"<h2 style=\"margin:0 0 4px 0;color:#FFFFFF;\">QuestDay · Günlük Özet ({today.ToString("d MMMM yyyy, dddd", TrCulture)})</h2>");
        sb.AppendLine($"<p style=\"margin:0 0 18px 0;color:#C4BFFA;font-size:13px;\">Lv. {profile.Level} · {profile.RankTitle} &nbsp;|&nbsp; {profile.TotalXp} XP &nbsp;|&nbsp; Seri: {profile.CurrentOverallStreak} gün &nbsp;|&nbsp; Bugün: %{todaySummary.CompletionPercent}</p>");

        // Today's Tasks
        sb.AppendLine("<div style=\"background:#2B2D31;padding:14px 16px;border-radius:10px;margin-bottom:14px;\">");
        sb.AppendLine("<h3 style=\"margin:0 0 8px 0;font-size:14px;color:#F8FAFC;\">Bugünün Görevleri</h3>");
        if (todayTasks.Count == 0)
        {
            sb.AppendLine("<p style=\"margin:0;color:#949BA4;font-size:13px;\">Bugün için planlı özel görev yok.</p>");
        }
        else
        {
            sb.AppendLine("<ul style=\"margin:0;padding-left:18px;font-size:13px;line-height:1.65;\">");
            foreach (var t in todayTasks)
            {
                string sched = WebUtility.HtmlEncode(RpgEngine.FormatEmailSchedulePrefix(t.StartTime, t.Location));
                string tag = string.IsNullOrWhiteSpace(t.Category) ? "" : $"<b>[{WebUtility.HtmlEncode(t.Category)}]</b> ";
                string xpLabel = t.Kind == EntryKind.Reminder
                    ? "Anımsatıcı"
                    : t.IsOptionalBonus ? "+50 Bonus XP" : $"+{t.Points} XP";
                string status = t.Kind == EntryKind.Reminder ? "📅 " : (t.IsCompleted ? "✓ " : "");
                sb.AppendLine($"<li>{status}{sched}{tag}{WebUtility.HtmlEncode(t.Title)} <span style=\"color:#949BA4;\">({xpLabel})</span></li>");
            }
            sb.AppendLine("</ul>");
        }
        sb.AppendLine("</div>");

        // Upcoming 7 Days Mandatory Academic
        sb.AppendLine("<div style=\"background:#2B2D31;padding:14px 16px;border-radius:10px;margin-bottom:14px;\">");
        sb.AppendLine("<h3 style=\"margin:0 0 8px 0;font-size:14px;color:#FCA5A5;\">Önümüzdeki 7 Gün · Zorunlu Akademik Teslimler</h3>");
        if (upcomingMandatory.Count == 0)
        {
            sb.AppendLine("<p style=\"margin:0;color:#949BA4;font-size:13px;\">Önümüzdeki hafta yaklaşan zorunlu teslim görünmüyor.</p>");
        }
        else
        {
            sb.AppendLine("<ul style=\"margin:0;padding-left:18px;font-size:13px;line-height:1.65;\">");
            foreach (var x in upcomingMandatory)
            {
                string sched = WebUtility.HtmlEncode(RpgEngine.FormatEmailSchedulePrefix(x.Task.StartTime, x.Task.Location));
                string tag = string.IsNullOrWhiteSpace(x.Task.Category) ? "" : $"<b>[{WebUtility.HtmlEncode(x.Task.Category)}]</b> ";
                string suffix = x.Task.Kind == EntryKind.Reminder ? "(Anımsatıcı)" : $"(+{x.Task.Points} XP)";
                sb.AppendLine($"<li><b>{x.Date.ToString("d MMM", TrCulture)}:</b> {sched}{tag}{WebUtility.HtmlEncode(x.Task.Title)} <span style=\"color:#949BA4;\">{suffix}</span></li>");
            }
            sb.AppendLine("</ul>");
        }
        sb.AppendLine("</div>");

        // Optional Bonus Events (Side Quests)
        if (upcomingBonus.Count > 0)
        {
            sb.AppendLine("<div style=\"background:#24343B;border-left:4px solid #06B6D4;padding:14px 16px;border-radius:10px;margin-bottom:14px;\">");
            sb.AppendLine("<h3 style=\"margin:0 0 8px 0;font-size:14px;color:#67E8F9;\">Opsiyonel Bonus Event'ler (Side Quest · +50 Bonus XP)</h3>");
            sb.AppendLine("<ul style=\"margin:0;padding-left:18px;font-size:13px;line-height:1.65;\">");
            foreach (var x in upcomingBonus)
            {
                string sched = WebUtility.HtmlEncode(RpgEngine.FormatEmailSchedulePrefix(x.Task.StartTime, x.Task.Location));
                sb.AppendLine($"<li><b>{x.Date.ToString("d MMM", TrCulture)}:</b> {sched}{WebUtility.HtmlEncode(x.Task.Title)}</li>");
            }
            sb.AppendLine("</ul></div>");
        }

        // Pending AI Captured Mail Items
        if (pendingMail.Count > 0)
        {
            sb.AppendLine("<div style=\"background:#2B2D31;border-left:4px solid #8B5CF6;padding:14px 16px;border-radius:10px;\">");
            sb.AppendLine($"<h3 style=\"margin:0 0 8px 0;font-size:14px;color:#C4BFFA;\">Onay Bekleyen Mail Taramaları ({pendingMail.Count})</h3>");
            sb.AppendLine("<ul style=\"margin:0;padding-left:18px;font-size:13px;line-height:1.65;\">");
            foreach (var p in pendingMail)
            {
                string sched = WebUtility.HtmlEncode(RpgEngine.FormatEmailSchedulePrefix(p.StartTime, p.Location));
                string badge = p.IsOptionalBonus ? "[Event · +50 Bonus XP]" : $"[{p.Classification} · +{p.SuggestedXp} XP]";
                sb.AppendLine($"<li><b>{p.DateKey}:</b> {sched}{WebUtility.HtmlEncode(badge)} {WebUtility.HtmlEncode(p.Title)}</li>");
            }
            sb.AppendLine("</ul></div>");
        }

        sb.AppendLine("</div>");

        string subject = $"QuestDay · {today.ToString("d MMM", TrCulture)} Günlük Özet ({todayTasks.Count} görev, {upcomingMandatory.Count} yaklaşan)";
        await SendHtmlEmailAsync(fromEmail, secrets.GmailAppPassword, toEmail, subject, sb.ToString());
    }

    private static void ValidateSmtpConfig(MailAutomationSettings settings, SecretBundle secrets, out string fromEmail, out string toEmail)
    {
        fromEmail = settings.GmailAddress.Trim();
        toEmail = string.IsNullOrWhiteSpace(settings.NotifyToEmail) ? fromEmail : settings.NotifyToEmail.Trim();

        if (string.IsNullOrWhiteSpace(fromEmail))
            throw new InvalidOperationException("SMTP için Gmail adresini Ayarlar'dan girmelisin.");

        if (string.IsNullOrWhiteSpace(secrets.GmailAppPassword))
            throw new InvalidOperationException("SMTP için Gmail Uygulama Şifresi'ni (App Password) Ayarlar'dan girmelisin.");
    }

    private static async Task SendHtmlEmailAsync(string fromEmail, string appPassword, string toEmail, string subject, string htmlBody)
    {
        using var message = new MailMessage
        {
            From = new MailAddress(fromEmail, "QuestDay Asistanı"),
            Subject = subject,
            Body = htmlBody,
            IsBodyHtml = true,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        message.To.Add(toEmail);

        using var smtp = new SmtpClient(SmtpHost, SmtpPort)
        {
            EnableSsl = true,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(fromEmail, appPassword.Replace(" ", "")),
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 20000
        };

        await smtp.SendMailAsync(message);
    }

    /// <summary>
    /// Verifies Gmail SMTP 587 STARTTLS + AUTH LOGIN credentials without sending a spammy test email.
    /// </summary>
    public static async Task<(bool Success, string Message)> TestSmtpConnectionAsync(
        string gmailAddress,
        string appPassword,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gmailAddress) || string.IsNullOrWhiteSpace(appPassword))
            return (false, "SMTP testi için Gmail adresi ve 16 haneli Uygulama Şifresi gerekli.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken token = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(SmtpHost, SmtpPort, token);
            NetworkStream netStream = tcp.GetStream();

            static async Task WriteSmtpLineAsync(Stream s, string cmd, CancellationToken t)
            {
                string clean = cmd.Replace("\r", "").Replace("\n", "").Replace("\0", "");
                byte[] data = Encoding.ASCII.GetBytes(clean + "\r\n");
                await s.WriteAsync(data, t);
                await s.FlushAsync(t);
            }

            // Read multi-line helper using a single reader per stream
            var plainReader = new ImapStreamReader(netStream);
            async Task<string> ReadReplyFrom(ImapStreamReader r)
            {
                string last = string.Empty;
                while (true)
                {
                    string? line = await r.ReadLineAsync(token);
                    if (line == null) break;
                    last = line;
                    if (line.Length < 4 || line[3] != '-') break;
                }
                return last;
            }

            string greet = await ReadReplyFrom(plainReader);
            if (!greet.StartsWith("220"))
                return (false, $"SMTP sunucusu beklenmedik yanıt verdi: {greet}");

            await WriteSmtpLineAsync(netStream, "EHLO questday.local", token);
            await ReadReplyFrom(plainReader);

            await WriteSmtpLineAsync(netStream, "STARTTLS", token);
            string tlsResp = await ReadReplyFrom(plainReader);
            if (!tlsResp.StartsWith("220"))
                return (false, "SMTP STARTTLS başlatılamadı.");

            using var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = SmtpHost
            }, token);

            var tlsReader = new ImapStreamReader(ssl);
            await WriteSmtpLineAsync(ssl, "EHLO questday.local", token);
            await ReadReplyFrom(tlsReader);

            string userB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(gmailAddress.Trim()));
            string passB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(appPassword.Replace(" ", "")));

            await WriteSmtpLineAsync(ssl, "AUTH LOGIN", token);
            string authPrompt = await ReadReplyFrom(tlsReader);
            if (!authPrompt.StartsWith("334"))
                return (false, "SMTP AUTH LOGIN başlatılamadı.");

            await WriteSmtpLineAsync(ssl, userB64, token);
            string passPrompt = await ReadReplyFrom(tlsReader);
            if (!passPrompt.StartsWith("334"))
                return (false, "SMTP kullanıcı adı kabul edilmedi.");

            await WriteSmtpLineAsync(ssl, passB64, token);
            string authResult = await ReadReplyFrom(tlsReader);
            try { await WriteSmtpLineAsync(ssl, "QUIT", token); } catch { }

            if (authResult.StartsWith("235"))
                return (true, "SMTP (587 STARTTLS) kimlik doğrulaması başarılı!");

            return (false, "SMTP girişi reddedildi. Gmail adresini ve 16 haneli Uygulama Şifresini kontrol et.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "SMTP bağlantı testi zaman aşımına uğradı (20 sn).");
        }
        catch (Exception ex)
        {
            return (false, $"SMTP bağlantı hatası: {ex.Message}");
        }
    }
}
