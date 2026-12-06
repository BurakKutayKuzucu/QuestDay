using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuestDay.Models;

namespace QuestDay.Services;

/// <summary>
/// Fetches recent (last 7 days) unseen school emails from either:
/// 1) Primary: Gmail IMAP (imap.gmail.com:993 over TLS, label "Okul") using zero external libraries
/// 2) Fallback: Power Automate / OneDrive local JSON feed (inbox_feed.json)
/// </summary>
public partial class MailSyncService
{
    private const string GmailImapHost = "imap.gmail.com";
    private const int GmailImapPort = 993;
    public const long MaxPowerAutomateFeedBytes = 5 * 1024 * 1024; // 5 MB safety cap
    private static readonly TimeSpan ImapOperationTimeout = TimeSpan.FromSeconds(60);

    public async Task<List<RawEmailMessage>> FetchUnseenEmailsAsync(
        MailAutomationSettings settings,
        SecretBundle secrets,
        HashSet<string> knownMessageIds,
        CancellationToken ct = default)
    {
        DateTime cutoff = DateTime.Now.AddDays(-7);

        List<RawEmailMessage> raw = settings.SourceType switch
        {
            MailSourceType.PowerAutomateJson => await ReadPowerAutomateFeedAsync(settings.PowerAutomateFeedPath, cutoff, ct),
            _ => await FetchGmailImapAsync(settings.GmailAddress, secrets.GmailAppPassword, settings.ImapLabel, cutoff, ct)
        };

        return raw
            .Where(m => !string.IsNullOrWhiteSpace(m.MessageId) && !knownMessageIds.Contains(m.MessageId))
            .OrderByDescending(m => m.ReceivedAt)
            .Take(35)
            .ToList();
    }

    // ==================== SOURCE 1: POWER AUTOMATE / ONEDRIVE JSON FEED ====================

    public static async Task<List<RawEmailMessage>> ReadPowerAutomateFeedAsync(string filePath, DateTime cutoff, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidOperationException("Power Automate inbox_feed.json dosya yolu belirtilmemiş.");

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"inbox_feed.json bulunamadı: {filePath}");

        var fi = new FileInfo(filePath);
        if (fi.Length > MaxPowerAutomateFeedBytes)
            throw new InvalidOperationException($"inbox_feed.json boyutu güvenlik sınırını ({MaxPowerAutomateFeedBytes / (1024 * 1024)} MB) aşıyor ({fi.Length / (1024 * 1024.0):F1} MB).");

