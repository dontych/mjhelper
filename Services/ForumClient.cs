using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MajHelper.Models;

namespace MajHelper.Services;

public sealed class FetchResult
{
    public List<Article> Articles { get; } = new();
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Загрузчик законов с форума forum.majestic-rp.ru (XenForo):
/// решает JS-челлендж (cookie R3ACTLB), обходит разделы/темы, парсит первый пост на статьи.
/// </summary>
public sealed class ForumClient
{
    private const string BaseUrl = "https://forum.majestic-rp.ru";

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();

    public ForumClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
    }

    public async Task<FetchResult> FetchAsync(IEnumerable<string> sources, CancellationToken ct)
    {
        var result = new FetchResult();
        var threadUrls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in sources)
        {
            var source = (raw ?? "").Trim();
            if (source.Length == 0) continue;

            try
            {
                if (IsThreadUrl(source))
                {
                    if (seen.Add(source)) threadUrls.Add(source);
                    continue;
                }

                var html = await GetWithChallengeAsync(source, ct);
                foreach (var link in ExtractThreadLinks(html, source).Take(15))
                {
                    if (seen.Add(link)) threadUrls.Add(link);
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{source}: {ShortError(ex)}");
            }
        }

        foreach (var threadUrl in threadUrls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var html = await GetWithChallengeAsync(threadUrl, ct);
                var items = ParseThread(html, threadUrl, threadUrl);
                result.Articles.AddRange(items);
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{threadUrl}: {ShortError(ex)}");
            }
        }

