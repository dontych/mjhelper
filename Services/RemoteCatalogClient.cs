using System.Net.Http;
using MajHelper.Models;

namespace MajHelper.Services;

/// <summary>
/// Загрузка общего каталога laws.json (например, raw.githubusercontent.com).
/// </summary>
public sealed class RemoteCatalogClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public RemoteCatalogClient()
    {
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "MajHelper/1.0 (WPF; Windows)");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
    }

    public async Task<List<Article>> FetchAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("некорректный URL каталога");

        using var response = await _http.GetAsync(uri, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");

        var json = await response.Content.ReadAsStringAsync(ct);
        return SettingsService.ParseArticles(json);
    }
}