        string json = await File.ReadAllTextAsync(filePath, ct);
        return ParsePowerAutomateFeedJson(json, cutoff);
    }

    public static List<RawEmailMessage> ParsePowerAutomateFeedJson(string json, DateTime cutoff)
    {
        var list = new List<RawEmailMessage>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        using var doc = JsonDocument.Parse(json);
        JsonElement itemsElement = doc.RootElement;

        if (itemsElement.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(itemsElement, "value", out var v) && v.ValueKind == JsonValueKind.Array)
                itemsElement = v;
            else if (TryGetPropertyIgnoreCase(itemsElement, "messages", out var m) && m.ValueKind == JsonValueKind.Array)
                itemsElement = m;
            else if (TryGetPropertyIgnoreCase(itemsElement, "emails", out var e) && e.ValueKind == JsonValueKind.Array)
                itemsElement = e;
            else
                return list;
        }

        if (itemsElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in itemsElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            string msgId = GetFirstString(el, "internetMessageId", "messageId", "externalMessageId", "id");
            string subject = GetFirstString(el, "subject", "title");
            string from = ExtractSender(el);
            string body = ExtractBody(el);
            DateTime receivedAt = ExtractDate(el);

            if (receivedAt < cutoff) continue;

            if (string.IsNullOrWhiteSpace(msgId))
                msgId = $"pa:{subject.GetHashCode():X8}:{receivedAt:yyyyMMddHHmm}";

            list.Add(new RawEmailMessage(
                MessageId: msgId.Trim(),
                Subject: string.IsNullOrWhiteSpace(subject) ? "(Konusuz)" : subject.Trim(),
                From: from,
                ReceivedAt: receivedAt,
                BodyText: TruncateText(CleanHtmlToText(body), 2400)));
        }

        return list;
    }

    // ==================== SOURCE 2: ZERO-DEPENDENCY GMAIL IMAP OVER TLS ====================

    public static async Task<(bool Success, string Message)> TestImapConnectionAsync(
        string gmailAddress,
        string appPassword,
        string labelName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gmailAddress) || string.IsNullOrWhiteSpace(appPassword))
            return (false, "Gmail adresi ve 16 haneli Uygulama Şifresi boş olamaz.");

        string targetLabel = string.IsNullOrWhiteSpace(labelName) ? "Okul" : labelName.Trim();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        CancellationToken token = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(GmailImapHost, GmailImapPort, token);
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = GmailImapHost
            }, token);

            var reader = new ImapStreamReader(ssl);
            await reader.ReadLineAsync(token); // Greeting

            int tagCounter = 1;
            async Task<ImapResponse> SendAsync(string cmd)
            {
                string tag = $"A{tagCounter++:D4}";
                await WriteImapCommandAsync(ssl, $"{tag} {cmd}", token);
                return await reader.ReadResponseAsync(tag, token);
            }

            string safeUser = EscapeImapString(gmailAddress.Trim());
            string safePass = EscapeImapString(appPassword.Replace(" ", ""));
            var loginResp = await SendAsync($"LOGIN \"{safeUser}\" \"{safePass}\"");
            if (!loginResp.Ok)
                return (false, "Gmail IMAP girişi başarısız. Gmail adresini ve 16 haneli Google Uygulama Şifresini (2 Adımlı Doğrulama açıkken alınan) kontrol et.");

            string encodedMailbox = EncodeModifiedUtf7(targetLabel);
            var selectResp = await SendAsync($"SELECT \"{EscapeImapString(encodedMailbox)}\"");
            try { await SendAsync("LOGOUT"); } catch { }

            if (!selectResp.Ok)
                return (true, $"IMAP girişi başarılı, ancak '{targetLabel}' etiketi henüz bulunamadı. Adım 3'te Gmail'de '{targetLabel}' etiketini oluşturman yeterli.");

            return (true, $"IMAP bağlantısı ve '{targetLabel}' etiketi doğrulandı!");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Gmail IMAP bağlantısı zaman aşımına uğradı (25 sn). İnternet veya güvenlik duvarı bağlantısını kontrol et.");
        }
        catch (Exception ex)
        {
            return (false, $"IMAP bağlantı hatası: {ex.Message}");
        }
    }

    private static async Task<List<RawEmailMessage>> FetchGmailImapAsync(
        string gmailAddress,
        string appPassword,
        string labelName,
        DateTime cutoff,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gmailAddress) || string.IsNullOrWhiteSpace(appPassword))
            throw new InvalidOperationException("Gmail adresi ve Gmail Uygulama Şifresi (App Password) Ayarlar'dan girilmelidir.");

        string targetLabel = string.IsNullOrWhiteSpace(labelName) ? "Okul" : labelName.Trim();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ImapOperationTimeout);
        CancellationToken token = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(GmailImapHost, GmailImapPort, token);
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = GmailImapHost
            }, token);

            var reader = new ImapStreamReader(ssl);

            // Read server greeting
            await reader.ReadLineAsync(token);

            int tagCounter = 1;
            async Task<ImapResponse> SendCommandAsync(string cmd)
            {
                string tag = $"A{tagCounter++:D4}";
                await WriteImapCommandAsync(ssl, $"{tag} {cmd}", token);
                return await reader.ReadResponseAsync(tag, token);
            }

            string safeUser = EscapeImapString(gmailAddress.Trim());
            string safePass = EscapeImapString(appPassword.Replace(" ", ""));
            var loginResp = await SendCommandAsync($"LOGIN \"{safeUser}\" \"{safePass}\"");
            if (!loginResp.Ok)
                throw new InvalidOperationException("Gmail IMAP girişi başarısız! Gmail adresini ve 16 haneli Google Uygulama Şifresi'ni (App Password) kontrol et.");

            string encodedMailbox = EncodeModifiedUtf7(targetLabel);
            var selectResp = await SendCommandAsync($"SELECT \"{EscapeImapString(encodedMailbox)}\"");
            if (!selectResp.Ok)
                throw new InvalidOperationException($"Gmail'de '{targetLabel}' etiketi/klasörü bulunamadı. Gmail'de bu etiketi oluşturduğundan ve IMAP'te gösterildiğinden emin ol.");

            string sinceStr = cutoff.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture);
            var searchResp = await SendCommandAsync($"UID SEARCH SINCE {sinceStr}");
            var uids = new List<string>();

            if (searchResp.Ok)
            {
                foreach (var line in searchResp.Lines)
                {
                    if (line.StartsWith("* SEARCH", StringComparison.OrdinalIgnoreCase))
                    {
                        var tokens = line["* SEARCH".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        uids.AddRange(tokens);
                    }
                }
            }

            var results = new List<RawEmailMessage>();
            // Fetch most recent 30 UIDs max to keep scanning fast
            foreach (string uid in uids.TakeLast(30))
            {
                token.ThrowIfCancellationRequested();
                var hdrResp = await SendCommandAsync($"UID FETCH {uid} (BODY.PEEK[HEADER.FIELDS (MESSAGE-ID SUBJECT FROM DATE)])");
                if (!hdrResp.Ok) continue;

                string rawHeaders = hdrResp.Literals.Count > 0
                    ? Encoding.UTF8.GetString(hdrResp.Literals[0])
                    : string.Empty;
                var headers = ParseEmailHeaders(rawHeaders);

                string messageId = headers.GetValueOrDefault("message-id", $"imap:{targetLabel}:{uid}").Trim();
                string subject = DecodeMimeHeader(headers.GetValueOrDefault("subject", "(Konusuz)"));
                string from = DecodeMimeHeader(headers.GetValueOrDefault("from", ""));
                DateTime receivedAt = DateTime.TryParse(headers.GetValueOrDefault("date", ""), out var parsedDt)
                    ? parsedDt
                    : DateTime.Now;

                var bodyResp = await SendCommandAsync($"UID FETCH {uid} (BODY.PEEK[TEXT]<0.12000>)");
                string rawBody = bodyResp.Ok && bodyResp.Literals.Count > 0
                    ? Encoding.UTF8.GetString(bodyResp.Literals[0])
                    : string.Empty;

                string cleanBody = TruncateText(CleanMimeAndHtmlBody(rawBody), 2400);

                results.Add(new RawEmailMessage(
                    MessageId: messageId,
                    Subject: subject,
                    From: from,
                    ReceivedAt: receivedAt,
                    BodyText: cleanBody));
            }

            try { await SendCommandAsync("LOGOUT"); } catch { }
            return results;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Gmail IMAP taraması 60 saniye içinde tamamlanamadı (zaman aşımı).");
        }
    }

    private static async Task WriteImapCommandAsync(Stream stream, string commandLine, CancellationToken ct)
    {
        string sanitized = commandLine.Replace("\r", "").Replace("\n", "").Replace("\0", "");
        byte[] bytes = Encoding.UTF8.GetBytes(sanitized + "\r\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    // ==================== MIME, HTML & JSON HELPERS ====================

    private static Dictionary<string, string> ParseEmailHeaders(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;
        var currentVal = new StringBuilder();

        foreach (var rawLine in raw.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line == ")" || string.IsNullOrWhiteSpace(line)) continue;

            if ((line.StartsWith(' ') || line.StartsWith('\t')) && currentKey != null)
            {
                currentVal.Append(' ').Append(line.Trim());
            }
            else
            {
                if (currentKey != null)
                    dict[currentKey] = currentVal.ToString().Trim();

                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    currentKey = line[..colon].Trim();
                    currentVal.Clear().Append(line[(colon + 1)..].Trim());
                }
                else
                {
                    currentKey = null;
                }
            }
        }

        if (currentKey != null)
            dict[currentKey] = currentVal.ToString().Trim();

        return dict;
    }

    private static string DecodeMimeHeader(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        return EncodedWordRegex().Replace(value, match =>
        {
            try
            {
                string charset = match.Groups[1].Value;
                string encoding = match.Groups[2].Value.ToUpperInvariant();
                string payload = match.Groups[3].Value;
                var enc = Encoding.GetEncoding(charset);

                if (encoding == "B")
                {
                    byte[] bytes = Convert.FromBase64String(payload);
                    return enc.GetString(bytes);
                }
                if (encoding == "Q")
                {
                    return DecodeQuotedPrintable(payload.Replace('_', ' '), enc);
                }
            }
            catch { }
            return match.Value;
        });
    }

    private static string DecodeQuotedPrintable(string input, Encoding encoding)
    {
        string normalized = input.Replace("=\r\n", "").Replace("=\n", "");
        using var ms = new MemoryStream();
        for (int i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '=' && i + 2 < normalized.Length &&
                byte.TryParse(normalized.Substring(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                ms.WriteByte(b);
                i += 2;
            }
            else
            {
                ms.WriteByte((byte)normalized[i]);
            }
        }
        return encoding.GetString(ms.ToArray());
    }

    private static string CleanMimeAndHtmlBody(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return string.Empty;

        // Decode quoted-printable artifacts if present
        string text = rawBody.Contains("=3D", StringComparison.OrdinalIgnoreCase) || rawBody.Contains("=\n")
            ? DecodeQuotedPrintable(rawBody, Encoding.UTF8)
            : rawBody;

        // Strip common MIME boundary headers
        text = MimeHeaderLineRegex().Replace(text, "");
        return CleanHtmlToText(text);
    }

    public static string CleanHtmlToText(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string noScripts = ScriptStyleRegex().Replace(input, " ");
        string noTags = HtmlTagRegex().Replace(noScripts, " ");
        string decoded = System.Net.WebUtility.HtmlDecode(noTags);
        return MultiWhitespaceRegex().Replace(decoded, " ").Trim();
    }

    private static string TruncateText(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "...";

    public static string EscapeImapString(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");
    }

    private static string EncodeModifiedUtf7(string input)
    {
        var sb = new StringBuilder();
        var nonAscii = new StringBuilder();

        void FlushNonAscii()
        {
            if (nonAscii.Length == 0) return;
            byte[] utf16Be = Encoding.BigEndianUnicode.GetBytes(nonAscii.ToString());
            string b64 = Convert.ToBase64String(utf16Be).TrimEnd('=').Replace('/', ',');
            sb.Append('&').Append(b64).Append('-');
            nonAscii.Clear();
        }

        foreach (char c in input)
        {
            if (c >= 0x20 && c <= 0x7E)
            {
                FlushNonAscii();
                sb.Append(c == '&' ? "&-" : c);
            }
            else
            {
                nonAscii.Append(c);
            }
        }
        FlushNonAscii();
        return sb.ToString();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement val)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                val = prop.Value;
                return true;
            }
        }
        val = default;
        return false;
    }

    private static string GetFirstString(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, k, out var val) && val.ValueKind == JsonValueKind.String)
            {
                string? s = val.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return string.Empty;
    }

    private static string ExtractSender(JsonElement el)
    {
        if (TryGetPropertyIgnoreCase(el, "from", out var fromEl))
        {
            if (fromEl.ValueKind == JsonValueKind.String) return fromEl.GetString() ?? "";
            if (fromEl.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(fromEl, "emailAddress", out var ea))
            {
                string name = GetFirstString(ea, "name");
                string addr = GetFirstString(ea, "address");
                return !string.IsNullOrWhiteSpace(name) ? $"{name} <{addr}>" : addr;
            }
        }
        return GetFirstString(el, "sender", "fromAddress");
    }

    private static string ExtractBody(JsonElement el)
    {
        if (TryGetPropertyIgnoreCase(el, "body", out var bodyEl))
        {
            if (bodyEl.ValueKind == JsonValueKind.String) return bodyEl.GetString() ?? "";
            if (bodyEl.ValueKind == JsonValueKind.Object)
            {
                string content = GetFirstString(bodyEl, "content");
                if (!string.IsNullOrWhiteSpace(content)) return content;
            }
        }
        return GetFirstString(el, "bodyPreview", "text", "content");
    }

    private static DateTime ExtractDate(JsonElement el)
    {
        string raw = GetFirstString(el, "receivedDateTime", "receivedAt", "date", "sentDateTime");
        return DateTime.TryParse(raw, out var dt) ? dt.ToLocalTime() : DateTime.Now;
    }

    [GeneratedRegex(@"=\?([^?]+)\?([BbQq])\?([^?]+)\?=")]
    private static partial Regex EncodedWordRegex();

    [GeneratedRegex(@"(?is)<(script|style)[^>]*>.*?</\1>")]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"(?m)^(Content-Type|Content-Transfer-Encoding|MIME-Version|--[A-Za-z0-9_=-]+).*$")]
    private static partial Regex MimeHeaderLineRegex();
}

