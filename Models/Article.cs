using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace MajHelper.Models;

public sealed class Article : INotifyPropertyChanged
{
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
