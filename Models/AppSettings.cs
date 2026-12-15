using System.Text.Json.Serialization;

namespace MajHelper.Models;

public sealed class AppSettings
{
    public string Server { get; set; } = "Memphis";
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Публичный URL общего каталога laws.json (GitHub raw). Если задан — используется вместо сбора с форума.</summary>
    public string RemoteUrl { get; set; } = "https://raw.githubusercontent.com/dontych/mjhelper/main/laws.json";

    public string HotkeySearch { get; set; } = "Ctrl+K";
    public string HotkeyRefresh { get; set; } = "Ctrl+R";
    public string HotkeyCopy { get; set; } = "Ctrl+Shift+C";
    public string HotkeyTimer { get; set; } = "Ctrl+T";
    public string HotkeyPin { get; set; } = "Ctrl+P";
    public string HotkeyVisibility { get; set; } = "Ctrl+H";

    /// <summary>Имя адвоката для памяток и профиля в приложении.</summary>
    public string LawyerName { get; set; } = "Tommy Harlow";

    public List<string> Favorites { get; set; } = new();
    public List<string> Sources { get; set; } = DefaultSources();

    public static List<string> DefaultSources() => new()
    {
        "https://forum.majestic-rp.ru/forums/memphis.1523/",
        "https://forum.majestic-rp.ru/threads/pravila-gosudarstvennykh-organizatsii.8672/",
    };

    public AppSettings Clone() => new()
    {
        Server = Server,
        AutoUpdate = AutoUpdate,
        RemoteUrl = RemoteUrl,
        HotkeySearch = HotkeySearch,
        HotkeyRefresh = HotkeyRefresh,
        HotkeyCopy = HotkeyCopy,
        HotkeyTimer = HotkeyTimer,
        HotkeyPin = HotkeyPin,
        HotkeyVisibility = HotkeyVisibility,
        LawyerName = LawyerName,
        Favorites = new List<string>(Favorites),
        Sources = new List<string>(Sources),
    };
}