public sealed record ImapResponse(bool Ok, List<string> Lines, List<byte[]> Literals);

/// <summary>
/// RFC 3501 compliant buffered raw-byte IMAP reader that parses "{N}\r\n" literal byte counts
/// without ever interpreting literal email payloads as protocol tags (prevents body truncation &amp; desync).
/// </summary>
public sealed class ImapStreamReader(Stream stream)
{
    private const int MaxLiteralBytes = 2 * 1024 * 1024; // 2 MB safety cap per literal
    private readonly byte[] _buffer = new byte[8192];
    private int _pos;
    private int _len;

    public async Task<string?> ReadLineAsync(CancellationToken ct = default)
    {
        using var lineBytes = new MemoryStream();
        while (true)
        {
            if (_pos >= _len)
            {
                _pos = 0;
                _len = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                if (_len == 0)
                    return lineBytes.Length == 0 ? null : Encoding.UTF8.GetString(lineBytes.ToArray());
            }

            int lfIndex = Array.IndexOf(_buffer, (byte)'\n', _pos, _len - _pos);
            if (lfIndex >= 0)
            {
                int chunkLen = lfIndex - _pos;
                if (chunkLen > 0)
                    lineBytes.Write(_buffer, _pos, chunkLen);
                _pos = lfIndex + 1;

                byte[] arr = lineBytes.ToArray();
                int end = arr.Length;
                if (end > 0 && arr[end - 1] == (byte)'\r')
                    end--;
                return Encoding.UTF8.GetString(arr, 0, end);
            }

            lineBytes.Write(_buffer, _pos, _len - _pos);
            _pos = _len;
        }
    }

