using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace MajHelper.Models;

public sealed class Article : INotifyPropertyChanged
{
    private static readonly Regex ArticlePrefix = new(
        @"^\s*(?:Статья\s+\d+(?:\.\d+)*|\d+(?:\.\d+)+)[.:]?\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SentenceSplit = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);
    private static readonly Dictionary<string, Brush> CodeBrushes = new()
    {
        ["УК"] = Freeze("#EF4444"),
        ["АК"] = Freeze("#F59E0B"),
        ["ДК"] = Freeze("#38BDF8"),
        ["ПК"] = Freeze("#A78BFA"),
        ["КН"] = Freeze("#F472B6"),
        ["ЗШ"] = Freeze("#34D399"),
        ["КД"] = Freeze("#60A5FA"),
        ["ПАМ"] = Freeze("#8B92A2"),
        ["УСТ"] = Freeze("#94A3B8"),
    };

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public string Category { get; init; } = "Кодексы";
    public string Code { get; init; } = "ПАМ";
    public string Number { get; init; } = "";
    public string Title { get; init; } = "";
    public string Penalty { get; init; } = "—";
    public string Body { get; init; } = "";
    public List<string> Images { get; init; } = new();
    public string SourceUrl { get; init; } = "";
    public string Origin { get; init; } = "seed";
    public int? MaxYears { get; init; }

    /// <summary>Стабильный ключ для избранного/кейса/кэша.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => Origin == "forum" && SourceUrl.Length > 0
        ? $"{Category}|{SourceUrl}|{Number}"
        : $"{Category}|{Code}|{Number}";

    [System.Text.Json.Serialization.JsonIgnore]
    public Brush CodeBrush => CodeBrushes.TryGetValue(Code, out var b) ? b : CodeBrushes["ПАМ"];

    /// <summary>Человеческое название кодекса/раздела для подписи статьи.</summary>
    public string CodeName => Code switch
    {
        "УК" => "Уголовный кодекс",
        "ПК" => "Процессуальный кодекс",
        "АК" => "Административный кодекс",
        "ДК" => "Дорожный кодекс",
        "КД" => "Кодекс штата",
        "КН" => "Конституция",
        "ЗШ" => "Закон штата",
        "УСТ" => "Устав / регламент",
        "ПАМ" => "Памятка",
        _ => "Статья",
    };

    private string _displayTitle;
    private string _summary;

    /// <summary>Заголовок без технических повторов названия темы форума.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(_displayTitle) ? Title : _displayTitle;

    /// <summary>Короткая строка под заголовком: наказание или первое предложение статьи.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary => string.IsNullOrWhiteSpace(_summary) ? FallbackSummary() : _summary;

    /// <summary>Строка метаданных для карточки статьи.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string MetaLine => IsMeaningfulPenalty(Penalty)
        ? $"{Category}  ·  {CodeName}  ·  {Penalty}"
        : $"{Category}  ·  {CodeName}";

    public static bool IsMeaningfulPenalty(string penalty)
    {
        var p = (penalty ?? "").Trim();
        return p.Length > 0 && p is not "—" and not "-" and not "–";
    }

    /// <summary>
    /// Вычисляет отображаемые заголовок и краткое описание. <paramref name="genericTitles"/>
    /// содержит названия тем форума, которые повторяются у большинства статей раздела.
    /// </summary>
    public void ApplyDisplayMetadata(ISet<string> genericTitles)
    {
        var title = (Title ?? "").Trim();
        var generic = title.Length == 0
                      || title.Length > 110
                      || (genericTitles != null && genericTitles.Contains(title))
                      || title.Equals(CodeName, StringComparison.OrdinalIgnoreCase)
                      || title.Equals(Category, StringComparison.OrdinalIgnoreCase);

        var derived = DeriveTitle();
        _displayTitle = generic && derived.Length > 0 ? derived : title;
        _summary = DeriveSummary(_displayTitle);

        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(MetaLine));
    }

    private string PrepareBody()
    {
        var text = (Body ?? "").Replace("\r", "").Trim();
        if (text.Length == 0) return "";
        text = ArticlePrefix.Replace(text, "", 1);
        text = Regex.Replace(text, @"[ \t]+", " ");
        return text;
    }

    private string DeriveTitle()
    {
        var text = PrepareBody();
        if (text.Length == 0) return CodeName;

        var first = SentenceSplit.Split(text)[0]
            .Replace("\n", " ")
            .Trim()
            .TrimEnd('.', ';', ':', ',');
        if (first.Length < 5) first = text.Split('\n')[0].Trim().TrimEnd('.', ';', ':');
        if (first.Length == 0) return CodeName;
        return Cut(first, 96);
    }

    private string DeriveSummary(string title)
    {
        if (IsMeaningfulPenalty(Penalty)) return Penalty.Trim();

        var text = PrepareBody();
        if (text.Length == 0) return CodeName;

        var sentences = SentenceSplit.Split(text)
            .Select(s => s.Replace("\n", " ").Trim().TrimEnd('.', ';'))
            .Where(s => s.Length >= 12);

        var compareTitle = title.TrimEnd('…').Trim();
        foreach (var sentence in sentences)
        {
            if (sentence.StartsWith(compareTitle, StringComparison.OrdinalIgnoreCase)) continue;
            if (compareTitle.StartsWith(sentence, StringComparison.OrdinalIgnoreCase)) continue;
            return Cut(sentence, 110);
        }

        return CodeName;
    }

    private string FallbackSummary() => IsMeaningfulPenalty(Penalty) ? Penalty.Trim() : CodeName;

    private static string Cut(string value, int max)
    {
        value = value.Replace("\n", " ").Trim();
        if (value.Length <= max) return value;
        var cut = value[..(max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > max / 2) cut = cut[..space];
        return cut.TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    private bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value) return;
            _isFavorite = value;
            OnPropertyChanged();
        }
    }

    private bool _isInCase;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsInCase
    {
        get => _isInCase;
        set
        {
            if (_isInCase == value) return;
            _isInCase = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
