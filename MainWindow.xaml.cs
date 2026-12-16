using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MajHelper.Data;
using MajHelper.Models;
using MajHelper.Services;

namespace MajHelper;

public partial class MainWindow : Window
{
    private static readonly KeyGestureConverter GestureConverter = new();
    private static readonly Regex SentenceRegex = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);
    private static readonly Regex NoteRegex = new(
        @"\b(исключени[ея]|примечани[ея]|важно|внимание)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Brush NoteExceptionBrush = FrozenBrush("#F87171");
    private static readonly Brush NoteExceptionBack = FrozenBrush("#2EF87171");
    private static readonly Brush NoteWarningBrush = FrozenBrush("#FBBF24");
    private static readonly Brush NoteWarningBack = FrozenBrush("#2EFBBF24");
    private static readonly Brush NoteImportantBrush = FrozenBrush("#F472B6");
    private static readonly Brush NoteImportantBack = FrozenBrush("#2EF472B6");

    private static Brush FrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private const int WmHotkey = 0x0312;
    private const int HotkeyIdPin = 0x4D01;
    private const int HotkeyIdVisibility = 0x4D02;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly ObservableCollection<Article> _visible = new();
    private readonly ObservableCollection<Article> _case = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _autoTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly ForumClient _forum = new();
    private readonly RemoteCatalogClient _remote = new();

    private HwndSource _hwndSource;
    private bool _pinHotkeyRegistered;
    private bool _visibilityHotkeyRegistered;

    private List<Article> _all = new();
    private AppSettings _settings;
    private AppSettings _editSettings;

    private const int InitialSeconds = 161; // 02:41 — значение из макета
    private int _seconds = InitialSeconds;
    private bool _running;
    private bool _ready;
    private bool _favoritesMode;
    private bool _updating;
    private bool _buildingSections;
    private string _category = "Кодексы";
    private string _codexSection = "";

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

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            if (_ready) Rebuild();
        };

        LawyerNameText.Text = string.IsNullOrWhiteSpace(_settings.LawyerName) ? "Адвокат" : _settings.LawyerName;
        BuildSectionBar();
        UpdateHotkeyTooltips();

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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = (HwndSource)PresentationSource.FromVisual(this);
        _hwndSource?.AddHook(WndProc);
        RegisterGlobalHotkeys();
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        UnregisterGlobalHotkeys();
        base.OnClosed(e);
    }

    // ---------- Data ----------

    private void LoadData()
    {
        var seed = ArticleRepository.CreateAll();
        var cached = SettingsService.LoadCache();

        // Кэш общего каталога заменяет демонстрационный набор; памятки остаются офлайн.
        _all = cached.Count > 0 ? MergeCatalog(cached, seed) : seed;

        PrepareArticles(_all);

        var favs = new HashSet<string>(_settings.Favorites);
        foreach (var a in _all) a.IsFavorite = favs.Contains(a.Key);
    }

    private static List<Article> MergeCatalog(IEnumerable<Article> catalog, IEnumerable<Article> seed)
    {
        var result = catalog.ToList();
        var keys = new HashSet<string>(result.Select(a => a.Key));
        foreach (var item in seed.Where(a => a.Category == "Памятки"))
            if (keys.Add(item.Key)) result.Add(item);
        return result;
    }

    /// <summary>Готовит заголовки и краткие описания; чинит повторы названий тем форума.</summary>
    private static void PrepareArticles(IList<Article> items)
    {
        var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in items.GroupBy(a => a.SourceUrl ?? ""))
        {
            var total = group.Count();
            if (total < 6) continue;

            foreach (var titleGroup in group.GroupBy(a => (a.Title ?? "").Trim(), StringComparer.OrdinalIgnoreCase))
            {
                if (titleGroup.Key.Length == 0) continue;
                if (titleGroup.Count() >= Math.Max(3, total * 0.3)) generic.Add(titleGroup.Key);
            }
        }

        foreach (var article in items)
            article.ApplyDisplayMetadata(generic);
    }

    // ---------- Codex sections ----------

    private static readonly string[] CodexOrder = { "УК", "ПК", "АК", "ДК", "КД" };

    private void BuildSectionBar()
    {
        if (SectionBar == null) return;

        _buildingSections = true;
        SectionBar.Children.Clear();

        var codex = _all.Where(a => a.Category == "Кодексы").ToList();
        var codes = codex.GroupBy(a => a.Code)
            .OrderBy(g => Array.IndexOf(CodexOrder, g.Key) is var i && i >= 0 ? i : 99)
            .ThenBy(g => g.Key)
            .ToList();

        if (_codexSection.Length > 0 && !codes.Any(g => g.Key == _codexSection))
            _codexSection = "";

        AddSectionChip("", $"ВСЕ · {codex.Count}", _codexSection.Length == 0);
        foreach (var group in codes)
            AddSectionChip(group.Key, $"{group.Key} · {group.Count()}", _codexSection == group.Key);

        _buildingSections = false;
    }

    private void AddSectionChip(string code, string text, bool isChecked)
    {
        var chip = new RadioButton
        {
            Style = (Style)FindResource("ChipRadio"),
            Content = text,
            Tag = code,
            GroupName = "codexSection",
            IsChecked = isChecked,
        };
        chip.Checked += (_, _) =>
        {
            if (_buildingSections) return;
            _codexSection = (string)chip.Tag ?? "";
            if (_ready) Rebuild();
        };
        SectionBar.Children.Add(chip);
    }

    private void RefreshSectionBarVisibility()
    {
        var show = !_favoritesMode
                   && string.IsNullOrWhiteSpace(SearchBox.Text)
                   && _category == "Кодексы";
        SectionBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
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
        if (!_ready) return;

        _searchTimer.Stop();
        _searchTimer.Start();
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
            if (_category == "Кодексы" && _codexSection.Length > 0)
                source = source.Where(a => a.Code == _codexSection);
            CategoryTitle.Text = _codexSection.Length > 0 && _category == "Кодексы"
                ? $"{_category.ToUpperInvariant()} · {_codexSection}"
                : _category.ToUpperInvariant();
        }

        RefreshSectionBarVisibility();

        _visible.Clear();
        foreach (var article in source) _visible.Add(article);

        CategoryCount.Text = _visible.Count.ToString();
        EmptyList.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Matches(Article a, string query)
        => a.Number.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Penalty.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
           || a.Body.Contains(query, StringComparison.OrdinalIgnoreCase);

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
            CaseSummary.Text = "0 ст.";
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
        {
            var penalty = Article.IsMeaningfulPenalty(a.Penalty) ? $" ({a.Penalty})" : "";
            sb.AppendLine($"{a.Code} {a.Number} — {a.DisplayTitle}{penalty}");
        }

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
        DetailTitle.Text = a.DisplayTitle;
        DetailMeta.Text = a.MetaLine + (a.Origin == "forum" ? "  ·  форум" : "");
        RenderDetailBody(string.IsNullOrWhiteSpace(a.Body) ? "Текст статьи не загружен." : ApplyLawyerName(a.Body));
        RenderDetailImages(a.Images);
        DetailSourceButton.Visibility = string.IsNullOrEmpty(a.SourceUrl) ? Visibility.Collapsed : Visibility.Visible;
        UpdateDetailButtons();
        DetailOverlay.Visibility = Visibility.Visible;
    }

    private void RenderDetailBody(string text)
    {
        DetailBody.Inlines.Clear();
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length > 0)
            {
                var sentences = SentenceRegex.Split(line);
                for (var j = 0; j < sentences.Length; j++)
                {
                    if (j > 0) DetailBody.Inlines.Add(new Run(" "));
                    AddSentenceRuns(sentences[j]);
                }
            }
            if (i < lines.Length - 1) DetailBody.Inlines.Add(new LineBreak());
        }
    }

    private void AddSentenceRuns(string sentence)
    {
        var match = NoteRegex.Match(sentence);
        if (!match.Success)
        {
            DetailBody.Inlines.Add(new Run(sentence));
            return;
        }

        var (foreground, background) = NoteBrushes(match.Value);
        if (match.Index > 0)
            DetailBody.Inlines.Add(new Run(sentence[..match.Index]));
        DetailBody.Inlines.Add(new Run(match.Value)
        {
            Foreground = foreground,
            Background = background,
            FontWeight = FontWeights.SemiBold,
        });
        var tail = sentence[(match.Index + match.Length)..];
        if (tail.Length > 0)
            DetailBody.Inlines.Add(new Run(tail) { Foreground = foreground, Background = background });
    }

    private static (Brush Foreground, Brush Background) NoteBrushes(string keyword)
    {
        var low = keyword.ToLowerInvariant();
        if (low.StartsWith("примечан")) return (NoteWarningBrush, NoteWarningBack);
        if (low.StartsWith("важно") || low.StartsWith("внимание")) return (NoteImportantBrush, NoteImportantBack);
        return (NoteExceptionBrush, NoteExceptionBack);
    }

    private void RenderDetailImages(IReadOnlyList<string> images)
    {
        DetailImagesList.Children.Clear();
        var urls = (images ?? Array.Empty<string>())
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();
        DetailImagesPanel.Visibility = urls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var url in urls)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(url, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bitmap.DecodePixelWidth = 900;
                bitmap.EndInit();

                var image = new Image
                {
                    Source = bitmap,
                    MaxWidth = 588,
                    MaxHeight = 300,
                    Stretch = Stretch.Uniform,
                    Cursor = Cursors.Hand,
                    ToolTip = "Открыть изображение",
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                image.MouseLeftButtonUp += (_, _) => OpenExternal(url);

                var border = new Border
                {
                    Child = image,
                    BorderBrush = (Brush)FindResource("BorderBrush"),
                    BorderThickness = new Thickness(1),
                    Background = (Brush)FindResource("PanelBrush"),
                    Margin = new Thickness(0, 0, 0, 8),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    ClipToBounds = true,
                };
                image.ImageFailed += (_, _) =>
                {
                    DetailImagesList.Children.Remove(border);
                    if (DetailImagesList.Children.Count == 0)
                        DetailImagesPanel.Visibility = Visibility.Collapsed;
                };
                DetailImagesList.Children.Add(border);
            }
            catch
            {
                // Некорректный URL изображения просто пропускаем.
            }
        }
    }

    private string ApplyLawyerName(string text)
    {
        var name = (_settings.LawyerName ?? "").Trim();
        if (name.Length == 0) return text;
        return text
            .Replace("[Имя Фамилия]", name)
            .Replace("[Имя] [Фамилия]", name)
            .Replace("[Имя и Фамилия]", name);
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

                _all = MergeCatalog(fetched, fresh);
                PrepareArticles(_all);
                BuildSectionBar();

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
        SettingsOverlay.Visibility = Visibility.Visible;

        ProgramPathText.Text = AppContext.BaseDirectory.TrimEnd('\\');
        DataPathText.Text = SettingsService.DataDir;
        AutoUpdateCheck.IsChecked = _editSettings.AutoUpdate;
        RemoteUrlBox.Text = _editSettings.RemoteUrl ?? "";
        LawyerNameBox.Text = _editSettings.LawyerName ?? "";
        SourcesBox.Text = string.Join(Environment.NewLine, _editSettings.Sources);
        UpdateHotkeyButtons();
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseOverlays();

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _capturing = null;

        _editSettings.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _editSettings.RemoteUrl = RemoteUrlBox.Text.Trim();
        var lawyerName = LawyerNameBox.Text.Trim();
        _editSettings.LawyerName = lawyerName.Length > 0 ? lawyerName : "Tommy Harlow";
        var sources = SourcesBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        _editSettings.Sources = sources.Count > 0 ? sources : AppSettings.DefaultSources();

        _settings = _editSettings;
        SettingsService.Save(_settings);
        SearchHotkeyBadge.Text = _settings.HotkeySearch;
        LawyerNameText.Text = _settings.LawyerName;
        UpdateHotkeyTooltips();
        RegisterGlobalHotkeys();
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var def = new AppSettings();
        _editSettings.HotkeySearch = def.HotkeySearch;
        _editSettings.HotkeyRefresh = def.HotkeyRefresh;
        _editSettings.HotkeyCopy = def.HotkeyCopy;
        _editSettings.HotkeyTimer = def.HotkeyTimer;
        _editSettings.HotkeyPin = def.HotkeyPin;
        _editSettings.HotkeyVisibility = def.HotkeyVisibility;
        _capturing = null;
        UpdateHotkeyButtons();
    }

    private void UpdateHotkeyButtons()
    {
        HotkeySearchBtn.Content = _editSettings.HotkeySearch;
        HotkeyRefreshBtn.Content = _editSettings.HotkeyRefresh;
        HotkeyCopyBtn.Content = _editSettings.HotkeyCopy;
        HotkeyTimerBtn.Content = _editSettings.HotkeyTimer;
        HotkeyPinBtn.Content = _editSettings.HotkeyPin;
        HotkeyVisibilityBtn.Content = _editSettings.HotkeyVisibility;
    }

    private void UpdateHotkeyTooltips()
    {
        PinToggle.ToolTip = $"Закрепить поверх окон ({_settings.HotkeyPin})";
        MinimizeButton.ToolTip = $"Свернуть ({_settings.HotkeyVisibility} — скрыть / показать)";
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
            case "pin": _editSettings.HotkeyPin = gesture; break;
            case "visibility": _editSettings.HotkeyVisibility = gesture; break;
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

        if (MatchesGesture(e, _settings.HotkeyVisibility))
        {
            e.Handled = true;
            ToggleVisibility();
        }
        else if (MatchesGesture(e, _settings.HotkeyPin))
        {
            e.Handled = true;
            TogglePin();
        }
        else if (MatchesGesture(e, _settings.HotkeySearch))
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

    // ---------- Global hotkeys / pin / visibility ----------

    private void RegisterGlobalHotkeys()
    {
        UnregisterGlobalHotkeys();
        if (_hwndSource == null) return;

        _pinHotkeyRegistered = TryRegister(_settings.HotkeyPin, HotkeyIdPin);
        _visibilityHotkeyRegistered = TryRegister(_settings.HotkeyVisibility, HotkeyIdVisibility);
    }

    private bool TryRegister(string gesture, int id)
    {
        if (!TryParseGesture(gesture, out var mods, out var vk)) return false;
        try
        {
            return RegisterHotKey(_hwndSource.Handle, id, mods, vk);
        }
        catch
        {
            return false;
        }
    }

    private void UnregisterGlobalHotkeys()
    {
        if (_hwndSource == null) return;
        if (_pinHotkeyRegistered) UnregisterHotKey(_hwndSource.Handle, HotkeyIdPin);
        if (_visibilityHotkeyRegistered) UnregisterHotKey(_hwndSource.Handle, HotkeyIdVisibility);
        _pinHotkeyRegistered = false;
        _visibilityHotkeyRegistered = false;
    }

    private static bool TryParseGesture(string gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture)) return false;

        try
        {
            if (GestureConverter.ConvertFromString(gesture) is not KeyGesture keyGesture) return false;
            if (keyGesture.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= 0x0002;
            if (keyGesture.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= 0x0001;
            if (keyGesture.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= 0x0004;
            if (keyGesture.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= 0x0008;

            var key = keyGesture.Key;
            virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
            return virtualKey != 0;
        }
        catch
        {
            return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            if (_capturing != null || SettingsOverlay.Visibility == Visibility.Visible)
                return IntPtr.Zero;

            switch (wParam.ToInt32())
            {
                case HotkeyIdPin:
                    TogglePin();
                    handled = true;
                    break;
                case HotkeyIdVisibility:
                    ToggleVisibility();
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private void TogglePin() => PinToggle.IsChecked = PinToggle.IsChecked != true;

    private void ToggleVisibility()
    {
        if (IsVisible)
        {
            // Если глобальная клавиша не зарегистрирована, окно можно потерять: сворачиваем.
            if (_visibilityHotkeyRegistered) Hide();
            else WindowState = WindowState.Minimized;
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void PinToggle_Changed(object sender, RoutedEventArgs e)
    {
        Topmost = PinToggle.IsChecked == true;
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
