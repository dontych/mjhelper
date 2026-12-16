using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using MajHelper.Models;

namespace MajHelper.Services;

public static class SettingsService
{
    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MajHelper");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static string SettingsPath => Path.Combine(DataDir, "settings.json");
    private static string CachePath => Path.Combine(DataDir, "articles_cache.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (settings != null)
                {
                    settings.Sources ??= AppSettings.DefaultSources();
                    settings.Favorites ??= new List<string>();
                    if (settings.Sources.Count == 0) settings.Sources = AppSettings.DefaultSources();
                    return settings;
                }
            }
        }
        catch
        {
            // повреждённый файл настроек — используем значения по умолчанию
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // ignore
        }
    }

    public static List<Article> LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return new List<Article>();
            var items = JsonSerializer.Deserialize<List<CachedArticle>>(File.ReadAllText(CachePath), CacheJsonOptions);
            if (items == null) return new List<Article>();
            return items.Select(i => i.ToArticle()).Where(a => a != null).ToList()!;
        }
        catch
        {
            return new List<Article>();
        }
    }

    /// <summary>Разбор laws.json (общий каталог с GitHub или кэш) в список статей.</summary>
    public static List<Article> ParseArticles(string json)
    {
        var items = JsonSerializer.Deserialize<List<CachedArticle>>(json ?? "", CacheJsonOptions);
        if (items == null) return new List<Article>();
        return items
            .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Category) && !string.IsNullOrWhiteSpace(i.Number))
            .Select(i => i.ToArticle())
            .ToList()!;
    }

    public static void SaveCache(IEnumerable<Article> forumArticles)
    {
        try
        {
            var items = forumArticles.Select(CachedArticle.FromArticle).ToList();
            File.WriteAllText(CachePath, JsonSerializer.Serialize(items, CacheJsonOptions));
        }
        catch
        {
            // ignore
        }
    }

    private sealed class CachedArticle
    {
        public string Category { get; set; } = "";
        public string Code { get; set; } = "";
        public string Number { get; set; } = "";
        public string Title { get; set; } = "";
        public string Penalty { get; set; } = "";
        public string Body { get; set; } = "";
        public string SourceUrl { get; set; } = "";
        public List<string> Images { get; set; } = new();

        public static CachedArticle FromArticle(Article a) => new()
        {
            Category = a.Category,
            Code = a.Code,
            Number = a.Number,
            Title = a.Title,
            Penalty = a.Penalty,
            Body = a.Body,
            SourceUrl = a.SourceUrl,
            Images = a.Images ?? new List<string>(),
        };

        public Article ToArticle() => new()
        {
            Category = Category,
            Code = Code,
            Number = Number,
            Title = Title,
            Penalty = Penalty,
            Body = Body,
            SourceUrl = SourceUrl,
            Images = Images ?? new List<string>(),
            Origin = "forum",
        };
    }
}