    public async Task<byte[]> ReadExactBytesAsync(int count, CancellationToken ct = default)
    {
        if (count < 0 || count > MaxLiteralBytes)
            throw new InvalidOperationException($"Geçersiz IMAP literal boyutu: {count} bayt.");

        byte[] result = new byte[count];
        int offset = 0;

        while (offset < count)
        {
            if (_pos < _len)
            {
                int copy = Math.Min(count - offset, _len - _pos);
                Buffer.BlockCopy(_buffer, _pos, result, offset, copy);
                _pos += copy;
                offset += copy;
                continue;
            }

            _pos = 0;
            _len = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
            if (_len == 0)
                throw new EndOfStreamException($"IMAP literal beklenenden erken sona erdi ({offset}/{count} bayt okundu).");
        }

        return result;
    }

    public async Task<ImapResponse> ReadResponseAsync(string tag, CancellationToken ct = default)
    {
        var lines = new List<string>();
        var literals = new List<byte[]>();

        while (true)
        {
            string? line = await ReadLineAsync(ct);
            if (line == null)
                return new ImapResponse(false, lines, literals);

            lines.Add(line);

            // Check for RFC 3501 literal length suffix "{N}" (or synchronizing "{N+}") at end of line
            if (TryParseTrailingLiteralLength(line, out int literalLen))
            {
                byte[] literalBytes = await ReadExactBytesAsync(literalLen, ct);
                literals.Add(literalBytes);
                continue;
            }

            if (line.StartsWith(tag + " ", StringComparison.Ordinal))
            {
                bool ok = line.StartsWith($"{tag} OK", StringComparison.OrdinalIgnoreCase);
                return new ImapResponse(ok, lines, literals);
            }
        }
    }

    private static bool TryParseTrailingLiteralLength(string line, out int length)
    {
        length = 0;
        if (string.IsNullOrEmpty(line) || line[^1] != '}')
            return false;

        int openBrace = line.LastIndexOf('{');
        if (openBrace < 0 || openBrace >= line.Length - 2)
            return false;

        string inner = line[(openBrace + 1)..^1];
        if (inner.EndsWith('+'))
            inner = inner[..^1];

        return int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out length) && length >= 0;
    }
}
