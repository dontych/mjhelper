using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MajHelper.Data;
using MajHelper.Models;
using MajHelper.Services;

namespace MajHelper;

public partial class MainWindow : Window
{
    private static readonly KeyGestureConverter GestureConverter = new();

    private readonly ObservableCollection<Article> _visible = new();
    private readonly ObservableCollection<Article> _case = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _autoTimer;
    private readonly ForumClient _forum = new();
    private readonly RemoteCatalogClient _remote = new();

    private List<Article> _all = new();
    private AppSettings _settings;
    private AppSettings _editSettings;

    private const int InitialSeconds = 161; // 02:41 — значение из макета
    private int _seconds = InitialSeconds;
    private bool _running;
    private bool _ready;
    private bool _favoritesMode;
    private bool _updating;
    private string _category = "Кодексы";

    private Article _detailArticle;
    private string _capturing;
    private Button _captureButton;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsService.Load();
        LoadData();

        ArticlesList.ItemsSource = _visible;
        CaseList.ItemsSource = _case;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _seconds++;
            UpdateTimer();
        };

        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _autoTimer.Tick += async (_, _) =>
        {
            if (_settings.AutoUpdate && !_updating) await UpdateFromForumAsync(false);
        };
        _autoTimer.Start();

        _ready = true;
        CodesButton.IsChecked = true;
        SearchHotkeyBadge.Text = _settings.HotkeySearch;
        UpdateTimer();
        UpdateCaseUi();

        StateChanged += (_, _) => UpdateMaximizeGlyph();
        Loaded += async (_, _) =>
        {
            if (_settings.AutoUpdate) await UpdateFromForumAsync(false);
        };
    }

    // ---------- Data ----------

    private void LoadData()
    {
        var seed = ArticleRepository.CreateAll();
        var cached = SettingsService.LoadCache();
        _all = seed.Concat(cached).ToList();

        var favs = new HashSet<string>(_settings.Favorites);
        foreach (var a in _all) a.IsFavorite = favs.Contains(a.Key);
    }

    // ---------- Search / categories ----------

    private void Category_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        var radio = (RadioButton)sender;
        _favoritesMode = ReferenceEquals(radio, FavButton);
        if (!_favoritesMode) _category = (string)radio.Tag;
        Rebuild();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (_ready) Rebuild();
    }

    private void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => SearchBox.SelectAll();

    private void Rebuild()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        IEnumerable<Article> source = _all;

        if (query.Length > 0)
        {
            source = source.Where(a => Matches(a, query));
            CategoryTitle.Text = "ПОИСК";
        }
        else if (_favoritesMode)
        {
            source = source.Where(a => a.IsFavorite);
            CategoryTitle.Text = "ИЗБРАННОЕ";
        }
        else
        {
            source = source.Where(a => a.Category == _category);
            CategoryTitle.Text = _category.ToUpperInvariant();
        }

        _visible.Clear();
        foreach (var article in source) _visible.Add(article);

        CategoryCount.Text = _visible.Count.ToString();
        EmptyList.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Matches(Article a, string query)
        => a.Number.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Penalty.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Category.Contains(query, StringComparison.OrdinalIgnoreCase);

    // ---------- Articles / favorites / case ----------

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Article article })
            ToggleFavorite(article);
    }

    private void ToggleFavorite(Article article)
    {
        article.IsFavorite = !article.IsFavorite;
        PersistFavorites();
        if (_favoritesMode) Rebuild();
        if (_detailArticle == article) UpdateDetailButtons();
    }

    private void PersistFavorites()
    {
        _settings.Favorites = _all.Where(a => a.IsFavorite).Select(a => a.Key).Distinct().ToList();
        SettingsService.Save(_settings);
    }

    private void ToggleCase_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Article article })
            ToggleCase(article);
    }

    private void ToggleCase(Article article)
    {
        if (article.IsInCase)
        {
            RemoveFromCase(article);
        }
        else
        {
            article.IsInCase = true;
            _case.Add(article);
            UpdateCaseUi();
            if (_detailArticle == article) UpdateDetailButtons();
        }
    }

    private void RemoveFromCase_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Article article })
            RemoveFromCase(article);
    }

    private void RemoveFromCase(Article article)
    {
        article.IsInCase = false;
        _case.Remove(article);
        UpdateCaseUi();
        if (_detailArticle == article) UpdateDetailButtons();
    }

    private void UpdateCaseUi()
    {
        CaseCount.Text = _case.Count.ToString();
        CaseEmpty.Visibility = _case.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_case.Count == 0)
        {
            CaseSummary.Text = "—";
            return;
        }

        var years = _case.Sum(a => a.MaxYears ?? 0);
        CaseSummary.Text = years > 0 ? $"{_case.Count} ст. · до {years} лет" : $"{_case.Count} ст.";
    }

    private async void CopyAll_Click(object sender, RoutedEventArgs e) => await CopyCaseAsync();

    private async Task CopyCaseAsync()
    {
        if (_case.Count == 0) return;

        var sb = new StringBuilder();
        foreach (var a in _case)
            sb.AppendLine($"{a.Code} {a.Number} — {a.Title} ({a.Penalty})");

        try
        {
            Clipboard.SetText(sb.ToString());
        }
        catch
        {
            // Буфер обмена может быть занят другим процессом.
            return;
        }

        CopyButton.Content = "Скопировано";
        await Task.Delay(1200);
        CopyButton.Content = "Копировать всё";
    }

    // ---------- Detail view ----------

    private void ViewArticle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Article article })
            OpenDetail(article);
    }

    private void OpenDetail(Article a)
    {
        _detailArticle = a;
        DetailBadge.Background = a.CodeBrush;
        DetailBadgeText.Text = a.Code;
        DetailNumber.Text = a.Number;
        DetailTitle.Text = a.Title;
        DetailMeta.Text = $"{a.Category}  ·  {a.Penalty}" + (a.Origin == "forum" ? "  ·  форум" : "");
        DetailBody.Text = string.IsNullOrWhiteSpace(a.Body) ? "Текст статьи не загружен." : a.Body;
        DetailSourceButton.Visibility = string.IsNullOrEmpty(a.SourceUrl) ? Visibility.Collapsed : Visibility.Visible;
        UpdateDetailButtons();
        DetailOverlay.Visibility = Visibility.Visible;
    }

    private void UpdateDetailButtons()
    {
        if (_detailArticle == null) return;
        DetailFavButton.Content = _detailArticle.IsFavorite ? "★ В избранном" : "☆ В избранное";
        DetailCaseButton.Content = _detailArticle.IsInCase ? "✓ В кейсе" : "+ В кейс";
    }

    private void DetailFav_Click(object sender, RoutedEventArgs e)
    {
        if (_detailArticle != null) ToggleFavorite(_detailArticle);
    }

    private void DetailCase_Click(object sender, RoutedEventArgs e)
    {
        if (_detailArticle != null) ToggleCase(_detailArticle);
    }

    private void DetailSource_Click(object sender, RoutedEventArgs e)
    {
        if (_detailArticle != null && !string.IsNullOrEmpty(_detailArticle.SourceUrl))
            OpenExternal(_detailArticle.SourceUrl);
    }

    private void DetailClose_Click(object sender, RoutedEventArgs e) => DetailOverlay.Visibility = Visibility.Collapsed;

    private static void OpenExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    // ---------- Forum auto-update ----------

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await UpdateFromForumAsync(true);

    private async Task UpdateFromForumAsync(bool manual)
    {
        if (_updating) return;
        _updating = true;
        RefreshButton.IsEnabled = false;
        UpdateStatus.ToolTip = null;
        UpdateStatus.Text = "ОБНОВЛЕНИЕ…";
        UpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");

        try
        {
            var errors = new List<string>();
            List<Article> fetched = null;

            // 1) Общий каталог laws.json (если задан URL) — основной источник для всех пользователей.
            var remoteUrl = _settings.RemoteUrl?.Trim() ?? "";
            if (remoteUrl.Length > 0)
            {
                try
                {
                    var remoteItems = await Task.Run(() => _remote.FetchAsync(remoteUrl, CancellationToken.None));
                    if (remoteItems.Count > 0)
                    {
                        fetched = remoteItems;
                    }
                    else
                    {
                        errors.Add("общий каталог пуст");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"каталог: {ex.Message}");
                }
            }

            // 2) Фолбэк: прямой сбор с форума по источникам из настроек.
            if (fetched == null)
            {
                var sources = _settings.Sources.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (sources.Count == 0)
                    throw new InvalidOperationException(remoteUrl.Length > 0
                        ? "Каталог недоступен, а источники форума не указаны"
                        : "Не указаны источники в настройках");

                var result = await Task.Run(() => _forum.FetchAsync(sources, CancellationToken.None));
                fetched = result.Articles;
                errors.AddRange(result.Errors);
            }

            if (fetched.Count > 0)
            {
                var caseKeys = _case.Select(a => a.Key).ToList();
                var favs = new HashSet<string>(_settings.Favorites);

                var fresh = ArticleRepository.CreateAll();
                foreach (var a in fresh)
                {
                    a.IsFavorite = favs.Contains(a.Key);
                    a.IsInCase = caseKeys.Contains(a.Key);
                }
                foreach (var a in fetched)
                {
                    a.IsFavorite = favs.Contains(a.Key);
                    a.IsInCase = caseKeys.Contains(a.Key);
                }

                _all = fresh.Concat(fetched).ToList();

                _case.Clear();
                foreach (var key in caseKeys)
                {
                    var item = _all.FirstOrDefault(a => a.Key == key);
                    if (item != null) _case.Add(item);
                }

                SettingsService.SaveCache(fetched);
                Rebuild();
                UpdateCaseUi();

                var suffix = errors.Count > 0 ? $" · ошибок: {errors.Count}" : "";
                UpdateStatus.Text = $"ОБНОВЛЕНО {DateTime.Now:HH:mm} · +{fetched.Count}{suffix}";
                UpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
                UpdateStatus.ToolTip = errors.Count > 0 ? string.Join("\n", errors) : null;
            }
            else
            {
                var msg = errors.Count > 0 ? string.Join("\n", errors) : "Не найдено статей для обновления";
                ShowUpdateError(msg);
            }
        }
        catch (Exception ex)
        {
            ShowUpdateError(ex.Message);
        }
        finally
        {
            _updating = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void ShowUpdateError(string message)
    {
        UpdateStatus.Text = "ОШИБКА ОБНОВЛЕНИЯ";
        UpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("ErrorBrush");
        UpdateStatus.ToolTip = message;
    }

    // ---------- Settings ----------

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        _editSettings = _settings.Clone();
        ProgramPathText.Text = AppContext.BaseDirectory.TrimEnd('\\');
        DataPathText.Text = SettingsService.DataDir;
        AutoUpdateCheck.IsChecked = _editSettings.AutoUpdate;
        RemoteUrlBox.Text = _editSettings.RemoteUrl ?? "";
        SourcesBox.Text = string.Join(Environment.NewLine, _editSettings.Sources);
        UpdateHotkeyButtons();
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseOverlays();

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _capturing = null;

        _editSettings.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _editSettings.RemoteUrl = RemoteUrlBox.Text.Trim();
        var sources = SourcesBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        _editSettings.Sources = sources.Count > 0 ? sources : AppSettings.DefaultSources();

        _settings = _editSettings;
        SettingsService.Save(_settings);
        SearchHotkeyBadge.Text = _settings.HotkeySearch;
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var def = new AppSettings();
        _editSettings.HotkeySearch = def.HotkeySearch;
        _editSettings.HotkeyRefresh = def.HotkeyRefresh;
        _editSettings.HotkeyCopy = def.HotkeyCopy;
        _editSettings.HotkeyTimer = def.HotkeyTimer;
        _capturing = null;
        UpdateHotkeyButtons();
    }

    private void UpdateHotkeyButtons()
    {
        HotkeySearchBtn.Content = _editSettings.HotkeySearch;
        HotkeyRefreshBtn.Content = _editSettings.HotkeyRefresh;
        HotkeyCopyBtn.Content = _editSettings.HotkeyCopy;
        HotkeyTimerBtn.Content = _editSettings.HotkeyTimer;
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        _captureButton = button;
        _capturing = (string)button.Tag;
        button.Content = "Нажмите…";
    }

    private void HandleCapture(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None && !(key >= Key.F1 && key <= Key.F24))
            return; // требуем модификатор (или F-клавишу)

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(key.ToString());
        var gesture = string.Join("+", parts);

        switch (_capturing)
        {
            case "search": _editSettings.HotkeySearch = gesture; break;
            case "refresh": _editSettings.HotkeyRefresh = gesture; break;
            case "copy": _editSettings.HotkeyCopy = gesture; break;
            case "timer": _editSettings.HotkeyTimer = gesture; break;
        }

        _capturing = null;
        _captureButton = null;
        UpdateHotkeyButtons();
    }

    private static bool MatchesGesture(KeyEventArgs e, string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return false;
        try
        {
            if (GestureConverter.ConvertFromString(gesture) is KeyGesture g)
                return g.Key == e.Key && g.Modifiers == Keyboard.Modifiers;
        }
        catch
        {
            // некорректная комбинация
        }
        return false;
    }

    private void OpenProgramFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(AppContext.BaseDirectory);
    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(SettingsService.DataDir);

    private static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    // ---------- Timer ----------

    private void StartTimer_Click(object sender, RoutedEventArgs e) => ToggleTimer();

    private void ToggleTimer()
    {
        _running = !_running;
        if (_running) _timer.Start();
        else _timer.Stop();

        StartButton.Content = _running ? "Пауза" : "Старт";
    }

    private void ResetTimer_Click(object sender, RoutedEventArgs e)
    {
        _running = false;
        _timer.Stop();
        _seconds = 0;
        StartButton.Content = "Старт";
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        var t = TimeSpan.FromSeconds(_seconds);
        TimerText.Text = _seconds >= 3600 ? t.ToString(@"hh\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    // ---------- Overlays / window chrome / hotkeys ----------

    private void OverlayBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseOverlays();

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void CloseOverlays()
    {
        _capturing = null;
        _captureButton = null;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        DetailOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturing != null)
        {
            HandleCapture(e);
            return;
        }

        if (SettingsOverlay.Visibility == Visibility.Visible || DetailOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseOverlays();
                e.Handled = true;
            }
            return;
        }

        if (MatchesGesture(e, _settings.HotkeySearch))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (MatchesGesture(e, _settings.HotkeyRefresh))
        {
            e.Handled = true;
            if (!_updating) _ = UpdateFromForumAsync(true);
        }
        else if (MatchesGesture(e, _settings.HotkeyCopy))
        {
            e.Handled = true;
            _ = CopyCaseAsync();
        }
        else if (MatchesGesture(e, _settings.HotkeyTimer))
        {
            e.Handled = true;
            ToggleTimer();
        }
    }

    private void PinToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Topmost = PinToggle.IsChecked == true;
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
            // DragMove бросает исключение, если кнопка мыши уже отпущена.
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaximizeGlyph()
        => MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