        return result;
    }

    private static string ShortError(Exception ex) => ex is TaskCanceledException ? "таймаут" : ex.Message;

    private static bool IsThreadUrl(string url)
        => url.StartsWith(BaseUrl, StringComparison.OrdinalIgnoreCase) && url.Contains("/threads/", StringComparison.OrdinalIgnoreCase);

    // ---------- HTTP + DDoS challenge ----------

    private async Task<string> GetWithChallengeAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
            var html = await response.Content.ReadAsStringAsync(ct);

            if (html.Contains("slowAES") || html.Contains("vddosw3data"))
            {
                if (!SolveChallenge(html))
                    throw new InvalidOperationException("не удалось решить JS-проверку форума");
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");

            return html;
        }

        throw new InvalidOperationException("форум не пропустил запрос (JS-проверка)");
    }

    private bool SolveChallenge(string html)
    {
        try
        {
            var m = Regex.Match(html, @"var\s+_0x[0-9a-f]+\s*=\s*\[(.*?)\]\s*;", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!m.Success) return false;

            var hexes = Regex.Matches(m.Groups[1].Value, "\"([0-9a-f]{32})\"");
            if (hexes.Count < 3) return false;

            var key = Convert.FromHexString(hexes[0].Groups[1].Value);
            var iv = Convert.FromHexString(hexes[1].Groups[1].Value);
            var cipher = Convert.FromHexString(hexes[2].Groups[1].Value);

            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = key;
            aes.IV = iv;
            var plain = aes.CreateDecryptor().TransformFinalBlock(cipher, 0, cipher.Length);
            var value = Convert.ToHexString(plain).ToLowerInvariant();

            _cookies.Add(new Uri(BaseUrl + "/"), new Cookie("R3ACTLB", value) { Path = "/" });
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ---------- Parsing ----------

    private static List<string> ExtractThreadLinks(string html, string sourceUrl)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var baseUri = new Uri(sourceUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? sourceUrl : BaseUrl + sourceUrl);

        foreach (Match m in Regex.Matches(html, "href=\"([^\"]*?/threads/[^\"#?]+)\"", RegexOptions.IgnoreCase))
        {
            var u = WebUtility.HtmlDecode(m.Groups[1].Value);
            if (u.StartsWith("/")) u = BaseUrl + u;
            else if (!u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(baseUri, u, out var abs)) continue;
                u = abs.ToString();
            }

            int postIdx = u.IndexOf("/post-", StringComparison.OrdinalIgnoreCase);
            if (postIdx > 0) u = u[..postIdx];

            if (u.EndsWith("/latest", StringComparison.OrdinalIgnoreCase)) u = u[..^7];
            u = u.TrimEnd('/');

            if (!Regex.IsMatch(u, @"/threads/[^/]+\.\d+$")) continue;
            if (seen.Add(u)) list.Add(u);
        }

        return list;
    }

    public static List<Article> ParseThread(string html, string sourceUrl, string fallbackTitle)
    {
        var result = new List<Article>();
        var threadTitle = ExtractThreadTitle(html);
        if (string.IsNullOrWhiteSpace(threadTitle)) threadTitle = fallbackTitle;

        var bodyHtml = ExtractFirstPostHtml(html);
        var text = HtmlToText(bodyHtml);
        if (string.IsNullOrWhiteSpace(text)) return result;

        var category = Classify(threadTitle);
        var code = CodeFor(category, threadTitle);
        var items = SplitIntoArticles(text, threadTitle);

        foreach (var (number, title, body) in items)
        {
            result.Add(new Article
            {
                Category = category,
                Code = code,
                Number = number,
                Title = title,
                Penalty = ExtractPenalty(body),
                Body = body,
                SourceUrl = sourceUrl,
                Origin = "forum",
            });
        }

        return result;
    }

    private static string ExtractThreadTitle(string html)
    {
        var m = Regex.Match(html, @"<h1[^>]*class=""[^""]*p-title-value[^""]*""[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!m.Success) return "";
        return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]+>", "")), @"\s+", " ").Trim();
    }

    private static string ExtractFirstPostHtml(string html)
    {
        // Сначала ищем тело сообщения: до него в скриптах страницы тоже встречается "bbWrapper".
        int messageBody = html.IndexOf("message-body", StringComparison.OrdinalIgnoreCase);
        if (messageBody < 0) return "";
        int marker = html.IndexOf("bbWrapper", messageBody, StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return "";
        int tagStart = html.LastIndexOf('<', marker);
        int tagEnd = html.IndexOf('>', marker);
        if (tagStart < 0 || tagEnd < 0) return "";

        int pos = tagEnd + 1;
        int depth = 1;
        var divRegex = new Regex(@"<div\b|</div\s*>", RegexOptions.IgnoreCase);
        foreach (Match m in divRegex.Matches(html, pos))
        {
            if (m.Value.StartsWith("</", StringComparison.Ordinal))
            {
                depth--;
                if (depth == 0) return html.Substring(pos, m.Index - pos);
            }
            else
            {
                depth++;
            }
        }

        return html[pos..];
    }

    private static string HtmlToText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var s = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(p|div|li|tr|h[1-6]|blockquote|td)>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<(script|style)[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        s = s.Replace('\u00A0', ' ').Replace("\u200B", "").Replace("\r", "");

        var lines = s.Split('\n')
            .Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim())
            .ToList();

        var sb = new StringBuilder();
        int empty = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                empty++;
                if (empty > 1) continue;
            }
            else
            {
                empty = 0;
            }
            sb.AppendLine(line);
        }

        return sb.ToString().Trim();
    }

    private static readonly Regex NumberLine = new(
        @"^(?:Статья\s+(\d+(?:\.\d+){0,2})|(\d+(?:\.\d+){1,2}))\.?\s*(.*)$",
        RegexOptions.Compiled);

    private static List<(string Number, string Title, string Body)> SplitIntoArticles(string text, string threadTitle)
    {
        var items = new List<(string Number, string Title, string Body)>();
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();

        string pendingHeading = null;
        string curNumber = null;
        string curTitle = null;
        var curBody = new StringBuilder();

        void Flush()
        {
            if (curNumber == null) return;
            var body = curBody.ToString().Trim();
            var title = string.IsNullOrWhiteSpace(curTitle) || curTitle.Length > 100
                ? $"{TrimTo(threadTitle, 70)} — п. {curNumber}"
                : curTitle;
            items.Add((curNumber, title, body));
            curNumber = null;
            curTitle = null;
            curBody.Clear();
        }

        foreach (var line in lines)
        {
            if (line.Length == 0) continue;

            var m = NumberLine.Match(line);
            if (m.Success)
            {
                Flush();
                curNumber = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                var heading = m.Groups[3].Value.Trim().TrimEnd('.');
                int pipe = heading.IndexOf('|');
                if (pipe >= 0) heading = heading[..pipe].Trim().TrimEnd('.');
                if (heading.Length > 0 && heading.Length <= 90)
                {
                    curTitle = heading;
                    pendingHeading = null;
                }
                else
                {
                    curTitle = pendingHeading ?? threadTitle;
                    pendingHeading = null;
                }
                curBody.AppendLine(line);
                continue;
            }

            if (curNumber != null)
            {
                curBody.AppendLine(line);
            }
            else if (line.Length <= 60 && !line.StartsWith("|"))
            {
                pendingHeading = line.TrimEnd(':');
            }
        }

        Flush();

        if (items.Count == 0)
        {
            items.Add(("1", TrimTo(threadTitle, 90), text));
        }

        return items;
    }

    private static string ExtractPenalty(string body)
    {
        var matches = Regex.Matches(body, @"\|\s*([^|\n]+)");
        string best = null;
        foreach (Match m in matches)
        {
            var v = m.Groups[1].Value.Trim().TrimEnd('.');
            if (v.Length == 0) continue;
            var lower = v.ToLowerInvariant();
            if (lower.Contains("demorgan") || lower.Contains("warn") || lower.Contains("ban") ||
                lower.Contains("штраф") || lower.Contains("лет") || lower.Contains("минут") ||
                lower.Contains("выговор") || lower.Contains("арест") || lower.Contains("лишение"))
            {
                best = v;
                break;
            }
        }

        if (best == null) return "—";
        return best.Length > 60 ? best[..57].TrimEnd() + "…" : best;
    }

    private static string TrimTo(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
    }

    public static string Classify(string title)
    {
        var t = (title ?? "").ToLowerInvariant();
        if (t.Contains("конституц")) return "Конституция";
        if (t.Contains("памятк") || t.Contains("миранд")) return "Памятки";
        if (t.Contains("кодекс")) return "Кодексы";
        if (t.Contains("устав") || t.Contains("регламент") || t.Contains("правила") || t.Contains("дисциплинар")) return "Уставы и регламенты";
        if (t.Contains("закон")) return "Законы";
        return "Уставы и регламенты";
    }

    public static string CodeFor(string category, string title)
    {
        var t = (title ?? "").ToLowerInvariant();
        return category switch
        {
            "Конституция" => "КН",
            "Памятки" => "ПАМ",
            "Законы" => "ЗШ",
            "Кодексы" => t.Contains("уголовн") ? "УК"
                : t.Contains("процессуальн") ? "ПК"
                : t.Contains("административн") ? "АК"
                : t.Contains("дорожн") ? "ДК"
                : "КД",
            _ => "УСТ",
        };
    }
}
