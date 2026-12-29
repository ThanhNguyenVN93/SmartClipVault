using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SmartClipVault.Data;
using SmartClipVault.Models;
using SmartClipVault.Services;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;

namespace SmartClipVault;

public partial class MainWindow : Window
{
    private const int SearchDebounceMs = 150;
    private const int MaxThumbnailCacheEntries = 150;
    private const int MaxConcurrentThumbnailLoads = 4;

    private enum ClipFilterMode { All, Text, Images }

    private sealed class ClipRow : INotifyPropertyChanged
    {
        private ImageSource? _thumbnail;

        public ClipRow(string preview, string typeLabel, string previewColor, ClipItem clip,
                       ImageSource? thumbnail = null, Brush? swatchBrush = null,
                       Visibility swatchVisibility = Visibility.Collapsed,
                       string? sourceApp = null)
        {
            Preview = preview;
            TypeLabel = typeLabel;
            PreviewColor = previewColor;
            Clip = clip;
            _thumbnail = thumbnail;
            SwatchBrush = swatchBrush;
            SwatchVisibility = swatchVisibility;
            SourceApp = sourceApp;
            SourceAppVisibility = string.IsNullOrWhiteSpace(sourceApp) ? Visibility.Collapsed : Visibility.Visible;
        }

        public string Preview { get; }
        public string TypeLabel { get; }
        public string PreviewColor { get; }
        public ClipItem Clip { get; }
        public Brush? SwatchBrush { get; }
        public Visibility SwatchVisibility { get; }
        public string? SourceApp { get; }
        public Visibility SourceAppVisibility { get; }

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (ReferenceEquals(_thumbnail, value))
                    return;

                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailVisibility)));
            }
        }

        public Visibility ThumbnailVisibility => _thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static readonly SolidColorBrush ActiveFilterBrush = CreateFrozenBrush(0x26, 0x4F, 0x78);
    private static readonly SolidColorBrush InactiveFilterBrush = CreateFrozenBrush(0x2D, 0x2D, 0x30);

    private static readonly Regex HexColorRegex =
        new(@"^#(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$", RegexOptions.Compiled);

    private DatabaseService? _db;
    private List<ClipItem> _clips = [];
    private readonly Dictionary<string, ImageSource> _thumbnailCache = new(StringComparer.OrdinalIgnoreCase);
    private ClipFilterMode _currentFilter = ClipFilterMode.All;
    private CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _pinnedCts;
    private CancellationTokenSource? _thumbnailCts;
    private bool _isClosed;
    private bool _isLocked;
    private bool _welcomeDismissed;

    internal bool IsLocked => _isLocked;
    internal long? SelectedBoardId => (BoardListBox.SelectedItem as BoardItem)?.Id;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public MainWindow()
    {
        InitializeComponent();
    }

    public void Initialize(DatabaseService db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        if (Application.Current is App app)
        {
            app.IncognitoChanged += OnAppIncognitoChanged;
            UpdateIncognitoButton(app.IsIncognito);
            Activated += OnMainWindowActivated;
            Deactivated += OnMainWindowDeactivated;
            app.Localization.LanguageChanged -= OnLanguageChanged;
            app.Localization.LanguageChanged += OnLanguageChanged;
        }
        _ = LoadInitialDataAsync();
    }

    public Task RefreshClipsAsync(string? search = null, CancellationToken cancellationToken = default)
        => LoadClipsInternalAsync(search, cancellationToken);

    public Task ReloadDataAsync()
        => LoadInitialDataAsync();

    internal async Task SyncExternalDataChangeAsync(long? selectBoardId = null)
    {
        if (_db is null || _isClosed)
            return;

        try
        {
            var token = _lifetimeCts.Token;
            var targetBoardId = selectBoardId ?? SelectedBoardId;
            await LoadClipsInternalAsync(SearchBox.Text, token).ConfigureAwait(true);
            await RefreshBoardsAsync(targetBoardId, token).ConfigureAwait(true);
        await RefreshSavedPromptsAsync(cancellationToken: token).ConfigureAwait(true);
            if (BoardListBox.SelectedItem is BoardItem board)
                await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"MainWindow external sync failed: {ex}");
        }
    }

    public void SetBackupRestoreEnabled(bool enabled)
    {
        BackupButton.IsEnabled = enabled;
        RestoreButton.IsEnabled = enabled;
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;

        Activated -= OnMainWindowActivated;
        Deactivated -= OnMainWindowDeactivated;
        if (Application.Current is App app)
        {
            app.IncognitoChanged -= OnAppIncognitoChanged;
            app.Localization.LanguageChanged -= OnLanguageChanged;
        }

        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;

        _pinnedCts?.Cancel();
        _pinnedCts?.Dispose();
        _pinnedCts = null;

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        _thumbnailCache.Clear();
        ClipListBox.ItemsSource = null;
        BoardListBox.ItemsSource = null;
        PinnedClipListBox.ItemsSource = null;
        _clips = [];
        _db = null;

        base.OnClosed(e);
    }

    private async Task LoadInitialDataAsync()
    {
        try
        {
            _thumbnailCache.Clear();
            var token = _lifetimeCts.Token;
            await LoadClipsInternalAsync(SearchBox.Text, token).ConfigureAwait(true);
            await RefreshBoardsAsync(selectBoardId: null, token).ConfigureAwait(true);
        await RefreshSavedPromptsAsync(cancellationToken: token).ConfigureAwait(true);
            if (!token.IsCancellationRequested)
            {
                if (BoardListBox.SelectedItem is null && BoardListBox.Items.Count > 0)
                {
                    BoardListBox.SelectedIndex = 0;
                }
                else
                {
                    PinnedClipListBox.ItemsSource = null;
                    UpdatePinnedLabel();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"MainWindow failed to load initial data: {ex}");
        }
    }

    private void OnMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (!_isLocked)
            ClipListBox.SelectAll();
    }

    private void OnDeselectAllClick(object sender, RoutedEventArgs e)
    {
        if (!_isLocked)
            ClipListBox.UnselectAll();
    }

    private void OnClearHistoryRangeClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null || sender is not MenuItem mi || mi.Tag is not string tag)
            return;

        if (tag == "all")
        {
            var confirm = MessageBox.Show(this,
                "Do you really want to remove ALL unpinned clipboard history items?",
                "SmartClipVault", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
            _db.ClearUnpinnedHistory();
        }
        else
        {
            var window = tag switch
            {
                "1h" => TimeSpan.FromHours(1),
                "2h" => TimeSpan.FromHours(2),
                "1d" => TimeSpan.FromDays(1),
                "3d" => TimeSpan.FromDays(3),
                "7d" => TimeSpan.FromDays(7),
                "30d" => TimeSpan.FromDays(30),
                _ => TimeSpan.Zero
            };
            if (window <= TimeSpan.Zero)
                return;
            _db.DeleteRecentUnpinnedClips(window);
        }

        RefreshClips();
        Views.ToastWindow.ShowToast("History cleared!");
    }

    private int _panelMode; // 0 = Both, 1 = History only, 2 = Boards only

    private void OnAlwaysOnTopClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        AlwaysOnTopButton.Background = Topmost
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x4F, 0x78))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2D, 0x2D, 0x30));
        Views.ToastWindow.ShowToast(Topmost ? "Always on Top: ON" : "Always on Top: OFF");
    }

    private void OnPanelModeClick(object sender, RoutedEventArgs e)
    {
        _panelMode = (_panelMode + 1) % 3;
        switch (_panelMode)
        {
            case 0:
                LeftCol.Width = new GridLength(1, GridUnitType.Star);
                SplitterCol.Width = new GridLength(4);
                RightCol.Width = new GridLength(320);
                PanelModeButton.Content = "Panels: Both";
                break;
            case 1:
                LeftCol.Width = new GridLength(1, GridUnitType.Star);
                SplitterCol.Width = new GridLength(0);
                RightCol.Width = new GridLength(0);
                PanelModeButton.Content = "Panels: History";
                break;
            case 2:
                LeftCol.Width = new GridLength(0);
                SplitterCol.Width = new GridLength(0);
                RightCol.Width = new GridLength(1, GridUnitType.Star);
                PanelModeButton.Content = "Panels: Boards";
                break;
        }
    }

    public void ClearUnpinnedHistoryFromSettings()
    {
        if (_isLocked || _db is null)
            return;
        _db.ClearUnpinnedHistory();
        RefreshClips();
    }

    public void RefreshClips()
    {
        if (!_isClosed)
            _ = LoadClipsInternalAsync(SearchBox?.Text, CancellationToken.None);
    }

    private async Task LoadClipsInternalAsync(string? search, CancellationToken cancellationToken)
    {
        if (_isClosed || _db is null)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        var isAdvanced = IsAdvancedSearchQuery(search);
        var clips = await _db.GetRecentClipsAsync(isAdvanced ? null : search, isAdvanced ? 250 : 100, linkedCts.Token).ConfigureAwait(true);
        if (linkedCts.Token.IsCancellationRequested)
            return;

        _clips = clips;
        PruneThumbnailCache();
        ApplyClipFilter();
    }

    public static bool IsAdvancedSearchQuery(string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
            return false;
        var s = search.Trim();
        return s.StartsWith("app:", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("regex:", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("type:", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesAdvancedSearch(ClipItem clip, string? search)
        => MatchesAdvancedSearch(clip, search, precompiledRegex: null);

    private static bool MatchesAdvancedSearch(ClipItem clip, string? search, Regex? precompiledRegex)
    {
        if (string.IsNullOrWhiteSpace(search))
            return true;

        var s = search.Trim();
        if (s.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var appFilter = s[4..].Trim();
            return !string.IsNullOrEmpty(appFilter) &&
                   clip.SourceApp?.Contains(appFilter, StringComparison.OrdinalIgnoreCase) == true;
        }

        if (s.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = s[6..];
            if (string.IsNullOrEmpty(pattern) || clip.IsSensitive)
                return false;
            try
            {
                var rx = precompiledRegex ?? new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));
                return (!string.IsNullOrEmpty(clip.TextContent) && rx.IsMatch(clip.TextContent)) ||
                       (!string.IsNullOrEmpty(clip.OcrText) && rx.IsMatch(clip.OcrText));
            }
            catch
            {
                return false;
            }
        }

        if (s.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
        {
            var t = s[5..].Trim().ToLowerInvariant();
            return t switch
            {
                "image" or "img" => clip.ContentType == ClipContentType.Image,
                "text" => clip.ContentType == ClipContentType.Text,
                "url" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && IsHttpUrl(clip.TextContent),
                "json" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && IsValidJson(clip.TextContent),
                "color" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.TryConvertColor(clip.TextContent, out _, out _, out _),
                "jwt" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.TryDecodeJwt(clip.TextContent, out _, out _),
                "timestamp" or "epoch" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.TryParseUnixTimestamp(clip.TextContent, out _, out _),
                "cron" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.TryExplainCron(clip.TextContent, out _),
                "cidr" or "ip" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.TryInspectCidr(clip.TextContent, out _),
                "curl" => clip.ContentType == ClipContentType.Text && !clip.IsSensitive && DevToolsService.IsCurlCommand(clip.TextContent),
                _ => true
            };
        }

        return true;
    }

    private void OnFilterAllClick(object sender, RoutedEventArgs e) => SetFilter(ClipFilterMode.All);
    private void OnFilterTextClick(object sender, RoutedEventArgs e) => SetFilter(ClipFilterMode.Text);
    private void OnFilterImagesClick(object sender, RoutedEventArgs e) => SetFilter(ClipFilterMode.Images);

    private void SetFilter(ClipFilterMode mode)
    {
        if (_currentFilter == mode)
            return;

        _currentFilter = mode;
        FilterAllButton.Background = mode == ClipFilterMode.All ? ActiveFilterBrush : InactiveFilterBrush;
        FilterTextButton.Background = mode == ClipFilterMode.Text ? ActiveFilterBrush : InactiveFilterBrush;
        FilterImagesButton.Background = mode == ClipFilterMode.Images ? ActiveFilterBrush : InactiveFilterBrush;
        ApplyClipFilter();
    }

    private void ApplyClipFilter()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;

        var showWelcome = !_welcomeDismissed && _clips.Count == 0 && string.IsNullOrWhiteSpace(SearchBox?.Text);
        if (WelcomeCard is not null)
            WelcomeCard.Visibility = showWelcome ? Visibility.Visible : Visibility.Collapsed;

        IEnumerable<ClipItem> filtered = _currentFilter switch
        {
            ClipFilterMode.Text => _clips.Where(c => c.ContentType == ClipContentType.Text),
            ClipFilterMode.Images => _clips.Where(c => c.ContentType == ClipContentType.Image),
            _ => _clips
        };

        if (IsAdvancedSearchQuery(SearchBox?.Text))
        {
            var q = SearchBox!.Text;
            var trimmedQ = q.Trim();
            Regex? compiledRegex = null;
            if (trimmedQ.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                var pattern = trimmedQ[6..];
                if (string.IsNullOrEmpty(pattern))
                {
                    filtered = Enumerable.Empty<ClipItem>();
                }
                else
                {
                    try
                    {
                        compiledRegex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));
                        filtered = filtered.Where(c => MatchesAdvancedSearch(c, q, compiledRegex));
                    }
                    catch
                    {
                        filtered = Enumerable.Empty<ClipItem>();
                    }
                }
            }
            else
            {
                filtered = filtered.Where(c => MatchesAdvancedSearch(c, q));
            }
        }

        var rows = new List<ClipRow>();
        var pendingThumbnails = new List<(ClipRow Row, string Path)>();

        foreach (var clip in filtered)
        {
            ImageSource? cachedThumbnail = null;
            string? normalizedImagePath = null;
            if (!clip.IsSensitive &&
                clip.ContentType == ClipContentType.Image &&
                PasteHelper.TryNormalizeContainedImagePath(clip.ImagePath, out normalizedImagePath))
            {
                _thumbnailCache.TryGetValue(normalizedImagePath, out cachedThumbnail);
            }

            var row = ToRow(clip, cachedThumbnail);
            rows.Add(row);

            if (cachedThumbnail is null && normalizedImagePath is not null)
                pendingThumbnails.Add((row, normalizedImagePath));
        }

        ClipListBox.ItemsSource = rows;

        if (pendingThumbnails.Count > 0 && !_lifetimeCts.IsCancellationRequested)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _thumbnailCts = cts;
            _ = LoadThumbnailsAsync(pendingThumbnails, cts.Token);
        }
    }

    private async Task LoadThumbnailsAsync(List<(ClipRow Row, string Path)> pending, CancellationToken ct)
    {
        using var throttler = new SemaphoreSlim(MaxConcurrentThumbnailLoads, MaxConcurrentThumbnailLoads);
        var tasks = new List<Task>(pending.Count);

        foreach (var (row, path) in pending)
        {
            if (ct.IsCancellationRequested)
                break;

            tasks.Add(LoadSingleThumbnailAsync(row, path, throttler, ct));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Unexpected error loading thumbnails: {ex}");
        }
    }

    private async Task LoadSingleThumbnailAsync(
        ClipRow row,
        string normalizedPath,
        SemaphoreSlim throttler,
        CancellationToken ct)
    {
        var acquired = false;
        try
        {
            await throttler.WaitAsync(ct).ConfigureAwait(true);
            acquired = true;

            if (ct.IsCancellationRequested)
                return;

            if (_thumbnailCache.TryGetValue(normalizedPath, out var cached))
            {
                row.Thumbnail = cached;
                return;
            }

            var thumbnail = await PasteHelper.TryLoadThumbnailAsync(normalizedPath, cancellationToken: ct).ConfigureAwait(true);
            if (!ct.IsCancellationRequested && thumbnail is not null)
            {
                _thumbnailCache[normalizedPath] = thumbnail;
                row.Thumbnail = thumbnail;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Failed to load thumbnail for '{normalizedPath}': {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (acquired)
                throttler.Release();
        }
    }

    private void PruneThumbnailCache()
    {
        if (_thumbnailCache.Count <= MaxThumbnailCacheEntries)
            return;

        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clip in _clips)
        {
            if (clip.ContentType == ClipContentType.Image &&
                PasteHelper.TryNormalizeContainedImagePath(clip.ImagePath, out var path))
            {
                activePaths.Add(path);
            }
        }

        foreach (var key in _thumbnailCache.Keys.ToList())
        {
            if (!activePaths.Contains(key))
                _thumbnailCache.Remove(key);
        }
    }

    private static ClipRow ToRow(ClipItem clip, ImageSource? thumbnail = null)
    {
        var preview = PasteHelper.FormatClipPreview(clip);
        var color = clip.IsSensitive ? "#CE9178" : "#D4D4D4";
        var typeLabel = clip.ContentType switch
        {
            ClipContentType.Image => TryGetResource("Type_Image") ?? "Image",
            ClipContentType.Files => TryGetResource("Type_Files") ?? "Files",
            _ => clip.IsSensitive
                ? (TryGetResource("Type_Sensitive") ?? "Sensitive")
                : (TryGetResource("Type_Text") ?? "Text")
        };
        if (clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(clip.OcrText))
            typeLabel = $"{typeLabel} · [OCR]";
        if (clip.IsStarred)
            typeLabel = $"★ {typeLabel}";

        var (swatchBrush, swatchVisibility) = GetColorSwatch(clip);
        return new ClipRow(preview, typeLabel, color, clip, thumbnail, swatchBrush, swatchVisibility, clip.SourceApp);
    }

    private static (Brush? brush, Visibility visibility) GetColorSwatch(ClipItem clip)
    {
        if (clip.ContentType != ClipContentType.Text || clip.IsSensitive)
            return (null, Visibility.Collapsed);

        var text = clip.TextContent?.Trim();
        if (string.IsNullOrEmpty(text) || !HexColorRegex.IsMatch(text))
            return (null, Visibility.Collapsed);

        try
        {
            var color = (Color)ColorConverter.ConvertFromString(text)!;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return (brush, Visibility.Visible);
        }
        catch
        {
            return (null, Visibility.Collapsed);
        }
    }

    private async Task RefreshBoardsAsync(long? selectBoardId = null, CancellationToken cancellationToken = default)
    {
        if (_db is null)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        var boards = await _db.GetBoardsAsync(linkedCts.Token).ConfigureAwait(true);
        if (linkedCts.Token.IsCancellationRequested)
            return;

        BoardListBox.ItemsSource = boards;
        if (selectBoardId is long id)
        {
            var match = boards.FirstOrDefault(b => b.Id == id);
            if (match is not null)
                BoardListBox.SelectedItem = match;
        }
    }

    private async Task RefreshPinnedClipsAsync(long boardId)
    {
        if (_db is null)
            return;

        _pinnedCts?.Cancel();
        _pinnedCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _pinnedCts = cts;

        try
        {
            var clips = await _db.GetBoardClipsAsync(boardId, cts.Token).ConfigureAwait(true);
            if (cts.Token.IsCancellationRequested)
                return;

            PinnedClipListBox.ItemsSource = clips.Select(c => ToRow(c)).ToList();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to load pinned clips: {ex}");
        }
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchCts = cts;

        var search = SearchBox.Text;
        try
        {
            await Task.Delay(SearchDebounceMs, cts.Token).ConfigureAwait(true);
            await LoadClipsInternalAsync(search, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Search failed: {ex}");
        }
    }

    private void OnClipSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row)
        {
            PreviewPaneBorder.Visibility = Visibility.Collapsed;
            PreviewPaneImage.Source = null;
            PreviewPaneImage.Visibility = Visibility.Collapsed;
            PreviewPaneText.Text = string.Empty;
            PreviewPaneText.Visibility = Visibility.Collapsed;
            return;
        }

        PreviewPaneBorder.Visibility = Visibility.Visible;

        if (row.Clip.ContentType == ClipContentType.Image)
        {
            HideAllDevPreviewButtons();
            if (row.Clip.IsSensitive)
            {
                PreviewPaneImage.Source = null;
                PreviewPaneImage.Visibility = Visibility.Collapsed;
                PreviewPaneText.Text = TryGetResource("Clip_SensitiveMasked") ?? "[Sensitive content hidden]";
                PreviewPaneText.Visibility = Visibility.Visible;
                return;
            }

            var fullImg = LoadFullPreviewImage(row.Clip.ImagePath) ?? row.Thumbnail;
            PreviewPaneImage.Source = fullImg;
            PreviewPaneImage.Visibility = fullImg is not null ? Visibility.Visible : Visibility.Collapsed;
            InspectImageButton.Visibility = fullImg is not null ? Visibility.Visible : Visibility.Collapsed;
            CopyJpegButton.Visibility = fullImg is not null ? Visibility.Visible : Visibility.Collapsed;

            if (fullImg is BitmapSource bs &&
                PasteHelper.TryNormalizeContainedImagePath(row.Clip.ImagePath, out var normImgPath) &&
                System.IO.File.Exists(normImgPath))
            {
                var kb = new System.IO.FileInfo(normImgPath).Length / 1024.0;
                DevInfoText.Text = $"{bs.PixelWidth}×{bs.PixelHeight} px · {kb:F1} KB";
                DevInfoBanner.Visibility = Visibility.Visible;
            }

            var ocr = row.Clip.OcrText;
            PreviewPaneText.Text = string.IsNullOrWhiteSpace(ocr) ? string.Empty : ocr;
            PreviewPaneText.Visibility = string.IsNullOrWhiteSpace(ocr) ? Visibility.Collapsed : Visibility.Visible;
            var hasOcr = !string.IsNullOrWhiteSpace(ocr);
            CopyOcrButton.Visibility = hasOcr ? Visibility.Visible : Visibility.Collapsed;
            JoinOcrButton.Visibility = hasOcr ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            PreviewPaneImage.Source = null;
            PreviewPaneImage.Visibility = Visibility.Collapsed;
            HideAllDevPreviewButtons();

            if (!row.Clip.IsSensitive && row.Clip.ContentType == ClipContentType.Text)
            {
                var txt = row.Clip.TextContent;
                OpenUrlButton.Visibility = IsHttpUrl(txt) ? Visibility.Visible : Visibility.Collapsed;
                CleanUrlButton.Visibility = DevToolsService.TryCleanTrackingUrl(txt, out _) ? Visibility.Visible : Visibility.Collapsed;
                FormatJsonButton.Visibility = IsValidJson(txt) ? Visibility.Visible : Visibility.Collapsed;

                if (DevToolsService.TryDecodeJwt(txt, out _, out var jwtExp))
                {
                    DecodeJwtButton.Visibility = Visibility.Visible;
                    if (!string.IsNullOrEmpty(jwtExp))
                    {
                        DevInfoText.Text = $"JWT: {jwtExp}";
                        DevInfoBanner.Visibility = Visibility.Visible;
                    }
                }
                else if (DevToolsService.TryParseUnixTimestamp(txt, out var localDt, out var iso))
                {
                    CopyIsoTimeButton.Visibility = Visibility.Visible;
                    DevInfoText.Text = $"Local: {localDt:yyyy-MM-dd HH:mm:ss}\nUTC: {iso}";
                    DevInfoBanner.Visibility = Visibility.Visible;
                }
                else if (DevToolsService.IsLocalWindowsPath(txt))
                {
                    OpenPathButton.Visibility = Visibility.Visible;
                    CopyWslPathButton.Visibility = Visibility.Visible;
                }
                else if (DevToolsService.TryConvertColor(txt, out var hex, out var rgb, out var hsl))
                {
                    CopyColorAltButton.Visibility = Visibility.Visible;
                    DevInfoText.Text = $"{hex}\n{rgb}\n{hsl}";
                    DevInfoBanner.Visibility = Visibility.Visible;
                }
                else if (DevToolsService.TryInspectCidr(txt, out var cidrInfo))
                {
                    DevInfoText.Text = cidrInfo;
                    DevInfoBanner.Visibility = Visibility.Visible;
                }
                else if (DevToolsService.TryExplainCron(txt, out var cronInfo))
                {
                    DevInfoText.Text = $"Cron: {cronInfo}";
                    DevInfoBanner.Visibility = Visibility.Visible;
                }
                else if (DevToolsService.IsCurlCommand(txt))
                {
                    CurlToFetchButton.Visibility = Visibility.Visible;
                    CurlToCSharpButton.Visibility = Visibility.Visible;
                }
            }

            PreviewPaneText.Text = row.Clip.IsSensitive
                ? (TryGetResource("Clip_SensitiveMasked") ?? "[Sensitive content hidden]")
                : (row.Clip.TextContent ?? string.Empty);
            PreviewPaneText.Visibility = Visibility.Visible;
        }
    }

    private void HideAllDevPreviewButtons()
    {
        OpenUrlButton.Visibility = Visibility.Collapsed;
        CleanUrlButton.Visibility = Visibility.Collapsed;
        FormatJsonButton.Visibility = Visibility.Collapsed;
        DecodeJwtButton.Visibility = Visibility.Collapsed;
        CopyIsoTimeButton.Visibility = Visibility.Collapsed;
        OpenPathButton.Visibility = Visibility.Collapsed;
        CopyWslPathButton.Visibility = Visibility.Collapsed;
        CopyColorAltButton.Visibility = Visibility.Collapsed;
        CurlToFetchButton.Visibility = Visibility.Collapsed;
        CurlToCSharpButton.Visibility = Visibility.Collapsed;
        CopyOcrButton.Visibility = Visibility.Collapsed;
        JoinOcrButton.Visibility = Visibility.Collapsed;
        InspectImageButton.Visibility = Visibility.Collapsed;
        CopyJpegButton.Visibility = Visibility.Collapsed;
        DevInfoBanner.Visibility = Visibility.Collapsed;
    }

    private void OnPreviewImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            OnInspectImageClick(sender, e);
    }

    private async void OnInspectImageClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive || row.Clip.ContentType != ClipContentType.Image)
            return;

        System.Windows.Media.Imaging.BitmapImage? img;
        try
        {
            img = await PasteHelper.TryLoadClipboardImageAsync(row.Clip.ImagePath, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (img is not null)
        {
            var meta = DevInfoBanner.Visibility == Visibility.Visible ? DevInfoText.Text : null;
            new Views.ImageLightboxWindow(img, meta, editedBmp => SaveEditedImageToVault(editedBmp))
            {
                Owner = this
            }.ShowDialog();
        }
    }

    private void SaveEditedImageToVault(BitmapSource editedBmp)
    {
        if (_db is null)
            return;

        try
        {
            System.IO.Directory.CreateDirectory(ClipboardMonitorService.ImageDirectory);
            var fileName = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}.png";
            var filePath = System.IO.Path.Combine(ClipboardMonitorService.ImageDirectory, fileName);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(editedBmp));
            using (var fs = new System.IO.FileStream(filePath, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None))
                encoder.Save(fs);

            PasteHelper.ProtectImageFileInPlace(filePath);

            var item = new ClipItem
            {
                ContentType = ClipContentType.Image,
                ImagePath = filePath,
                CreatedAt = DateTime.UtcNow
            };
            item.Id = _db.InsertClip(item);
            if (Application.Current is App app)
                app.EnqueueOcr(item);
            _ = RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to save edited image: {ex}");
        }
    }

    private void OnExportImageOcrClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;

        var imageClips = ClipListBox.SelectedItems
            .OfType<ClipRow>()
            .Select(r => r.Clip)
            .Where(c => !c.IsSensitive && c.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(c.ImagePath))
            .ToList();

        if (imageClips.Count == 0)
        {
            Views.ToastWindow.ShowToast("Select 1 or more non-sensitive image clips to export.");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Self-contained HTML (*.html)|*.html|Markdown (*.md)|*.md",
            FileName = $"smartclipvault-images-{DateTime.Now:yyyyMMdd-HHmm}.html"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            if (dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                StorageService.ExportImagesToMarkdownFile(imageClips, dlg.FileName);
            else
                StorageService.ExportImagesToHtmlFile(imageClips, dlg.FileName, ClipboardMonitorService.ImageDirectory);

            Views.ToastWindow.ShowToast($"Exported {imageClips.Count} image(s) with OCR!");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to export images: {ex}");
            Views.ToastWindow.ShowToast("Failed to export images.");
        }
    }

    private async void OnCopyJpegClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive || row.Clip.ContentType != ClipContentType.Image)
            return;

        System.Windows.Media.Imaging.BitmapImage? img;
        try
        {
            img = await PasteHelper.TryLoadClipboardImageAsync(row.Clip.ImagePath, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (img is null)
            return;

        try
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(img));
            using var ms = new System.IO.MemoryStream();
            encoder.Save(ms);
            var kb = ms.Length / 1024.0;
            ms.Position = 0;

            var jpegBmp = new BitmapImage();
            jpegBmp.BeginInit();
            jpegBmp.CacheOption = BitmapCacheOption.OnLoad;
            jpegBmp.StreamSource = ms;
            jpegBmp.EndInit();
            jpegBmp.Freeze();

            if (PasteHelper.TrySetClipboardImage(jpegBmp))
                Views.ToastWindow.ShowToast($"Copied JPEG-compressed image (~{kb:F1} KB)!");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to encode JPEG clipboard image: {ex}");
            Views.ToastWindow.ShowToast("Failed to copy JPEG image.");
        }
    }

    private void OnCopyOcrClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive || string.IsNullOrWhiteSpace(row.Clip.OcrText))
            return;
        if (PasteHelper.TrySetClipboardText(row.Clip.OcrText))
            Views.ToastWindow.ShowToast("Copied OCR text!");
    }

    private void OnJoinOcrClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive || string.IsNullOrWhiteSpace(row.Clip.OcrText))
            return;
        var joined = OcrService.JoinOcrLines(row.Clip.OcrText);
        PreviewPaneText.Text = joined;
        if (PasteHelper.TrySetClipboardText(joined))
            Views.ToastWindow.ShowToast("Copied joined OCR text!");
    }

    private void OnCurlToFetchClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryConvertCurlToFetch(row.Clip.TextContent, out var code))
        {
            PreviewPaneText.Text = code;
            if (PasteHelper.TrySetClipboardText(code))
                Views.ToastWindow.ShowToast("Copied fetch() snippet!");
        }
    }

    private void OnCurlToCSharpClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryConvertCurlToCSharp(row.Clip.TextContent, out var code))
        {
            PreviewPaneText.Text = code;
            if (PasteHelper.TrySetClipboardText(code))
                Views.ToastWindow.ShowToast("Copied C# HttpClient snippet!");
        }
    }

    private void OnCleanUrlClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryCleanTrackingUrl(row.Clip.TextContent, out var cleaned) &&
            PasteHelper.TrySetClipboardText(cleaned))
        {
            PreviewPaneText.Text = cleaned;
            Views.ToastWindow.ShowToast("Copied cleaned URL!");
        }
    }

    private void OnDecodeJwtClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryDecodeJwt(row.Clip.TextContent, out var decoded, out _))
        {
            PreviewPaneText.Text = decoded;
            if (PasteHelper.TrySetClipboardText(decoded))
                Views.ToastWindow.ShowToast("Decoded JWT copied!");
        }
    }

    private void OnCopyIsoTimeClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryParseUnixTimestamp(row.Clip.TextContent, out _, out var iso) &&
            PasteHelper.TrySetClipboardText(iso))
        {
            Views.ToastWindow.ShowToast($"Copied {iso}");
        }
    }

    private void OnOpenPathClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.IsLocalWindowsPath(row.Clip.TextContent))
        {
            var path = row.Clip.TextContent!.Trim().Trim('"');
            try
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                if (System.IO.Directory.Exists(path))
                    psi.ArgumentList.Add(path);
                else
                    psi.ArgumentList.Add($"/select,{path}");
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Failed to open path: {ex.Message}");
                Views.ToastWindow.ShowToast("Could not open path in Explorer.");
            }
        }
    }

    private void OnCopyWslPathClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (!string.IsNullOrWhiteSpace(row.Clip.TextContent))
        {
            var wsl = DevToolsService.ToWslPath(row.Clip.TextContent);
            if (PasteHelper.TrySetClipboardText(wsl))
                Views.ToastWindow.ShowToast($"Copied {wsl}");
        }
    }

    private void OnCopyColorAltClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (DevToolsService.TryConvertColor(row.Clip.TextContent, out var hex, out var rgb, out var hsl))
        {
            var outText = row.Clip.TextContent!.Trim().StartsWith('#') ? rgb : hex;
            if (PasteHelper.TrySetClipboardText($"{outText} | {hsl}"))
                Views.ToastWindow.ShowToast($"Copied {outText}");
        }
    }

    private static bool IsHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static bool IsValidJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        if (!(trimmed.StartsWith('{') || trimmed.StartsWith('[')))
            return false;
        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(trimmed);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private void OnSeqQueueAddClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive ||
            row.Clip.ContentType != ClipContentType.Text || string.IsNullOrEmpty(row.Clip.TextContent))
            return;
        (Application.Current as App)?.EnqueueSequentialClip(row.Clip);
    }

    private void OnPasteAsPlainTextClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (!string.IsNullOrEmpty(row.Clip.TextContent))
        {
            var latestText = _clips
                .FirstOrDefault(c => c.ContentType == ClipContentType.Text &&
                                     !c.IsSensitive &&
                                     !string.IsNullOrEmpty(c.TextContent) &&
                                     c.Id != row.Clip.Id)
                ?.TextContent;
            var expanded = Views.PromptVariablesWindow.PromptAndExpand(this, row.Clip.TextContent, latestText);
            if (expanded is null)
                return;
            if (PasteHelper.TrySetClipboardText(expanded))
                Views.ToastWindow.ShowToast("Copied plain text!");
        }
    }

    private void OnShowQrCodeClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (string.IsNullOrWhiteSpace(row.Clip.TextContent))
            return;
        var qr = QrCodeService.Generate(row.Clip.TextContent.Trim());
        if (qr is null)
        {
            Views.ToastWindow.ShowToast("Text too long for QR Code");
            return;
        }
        PreviewPaneBorder.Visibility = Visibility.Visible;
        PreviewPaneImage.Source = qr;
        PreviewPaneImage.Visibility = Visibility.Visible;
        Views.ToastWindow.ShowToast("QR Code generated!");
    }

    private void OnOpenUrlClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (IsHttpUrl(row.Clip.TextContent))
        {
            try
            {
                var uri = new Uri(row.Clip.TextContent!.Trim(), UriKind.Absolute);
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Failed to open URL: {ex.Message}");
                Views.ToastWindow.ShowToast("Could not open URL.");
            }
        }
    }

    private void OnFormatJsonClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;
        if (!string.IsNullOrEmpty(row.Clip.TextContent) &&
            PasteHelper.TrySetClipboardText(TextTransformService.JsonPretty(row.Clip.TextContent)))
        {
            Views.ToastWindow.ShowToast("JSON Formatted & Copied!");
        }
    }

    private static System.Windows.Media.Imaging.BitmapImage? LoadFullPreviewImage(string? imagePath)
    {
        if (!PasteHelper.TryValidateImagePath(imagePath, out var validatedPath))
            return null;

        return PasteHelper.LoadBitmapFromValidatedPath(validatedPath, targetPixelSize: null, maxDecodedDimension: null);
    }

    private async void OnClipDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsClickOnListBoxItem(ClipListBox, e.OriginalSource))
            return;

        if (ClipListBox.SelectedItem is ClipRow row)
            await SafeCopyToClipboardAsync(row.Clip).ConfigureAwait(true);
    }

    private async void OnCopyClipClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ClipRow row)
            await SafeCopyToClipboardAsync(row.Clip).ConfigureAwait(true);
    }

    private async void OnPinClipClick(object sender, RoutedEventArgs e)
    {
        if (_db is null)
            return;
        if (sender is not Button btn || btn.Tag is not ClipRow row)
            return;
        if (BoardListBox.SelectedItem is not BoardItem board)
        {
            MessageBox.Show(this,
                TryGetResource("Dlg_SelectBoardFirst") ?? "Select or create a board first.",
                "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _db.PinClipToBoardAsync(row.Clip.Id, board.Id, _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
            (Application.Current as App)?.RefreshQuickPasteIfVisible();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to pin clip: {ex}");
        }
    }

    private async void OnBoardSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePinnedLabel();
        if (BoardListBox.SelectedItem is BoardItem board)
        {
            await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
        }
        else
        {
            _pinnedCts?.Cancel();
            _pinnedCts?.Dispose();
            _pinnedCts = null;
            PinnedClipListBox.ItemsSource = null;
        }
    }

    private void OnMainWindowActivated(object? sender, EventArgs e)
    {
        PrivacyOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnMainWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isLocked || OwnedWindows.Count > 0)
            return;

        if (Application.Current is App app && app.ShouldBlurOnFocusLoss())
            PrivacyOverlay.Visibility = Visibility.Visible;
    }

    private void OnPrivacyOverlayClick(object sender, MouseButtonEventArgs e)
    {
        Activate();
        PrivacyOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnAppIncognitoChanged(object? sender, bool isIncognito)
        => Dispatcher.BeginInvoke(() => UpdateIncognitoButton(isIncognito));

    private void UpdateIncognitoButton(bool isIncognito)
    {
        IncognitoButton.Content = isIncognito ? "🕶 PAUSED (15m)" : "🕶 Incognito";
        IncognitoButton.Background = isIncognito
            ? CreateFrozenBrush(0x8E, 0x2D, 0x2D)
            : InactiveFilterBrush;
    }

    private void OnIncognitoClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            var next = !app.IsIncognito;
            app.SetIncognito(next, 15);
            Views.ToastWindow.ShowToast(next
                ? "Incognito ON: capture paused for 15m."
                : "Incognito OFF: capture resumed.");
        }
    }

    private void OnLanguageChanged(object? sender, string langCode)
    {
        UpdatePinnedLabel();
        ApplyClipFilter();
    }

    private void UpdatePinnedLabel()
    {
        if (BoardListBox.SelectedItem is BoardItem board)
        {
            var pinnedBase = TryGetResource("Main_PinnedClips") ?? "Pinned Clips";
            PinnedLabel.Text = $"{pinnedBase} — {board.Name}";
        }
        else
        {
            PinnedLabel.SetResourceReference(TextBlock.TextProperty, "Main_PinnedClips");
        }
    }

    private async void OnPinnedClipDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsClickOnListBoxItem(PinnedClipListBox, e.OriginalSource))
            return;

        if (PinnedClipListBox.SelectedItem is ClipRow row)
            await SafeCopyToClipboardAsync(row.Clip).ConfigureAwait(true);
    }

    private async void OnCreateBoardClick(object sender, RoutedEventArgs e)
    {
        if (_db is null)
            return;

        var name = PromptInput(
            TryGetResource("Dlg_BoardNameLabel") ?? "Board name:",
            TryGetResource("Dlg_NewBoardTitle") ?? "New Board",
            this);
        if (string.IsNullOrWhiteSpace(name))
            return;

        try
        {
            var id = await _db.CreateBoardAsync(name.Trim(), _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshBoardsAsync(id, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to create board: {ex}");
        }
    }

    private static bool IsClickOnListBoxItem(ListBox listBox, object? originalSource)
        => originalSource is DependencyObject dep &&
           ItemsControl.ContainerFromElement(listBox, dep) is ListBoxItem;

    private static string? PromptInput(string label, string title, Window owner)
    {
        var dlg = new Window
        {
            Title = title,
            Owner = owner,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26))
        };

        var sp = new StackPanel { Margin = new Thickness(12) };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = Brushes.LightGray,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var tb = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = Brushes.LightGray,
            CaretBrush = Brushes.LightGray,
            Padding = new Thickness(4)
        };
        sp.Children.Add(tb);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var cancelBtn = new Button
        {
            Content = TryGetResource("Dlg_Cancel") ?? "Cancel",
            IsCancel = true,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(0, 0, 6, 0)
        };
        var okBtn = new Button
        {
            Content = TryGetResource("Dlg_OK") ?? "OK",
            IsDefault = true,
            Padding = new Thickness(16, 4, 16, 4)
        };

        void OnOkClick(object s, RoutedEventArgs args) => dlg.DialogResult = true;
        void OnLoaded(object s, RoutedEventArgs args) => tb.Focus();

        okBtn.Click += OnOkClick;
        dlg.Loaded += OnLoaded;

        buttonPanel.Children.Add(cancelBtn);
        buttonPanel.Children.Add(okBtn);
        sp.Children.Add(buttonPanel);
        dlg.Content = sp;

        try
        {
            return dlg.ShowDialog() == true ? tb.Text : null;
        }
        finally
        {
            okBtn.Click -= OnOkClick;
            dlg.Loaded -= OnLoaded;
        }
    }

    private static readonly (string Title, string Content)[] BuiltInPromptPresets =
    [
        ("Summarize", "Summarize the following in {{select:Format=3 bullet points|1 short paragraph|executive summary}} ({{select:Language=Vietnamese|English}}):\n\n{{clip}}"),
        ("Translate", "Translate the following to {{select:Target Language=Vietnamese|English|Japanese}} with a {{select:Tone=Natural|Formal|Concise}} tone:\n\n{{clip}}"),
        ("Code Review", "Review this {{input:Language=C#}} code for bugs, security issues, and performance. Focus on {{input:Focus=correctness & edge cases}}:\n\n{{clip}}"),
        ("Rewrite / Email", "Rewrite the text below to be {{select:Tone=Professional|Friendly|Direct}} for {{input:Audience=a coworker}}:\n\n{{clip}}")
    ];

    private async Task RefreshSavedPromptsAsync(long? selectPromptId = null, CancellationToken cancellationToken = default)
    {
        var saved = _db is not null
            ? await _db.GetSavedPromptsAsync(cancellationToken).ConfigureAwait(true)
            : new List<SavedPrompt>();

        if (cancellationToken.IsCancellationRequested)
            return;

        TemplatePresetCombo.Items.Clear();
        ComboBoxItem? toSelect = null;

        foreach (var p in saved)
        {
            var pinPrefix = p.IsPinned ? "📌 " : "★ ";
            var triggerSuffix = string.IsNullOrWhiteSpace(p.Trigger) ? string.Empty : $" [{p.Trigger}]";
            var tagsSuffix = string.IsNullOrWhiteSpace(p.Tags) ? string.Empty : $" {p.Tags}";
            var item = new ComboBoxItem
            {
                Content = $"{pinPrefix}{p.Title}{triggerSuffix}{tagsSuffix}",
                Tag = p
            };
            TemplatePresetCombo.Items.Add(item);
            if (selectPromptId is long id && p.Id == id)
                toSelect = item;
        }

        if (saved.Count > 0)
            TemplatePresetCombo.Items.Add(new Separator());

        foreach (var (title, content) in BuiltInPromptPresets)
        {
            TemplatePresetCombo.Items.Add(new ComboBoxItem
            {
                Content = title,
                Tag = content
            });
        }

        if (toSelect is not null)
            TemplatePresetCombo.SelectedItem = toSelect;
        else
        {
            DeletePromptButton.Visibility = Visibility.Collapsed;
            PromptHistoryButton.Visibility = Visibility.Collapsed;
            PinPromptButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTemplatePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TemplatePresetCombo.SelectedItem is ComboBoxItem item)
        {
            if (item.Tag is SavedPrompt saved)
            {
                TemplateBox.Text = saved.Content;
                DeletePromptButton.Visibility = Visibility.Visible;
                PromptHistoryButton.Visibility = Visibility.Visible;
                PinPromptButton.Visibility = Visibility.Visible;
                return;
            }
            if (item.Tag is string preset)
            {
                TemplateBox.Text = preset;
            }
        }
        DeletePromptButton.Visibility = Visibility.Collapsed;
        PromptHistoryButton.Visibility = Visibility.Collapsed;
        PinPromptButton.Visibility = Visibility.Collapsed;
    }

    private async void OnTogglePinSavedPromptClick(object sender, RoutedEventArgs e)
    {
        if (_db is null ||
            TemplatePresetCombo.SelectedItem is not ComboBoxItem item ||
            item.Tag is not SavedPrompt saved)
        {
            return;
        }

        var nextPinned = !saved.IsPinned;
        await _db.SetSavedPromptPinnedAsync(saved.Id, nextPinned, _lifetimeCts.Token).ConfigureAwait(true);
        await RefreshSavedPromptsAsync(saved.Id, _lifetimeCts.Token).ConfigureAwait(true);
        Views.ToastWindow.ShowToast(nextPinned ? $"Pinned '{saved.Title}'" : $"Unpinned '{saved.Title}'");
    }

    private async void OnPromptHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_db is null ||
            TemplatePresetCombo.SelectedItem is not ComboBoxItem item ||
            item.Tag is not SavedPrompt saved)
        {
            return;
        }

        var versions = await _db.GetPromptVersionsAsync(saved.Id, _lifetimeCts.Token).ConfigureAwait(true);
        if (versions.Count == 0)
        {
            Views.ToastWindow.ShowToast("No previous versions saved yet.");
            return;
        }

        var picker = new Window
        {
            Title = $"Version History — {saved.Title}",
            Width = 480,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4))
        };

        var root = new DockPanel { Margin = new Thickness(12) };
        var restoreBtn = new Button
        {
            Content = "Restore Selected",
            Style = (Style)FindResource("DarkButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            IsDefault = true
        };
        DockPanel.SetDock(restoreBtn, Dock.Bottom);
        root.Children.Add(restoreBtn);

        var list = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A))
        };
        foreach (var v in versions)
        {
            var preview = v.Content.ReplaceLineEndings(" ").Trim();
            if (preview.Length > 70) preview = preview[..67] + "...";
            list.Items.Add(new ListBoxItem
            {
                Content = $"[{v.SavedAt.ToLocalTime():MM-dd HH:mm}]  {preview}",
                Tag = v
            });
        }
        if (list.Items.Count > 0)
            list.SelectedIndex = 0;

        restoreBtn.Click += (_, _) => picker.DialogResult = true;
        list.MouseDoubleClick += (_, _) => picker.DialogResult = true;
        root.Children.Add(list);
        picker.Content = root;

        if (picker.ShowDialog() == true &&
            list.SelectedItem is ListBoxItem { Tag: SavedPromptVersion chosen })
        {
            if (await _db.RestorePromptVersionAsync(saved.Id, chosen.Id, _lifetimeCts.Token).ConfigureAwait(true))
            {
                await RefreshSavedPromptsAsync(saved.Id, _lifetimeCts.Token).ConfigureAwait(true);
                TemplateBox.Text = chosen.Content;
                Views.ToastWindow.ShowToast("Restored prompt version.");
            }
        }
    }

    private static readonly string[] AutocompleteTokens =
    [
        "{{clip}}",
        "{{clip:1}}",
        "{{clip:2}}",
        "{{starred}}",
        "{{clip|redact}}",
        "{{clip|trim}}",
        "{{clip|lines:20}}",
        "{{clip|json_pretty}}",
        "{{clip|codeblock:csharp}}",
        "{{clip|line_numbers}}",
        "{{clip|quote}}",
        "{{last_output}}",
        "{{input:Name=Default}}",
        "{{input!:RequiredName}}",
        "{{multiline:Details}}",
        "{{select:Tone=Formal|Casual|Concise}}",
        "{{#if clip}}...{{/if}}",
        "{{include:PromptName}}",
        "{{board:BoardName}}",
        "{{date}}",
        "{{time}}",
        "{{datetime}}",
        "{{uuid}}"
    ];

    private int _autocompleteStartIndex = -1;

    private void OnTemplateBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        var caret = TemplateBox.CaretIndex;
        var text = TemplateBox.Text;
        if (caret < 2 || caret > text.Length)
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        var openIdx = text.LastIndexOf("{{", caret - 1, StringComparison.Ordinal);
        if (openIdx < 0)
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        var closeIdx = text.IndexOf("}}", openIdx, StringComparison.Ordinal);
        if (closeIdx >= 0 && closeIdx < caret)
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        var prefix = text[openIdx..caret];
        if (prefix.Contains('\n') || prefix.Contains('\r'))
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        var matches = AutocompleteTokens
            .Where(t => t.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        _autocompleteStartIndex = openIdx;
        TemplateAutocompleteList.ItemsSource = matches;
        TemplateAutocompleteList.SelectedIndex = 0;
        TemplateAutocompletePopup.IsOpen = true;
    }

    private void OnTemplateBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!TemplateAutocompletePopup.IsOpen)
            return;

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (TemplateAutocompleteList.SelectedIndex < TemplateAutocompleteList.Items.Count - 1)
                TemplateAutocompleteList.SelectedIndex++;
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            if (TemplateAutocompleteList.SelectedIndex > 0)
                TemplateAutocompleteList.SelectedIndex--;
        }
        else if (e.Key == Key.Tab || e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitAutocompleteSelection();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TemplateAutocompletePopup.IsOpen = false;
        }
    }

    private void OnAutocompleteListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Tab)
        {
            e.Handled = true;
            CommitAutocompleteSelection();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TemplateAutocompletePopup.IsOpen = false;
            TemplateBox.Focus();
        }
    }

    private void OnAutocompleteDoubleClick(object sender, MouseButtonEventArgs e)
    {
        CommitAutocompleteSelection();
    }

    private void CommitAutocompleteSelection()
    {
        if (TemplateAutocompleteList.SelectedItem is not string token || _autocompleteStartIndex < 0)
        {
            TemplateAutocompletePopup.IsOpen = false;
            return;
        }

        var caret = TemplateBox.CaretIndex;
        var text = TemplateBox.Text;
        if (_autocompleteStartIndex <= caret && caret <= text.Length)
        {
            TemplateBox.Text = text[.._autocompleteStartIndex] + token + text[caret..];
            TemplateBox.CaretIndex = _autocompleteStartIndex + token.Length;
        }

        TemplateAutocompletePopup.IsOpen = false;
        TemplateBox.Focus();
    }

    private async void OnSavePromptClick(object sender, RoutedEventArgs e)
    {
        if (_db is null)
            return;

        var content = TemplateBox.Text;
        if (string.IsNullOrWhiteSpace(content))
        {
            MessageBox.Show(this,
                TryGetResource("Dlg_TemplateEmpty") ?? "Template is empty.",
                "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var name = PromptInput(
            TryGetResource("Dlg_SavePromptLabel") ?? "Prompt name:",
            TryGetResource("Dlg_SavePromptTitle") ?? "Save Prompt",
            this);
        if (string.IsNullOrWhiteSpace(name))
            return;

        var trigger = PromptInput(
            TryGetResource("Dlg_SavePromptTriggerLabel") ?? "Quick trigger (optional, e.g. /rev):",
            TryGetResource("Dlg_SavePromptTitle") ?? "Save Prompt",
            this);

        var tags = PromptInput(
            TryGetResource("Dlg_SavePromptTagsLabel") ?? "Tags (optional, e.g. #code #review):",
            TryGetResource("Dlg_SavePromptTitle") ?? "Save Prompt",
            this);

        var saved = await _db.SavePromptAsync(name, content, trigger, tags, cancellationToken: _lifetimeCts.Token).ConfigureAwait(true);
        await RefreshSavedPromptsAsync(saved.Id, _lifetimeCts.Token).ConfigureAwait(true);
        Views.ToastWindow.ShowToast($"Saved prompt: {saved.Title}");
    }

    private async void OnExportPromptsClick(object sender, RoutedEventArgs e)
    {
        if (_db is null)
            return;

        var saved = await _db.GetSavedPromptsAsync(_lifetimeCts.Token).ConfigureAwait(true);
        if (saved.Count == 0)
        {
            Views.ToastWindow.ShowToast("No saved prompts to export.");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON Files (*.json)|*.json|Markdown Files (*.md)|*.md",
            FileName = $"smartclipvault-prompts-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            if (dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                PromptLibraryService.ExportToMarkdownFile(dlg.FileName, saved);
            else
                PromptLibraryService.ExportToFile(dlg.FileName, saved);

            Views.ToastWindow.ShowToast($"Exported {saved.Count} prompt(s).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnPromptManagerClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null)
            return;

        var mgr = new Views.PromptManagerWindow(_db) { Owner = this };
        mgr.ShowDialog();
        if (mgr.Changed)
            await RefreshSavedPromptsAsync(cancellationToken: _lifetimeCts.Token).ConfigureAwait(true);
    }

    private async void OnImportPromptsClick(object sender, RoutedEventArgs e)
    {
        if (_db is null)
            return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Prompt Files (*.json;*.md)|*.json;*.md|JSON Files (*.json)|*.json|Markdown Files (*.md)|*.md"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var imported = dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? PromptLibraryService.ImportFromMarkdownFile(dlg.FileName)
                : PromptLibraryService.ImportFromFile(dlg.FileName);
            foreach (var p in imported)
                await _db.SavePromptAsync(p.Title, p.Content, p.Trigger, p.Tags, p.IsPinned, _lifetimeCts.Token).ConfigureAwait(true);

            await RefreshSavedPromptsAsync(cancellationToken: _lifetimeCts.Token).ConfigureAwait(true);
            Views.ToastWindow.ShowToast($"Imported {imported.Count} prompt(s).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnDeleteSavedPromptClick(object sender, RoutedEventArgs e)
    {
        if (_db is null ||
            TemplatePresetCombo.SelectedItem is not ComboBoxItem item ||
            item.Tag is not SavedPrompt saved)
        {
            return;
        }

        await _db.DeleteSavedPromptAsync(saved.Id, _lifetimeCts.Token).ConfigureAwait(true);
        await RefreshSavedPromptsAsync(cancellationToken: _lifetimeCts.Token).ConfigureAwait(true);
    }

    private async void OnRunTemplateClick(object sender, RoutedEventArgs e)
    {
        var template = TemplateBox.Text;
        if (string.IsNullOrWhiteSpace(template))
        {
            MessageBox.Show(this,
                TryGetResource("Dlg_TemplateEmpty") ?? "Template is empty.",
                "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Func<string, string?>? includeResolver = _db is null ? null : _db.ResolveSavedPromptContent;
            Func<string, string?>? boardResolver = _db is null ? null : _db.ResolveBoardContextText;
            Func<int, string?>? indexedClipResolver = _db is null ? null : _db.ResolveClipAtIndex;
            Func<string?>? starredResolver = _db is null ? null : _db.ResolveStarredClipsText;

            string? latestText = null;
            if (PlaceholderService.RequiresClip(template, includeResolver))
            {
                var recent = _db is not null
                    ? await _db.GetRecentClipsAsync(null, 50, _lifetimeCts.Token).ConfigureAwait(true)
                    : _clips;

                latestText = recent
                    .FirstOrDefault(c => c.ContentType == ClipContentType.Text &&
                                         !c.IsSensitive &&
                                         !string.IsNullOrEmpty(c.TextContent))
                    ?.TextContent;

                if (latestText is null)
                {
                    MessageBox.Show(this,
                        TryGetResource("Dlg_TemplateNoClip") ?? "No non-sensitive text clip is available to substitute for {{clip}}.",
                        "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }

            var warnings = PlaceholderService.ValidateTemplate(template, includeResolver, boardResolver);
            if (warnings.Count > 0 && !PlaceholderService.HasInteractiveVariables(template, includeResolver))
                Views.ToastWindow.ShowToast(warnings[0]);

            var result = Views.PromptVariablesWindow.PromptAndExpand(
                this, template, latestText, out var chainRequested,
                includeResolver, boardResolver, indexedClipResolver, starredResolver);
            if (result is null)
                return;

            if (string.IsNullOrEmpty(result))
            {
                MessageBox.Show(this,
                    TryGetResource("Dlg_TemplateEmptyOutput") ?? "Template produced empty output.",
                    "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (PasteHelper.TrySetClipboardText(result))
            {
                PlaceholderService.SetLastOutput(result);
                if (_db is not null &&
                    TemplatePresetCombo.SelectedItem is ComboBoxItem selItem &&
                    selItem.Tag is SavedPrompt usedPrompt)
                {
                    await _db.IncrementSavedPromptUseCountAsync(usedPrompt.Id, _lifetimeCts.Token).ConfigureAwait(true);
                }

                if (chainRequested)
                {
                    await RunChainedNextPromptAsync().ConfigureAwait(true);
                    return;
                }

                MessageBox.Show(this,
                    TryGetResource("Dlg_TemplateCopied") ?? "Template applied and copied to clipboard.",
                    "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(this,
                    TryGetResource("Dlg_ClipboardUnavailable") ?? "Unable to access the clipboard right now. Please try again.",
                    "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to run template: {ex}");
        }
    }

    private async void OnAskLocalAiClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;

        var template = TemplateBox.Text;
        if (string.IsNullOrWhiteSpace(template))
        {
            Views.ToastWindow.ShowToast("Template is empty.");
            return;
        }

        Func<string, string?>? includeResolver = _db is null ? null : _db.ResolveSavedPromptContent;
        Func<string, string?>? boardResolver = _db is null ? null : _db.ResolveBoardContextText;
        Func<int, string?>? indexedClipResolver = _db is null ? null : _db.ResolveClipAtIndex;
        Func<string?>? starredResolver = _db is null ? null : _db.ResolveStarredClipsText;

        string? latestText = null;
        if (PlaceholderService.RequiresClip(template, includeResolver))
        {
            var recent = _db is not null
                ? await _db.GetRecentClipsAsync(null, 50, _lifetimeCts.Token).ConfigureAwait(true)
                : _clips;

            latestText = recent
                .FirstOrDefault(c => c.ContentType == ClipContentType.Text &&
                                     !c.IsSensitive &&
                                     !string.IsNullOrEmpty(c.TextContent))
                ?.TextContent;
        }

        var expanded = Views.PromptVariablesWindow.PromptAndExpand(
            this, template, latestText, out _,
            includeResolver, boardResolver, indexedClipResolver, starredResolver);

        if (string.IsNullOrWhiteSpace(expanded))
            return;

        (Application.Current as App)?.ShowLocalAiWindow(this, expanded);
    }

    private void OnContextAskLocalAiClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;

        var raw = !string.IsNullOrWhiteSpace(row.Clip.TextContent)
            ? row.Clip.TextContent
            : row.Clip.OcrText;
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var safeText = SecretDetector.Redact(raw);
        var mode = (sender as MenuItem)?.Tag as string;
        var prompt = mode switch
        {
            "TranslateVi" => $"Translate the following text into natural Vietnamese:\n\n{safeText}",
            "Explain"     => $"Explain what this code or error means and how to fix any issues:\n\n{safeText}",
            "FixGrammar"  => $"Fix grammar, spelling, and clarity while keeping the original meaning:\n\n{safeText}",
            _             => $"Summarize the following concisely in bullet points:\n\n{safeText}"
        };

        (Application.Current as App)?.ShowLocalAiWindow(this, prompt);
    }

    private async Task RunChainedNextPromptAsync()
    {
        var saved = _db is not null
            ? await _db.GetSavedPromptsAsync(_lifetimeCts.Token).ConfigureAwait(true)
            : new List<SavedPrompt>();

        var picker = new Window
        {
            Title = "Chain Next Prompt ({{last_output}} ready)",
            Width = 420,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4))
        };

        var root = new DockPanel { Margin = new Thickness(12) };
        var runBtn = new Button
        {
            Content = "Run Next →",
            Style = (Style)FindResource("DarkButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            IsDefault = true
        };
        DockPanel.SetDock(runBtn, Dock.Bottom);
        root.Children.Add(runBtn);

        var list = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A))
        };

        foreach (var p in saved)
            list.Items.Add(new ListBoxItem { Content = $"★ {p.Title}", Tag = p.Content });
        foreach (var (title, content) in BuiltInPromptPresets)
            list.Items.Add(new ListBoxItem { Content = title, Tag = content });

        if (list.Items.Count > 0)
            list.SelectedIndex = 0;

        runBtn.Click += (_, _) => picker.DialogResult = true;
        list.MouseDoubleClick += (_, _) => picker.DialogResult = true;
        root.Children.Add(list);
        picker.Content = root;

        if (picker.ShowDialog() == true && list.SelectedItem is ListBoxItem { Tag: string nextTemplate })
        {
            TemplateBox.Text = nextTemplate;
            OnRunTemplateClick(this, new RoutedEventArgs());
        }
    }

    private static string? TryGetResource(string key)
        => Application.Current?.TryFindResource(key) as string;

    private void OnDismissWelcomeClick(object sender, RoutedEventArgs e)
    {
        _welcomeDismissed = true;
        WelcomeCard.Visibility = Visibility.Collapsed;
    }

    private void OnCheatSheetClick(object sender, RoutedEventArgs e)
        => ShowCheatSheet();

    private void ShowCheatSheet()
    {
        if (_isLocked)
            return;
        new Views.CheatSheetWindow { Owner = this }.ShowDialog();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;
        if (Application.Current is App app)
            app.ShowSettingsWindow(this);
    }

    internal void StarClipById(long clipId)
    {
        if (_isClosed || clipId <= 0 || _lifetimeCts.IsCancellationRequested)
            return;

        _ = SafeRefreshClipsAsync();
    }

    private async Task SafeRefreshClipsAsync()
    {
        try
        {
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to refresh clips after star: {ex}");
        }
    }

    private async void OnBackupClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;
        if (Application.Current is App app)
            await app.RunBackupDialogAsync(this, _lifetimeCts.Token).ConfigureAwait(true);
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;
        if (Application.Current is App app)
            await app.RunRestoreDialogAsync(this, _lifetimeCts.Token).ConfigureAwait(true);
    }

    private void OnLangEnClick(object sender, RoutedEventArgs e)
        => (Application.Current as App)?.SetLanguage("en");

    private void OnLangViClick(object sender, RoutedEventArgs e)
        => (Application.Current as App)?.SetLanguage("vi");

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            ShowCheatSheet();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.L && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            HandleCtrlL();
            e.Handled = true;
        }
    }

    private void HandleCtrlL()
    {
        if (_isLocked)
            return;

        var settings = (Application.Current as App)?.Settings?.Current;
        if (settings?.PinHash is null || settings.PinSalt is null)
        {
            MessageBox.Show(this,
                TryGetResource("Lock_NoPinWarning") ?? "No PIN configured. Set a PIN in Settings to enable locking.",
                "SmartClipVault", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ApplyLockState(true);
    }

    public void ApplyLockState(bool locked)
    {
        _isLocked = locked;
        (Application.Current as App)?.SetLocked(locked);
        SetUnderlyingContentEnabled(!locked);
        if (locked)
        {
            PreviewPaneBorder.Visibility = Visibility.Collapsed;
            PreviewPaneImage.Source = null;
            PreviewPaneText.Text = string.Empty;
            LockPinBox.Clear();
            LockErrorText.Visibility = Visibility.Collapsed;
            LockOverlay.Visibility = Visibility.Visible;
            LockPinBox.Focus();
            Views.ToastWindow.ShowToast("Locked!");
        }
        else
        {
            LockOverlay.Visibility = Visibility.Collapsed;
            LockPinBox.Clear();
            LockErrorText.Visibility = Visibility.Collapsed;
        }
    }

    private void SetUnderlyingContentEnabled(bool enabled)
    {
        if (Content is not Grid rootGrid)
            return;

        foreach (UIElement child in rootGrid.Children)
        {
            if (!ReferenceEquals(child, LockOverlay))
                child.IsEnabled = enabled;
        }
    }

    private void OnLockPinKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            TryUnlock();
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e) => TryUnlock();

    private void TryUnlock()
    {
        if (!_isLocked)
            return;

        var pin = LockPinBox.Password;
        var app = Application.Current as App;
        if (app is not null)
        {
            if (app.TryVerifyPinWithCooldown(pin, out var cooldownSecs))
            {
                ApplyLockState(false);
                RefreshClips();
                return;
            }

            if (cooldownSecs > 0)
            {
                LockErrorText.Text = $"Too many failed attempts. Try again in {cooldownSecs}s.";
                LockErrorText.Visibility = Visibility.Visible;
                LockPinBox.Clear();
                LockPinBox.Focus();
                return;
            }

            LockErrorText.Text = TryGetResource("Lock_IncorrectPin") ?? "Incorrect PIN. Please try again.";
            LockErrorText.Visibility = Visibility.Visible;
            LockPinBox.Clear();
            LockPinBox.Focus();
            return;
        }

        ApplyLockState(false);
    }

    private void OnClipContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;
        var isText = ClipListBox.SelectedItem is ClipRow r
            && r.Clip.ContentType == ClipContentType.Text
            && !r.Clip.IsSensitive
            && !string.IsNullOrEmpty(r.Clip.TextContent);

        if (sender is not ContextMenu cm)
            return;

        if (cm.Items.Count > 0 && cm.Items[0] is MenuItem specialOps)
            specialOps.IsEnabled = isText;

        if (cm.Items.Count > 1 && cm.Items[1] is MenuItem editText)
            editText.IsEnabled = isText;

        var selectedTextCount = ClipListBox.SelectedItems
            .OfType<ClipRow>()
            .Count(r => r.Clip.ContentType == ClipContentType.Text &&
                        !r.Clip.IsSensitive &&
                        !string.IsNullOrEmpty(r.Clip.TextContent));

        if (CtxCompareClips is not null)
            CtxCompareClips.IsEnabled = selectedTextCount == 2;
        if (CtxMergeClips is not null)
            CtxMergeClips.IsEnabled = selectedTextCount >= 2;
        if (CtxExportImageOcr is not null)
        {
            CtxExportImageOcr.IsEnabled = ClipListBox.SelectedItems
                .OfType<ClipRow>()
                .Any(r => r.Clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(r.Clip.ImagePath));
        }
        if (CtxAskLocalAi is not null)
        {
            var hasReadableText = ClipListBox.SelectedItem is ClipRow sel &&
                                  !sel.Clip.IsSensitive &&
                                  (!string.IsNullOrWhiteSpace(sel.Clip.TextContent) ||
                                   !string.IsNullOrWhiteSpace(sel.Clip.OcrText));
            CtxAskLocalAi.IsEnabled = hasReadableText;
        }
    }

    private async void OnCompareClipsClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null)
            return;

        var selected = ClipListBox.SelectedItems
            .OfType<ClipRow>()
            .Where(r => r.Clip.ContentType == ClipContentType.Text &&
                        !r.Clip.IsSensitive &&
                        !string.IsNullOrEmpty(r.Clip.TextContent))
            .Select(r => r.Clip)
            .Take(2)
            .ToList();

        if (selected.Count != 2)
        {
            Views.ToastWindow.ShowToast("Select 2 text clips to compare (Ctrl+Click).");
            return;
        }

        var dlg = new Views.ClipDiffWindow(selected[0], selected[1]) { Owner = this };
        if (dlg.ShowDialog() != true)
            return;

        if (dlg.ResultAction == Views.ClipDiffWindow.DiffAction.DeleteOlder && dlg.ClipIdToDelete is long delId)
        {
            await _db.DeleteClipAsync(delId, _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
            Views.ToastWindow.ShowToast("Deleted duplicate clip.");
        }
        else if (dlg.ResultAction == Views.ClipDiffWindow.DiffAction.Merged && !string.IsNullOrEmpty(dlg.MergedText))
        {
            if (PasteHelper.TrySetClipboardText(dlg.MergedText))
                Views.ToastWindow.ShowToast("Merged and copied to clipboard!");
        }
    }

    private void OnMergeClipsClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;

        var texts = ClipListBox.SelectedItems
            .OfType<ClipRow>()
            .Where(r => r.Clip.ContentType == ClipContentType.Text &&
                        !r.Clip.IsSensitive &&
                        !string.IsNullOrEmpty(r.Clip.TextContent))
            .Select(r => r.Clip.TextContent)
            .ToList();

        if (texts.Count < 2)
        {
            Views.ToastWindow.ShowToast("Select 2 or more text clips to merge.");
            return;
        }

        var merged = ClipDiffService.Merge(texts);
        if (PasteHelper.TrySetClipboardText(merged))
            Views.ToastWindow.ShowToast($"Merged {texts.Count} clips!");
    }

    private async void OnDeduplicateHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null)
            return;

        var recent = await _db.GetRecentClipsAsync(null, 500, _lifetimeCts.Token).ConfigureAwait(true);
        var dupIds = ClipDiffService.FindDuplicateClipIds(recent);
        if (dupIds.Count == 0)
        {
            Views.ToastWindow.ShowToast("No duplicate clips found.");
            return;
        }

        foreach (var id in dupIds)
            await _db.DeleteClipAsync(id, _lifetimeCts.Token).ConfigureAwait(true);

        await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
        Views.ToastWindow.ShowToast($"Removed {dupIds.Count} duplicate clip(s).");
    }

    private async void OnFindSimilarClipsClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null)
            return;

        var recent = await _db.GetRecentClipsAsync(null, 200, _lifetimeCts.Token).ConfigureAwait(true);
        var pairs = ClipDiffService.FindSimilarClipPairs(recent, minSimilarity: 0.85, maxPairs: 25);
        if (pairs.Count == 0)
        {
            Views.ToastWindow.ShowToast("No similar clips (≥85%) found.");
            return;
        }

        int deletedCount = 0;
        foreach (var pair in pairs)
        {
            var dlg = new Views.ClipDiffWindow(pair.Newer, pair.Older) { Owner = this };
            if (dlg.ShowDialog() != true)
                continue;

            if (dlg.ResultAction == Views.ClipDiffWindow.DiffAction.DeleteOlder &&
                dlg.ClipIdToDelete is long delId)
            {
                await _db.DeleteClipAsync(delId, _lifetimeCts.Token).ConfigureAwait(true);
                deletedCount++;
            }
            else if (dlg.ResultAction == Views.ClipDiffWindow.DiffAction.Merged &&
                     !string.IsNullOrEmpty(dlg.MergedText))
            {
                if (PasteHelper.TrySetClipboardText(dlg.MergedText))
                    Views.ToastWindow.ShowToast("Merged and copied to clipboard!");
            }
        }

        if (deletedCount > 0)
        {
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
            Views.ToastWindow.ShowToast($"Deleted {deletedCount} similar older clip(s).");
        }
    }

    private async void OnPinStickyNoteClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row || row.Clip.IsSensitive)
            return;

        if (row.Clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(row.Clip.ImagePath))
        {
            try
            {
                var img = await PasteHelper.TryLoadClipboardImageAsync(row.Clip.ImagePath, _lifetimeCts.Token).ConfigureAwait(true);
                if (img is not null)
                    new Views.StickyNoteWindow(img).Show();
            }
            catch (OperationCanceledException)
            {
            }
            return;
        }

        if (!string.IsNullOrEmpty(row.Clip.TextContent))
            new Views.StickyNoteWindow(row.Clip.TextContent).Show();
    }

    private async void OnOcrSnipClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;

        var prevState = WindowState;
        Hide();
        await Task.Delay(120).ConfigureAwait(true);

        byte[]? pngBytes = null;
        var selectedAction = Views.SnipAction.OcrText;
        try
        {
            var snip = new Views.ScreenSnipWindow();
            if (snip.ShowDialog() == true)
            {
                pngBytes = snip.CapturedPngBytes;
                selectedAction = snip.SelectedAction;
            }
        }
        finally
        {
            Show();
            WindowState = prevState;
            Activate();
        }

        if (pngBytes is null || pngBytes.Length == 0)
            return;

        if (selectedAction == Views.SnipAction.CopyImage)
        {
            var bmp = Views.ScreenSnipWindow.DecodePngToBitmapSource(pngBytes);
            if (PasteHelper.TrySetClipboardImage(bmp))
                Views.ToastWindow.ShowToast("Snip image copied to clipboard!");
            return;
        }

        if (selectedAction == Views.SnipAction.PinSticky)
        {
            var bmp = Views.ScreenSnipWindow.DecodePngToBitmapSource(pngBytes);
            new Views.StickyNoteWindow(bmp).Show();
            return;
        }

        string text;
        try
        {
            text = await OcrService.RecognizePngBytesAsync(pngBytes, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            Views.ToastWindow.ShowToast("No text detected in selected area.");
            return;
        }

        if (PasteHelper.TrySetClipboardText(text))
            Views.ToastWindow.ShowToast("OCR text copied to clipboard!");
    }

    private async void OnRunBoardPlaybookClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null || BoardListBox.SelectedItem is not BoardItem board)
        {
            Views.ToastWindow.ShowToast(TryGetResource("Dlg_SelectBoardFirst") as string ?? "Select a board first.");
            return;
        }

        var pinned = await _db.GetBoardClipsAsync(board.Id, _lifetimeCts.Token).ConfigureAwait(true);
        var textClips = pinned
            .Where(c => c.ContentType == ClipContentType.Text &&
                        !c.IsSensitive &&
                        !string.IsNullOrEmpty(c.TextContent))
            .ToList();

        if (textClips.Count == 0)
        {
            Views.ToastWindow.ShowToast("No text clips in this board.");
            return;
        }

        if (Application.Current is App app)
        {
            foreach (var clip in textClips)
                app.EnqueueSequentialClip(clip);
            Views.ToastWindow.ShowToast($"Queued {textClips.Count} clip(s) from '{board.Name}'.");
        }
    }

    private async void OnExportBoardMarkdownClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null || BoardListBox.SelectedItem is not BoardItem board)
        {
            Views.ToastWindow.ShowToast(TryGetResource("Dlg_SelectBoardFirst") as string ?? "Select a board first.");
            return;
        }

        var clips = await _db.GetBoardClipsAsync(board.Id, _lifetimeCts.Token).ConfigureAwait(true);
        if (clips.Count == 0)
        {
            Views.ToastWindow.ShowToast("Selected board has no clips.");
            return;
        }

        var safeBoardFile = string.Concat(board.Name.Replace(' ', '_')
            .Select(ch => Array.IndexOf(System.IO.Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch));
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md",
            FileName = $"{safeBoardFile}-{DateTime.Now:yyyyMMdd}.md"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            StorageService.ExportBoardToMarkdownFile(board.Name, clips, dlg.FileName);
            Views.ToastWindow.ShowToast($"Exported '{board.Name}' to Markdown!");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to export board markdown: {ex}");
            Views.ToastWindow.ShowToast("Failed to export board.");
        }
    }

    private async void OnEditClipTextClick(object sender, RoutedEventArgs e)
    {
        if (_db is null || ClipListBox.SelectedItem is not ClipRow row)
            return;
        if (row.Clip.ContentType != ClipContentType.Text || row.Clip.IsSensitive)
            return;

        var newText = ShowEditTextDialog(row.Clip.TextContent ?? string.Empty, this);
        if (newText is null)
            return;

        try
        {
            await _db.UpdateClipTextAsync(row.Clip.Id, newText, _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to edit clip text: {ex}");
        }
    }

    private static string? ShowEditTextDialog(string currentText, Window owner)
    {
        var dlg = new Window
        {
            Title = TryGetResource("Dlg_EditTextTitle") ?? "Edit Clip Text",
            Owner = owner,
            Width = 440,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26))
        };

        var root = new DockPanel { Margin = new Thickness(12) };

        var tb = new TextBox
        {
            Text = currentText,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = Brushes.LightGray,
            CaretBrush = Brushes.LightGray,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)),
            Padding = new Thickness(6, 4, 6, 4),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var cancelBtn = new Button
        {
            Content = TryGetResource("Dlg_Cancel") ?? "Cancel",
            IsCancel = true,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(0, 0, 6, 0)
        };
        var okBtn = new Button
        {
            Content = TryGetResource("Dlg_OK") ?? "OK",
            IsDefault = true,
            Padding = new Thickness(16, 4, 16, 4)
        };

        void OnOkClick(object s, RoutedEventArgs args) => dlg.DialogResult = true;
        void OnLoaded(object s, RoutedEventArgs args) { tb.Focus(); tb.SelectAll(); }

        okBtn.Click += OnOkClick;
        dlg.Loaded += OnLoaded;

        buttonPanel.Children.Add(cancelBtn);
        buttonPanel.Children.Add(okBtn);

        DockPanel.SetDock(buttonPanel, Dock.Bottom);
        root.Children.Add(buttonPanel);
        root.Children.Add(tb);
        dlg.Content = root;

        try
        {
            return dlg.ShowDialog() == true ? tb.Text : null;
        }
        finally
        {
            okBtn.Click -= OnOkClick;
            dlg.Loaded -= OnLoaded;
        }
    }

    private async void OnDeleteClipClick(object sender, RoutedEventArgs e)
    {
        if (_db is null || ClipListBox.SelectedItem is not ClipRow row)
            return;

        var confirm = MessageBox.Show(this,
            TryGetResource("Dlg_ConfirmDelete") ?? "Delete this clip permanently?",
            "SmartClipVault", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            await _db.DeleteClipAsync(row.Clip.Id, _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
            if (BoardListBox.SelectedItem is BoardItem board)
                await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
            (Application.Current as App)?.RefreshQuickPasteIfVisible();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to delete clip: {ex}");
        }
    }

    private async void OnDeletePinnedClipClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null || PinnedClipListBox.SelectedItem is not ClipRow row)
            return;

        var confirm = MessageBox.Show(this,
            TryGetResource("Dlg_ConfirmDelete") ?? "Delete this clip permanently?",
            "SmartClipVault", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            await _db.DeleteClipAsync(row.Clip.Id, _lifetimeCts.Token).ConfigureAwait(true);
            await RefreshClipsAsync(SearchBox.Text, _lifetimeCts.Token).ConfigureAwait(true);
            if (BoardListBox.SelectedItem is BoardItem board)
                await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
            (Application.Current as App)?.RefreshQuickPasteIfVisible();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to delete pinned clip: {ex}");
        }
    }

    private async void OnUnpinClipClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || _db is null || PinnedClipListBox.SelectedItem is not ClipRow row)
            return;

        try
        {
            await _db.UnpinClipAsync(row.Clip.Id, _lifetimeCts.Token).ConfigureAwait(true);
            if (BoardListBox.SelectedItem is BoardItem board)
                await RefreshPinnedClipsAsync(board.Id).ConfigureAwait(true);
            (Application.Current as App)?.RefreshQuickPasteIfVisible();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to unpin clip: {ex}");
        }
    }

    private void OnTransformClick(object sender, RoutedEventArgs e)
    {
        if (_isLocked || ClipListBox.SelectedItem is not ClipRow row)
            return;
        if (row.Clip.ContentType != ClipContentType.Text
            || row.Clip.IsSensitive
            || string.IsNullOrEmpty(row.Clip.TextContent))
            return;

        var text = row.Clip.TextContent;
        var operation = (sender as MenuItem)?.Tag as string;

        var result = operation switch
        {
            "UpperCase"   => TextTransformService.ToUpperCase(text),
            "LowerCase"   => TextTransformService.ToLowerCase(text),
            "CamelCase"   => TextTransformService.ToCamelCase(text),
            "SnakeCase"   => TextTransformService.ToSnakeCase(text),
            "JsonPretty"  => TextTransformService.JsonPretty(text),
            "JsonMinify"  => TextTransformService.JsonMinify(text),
            "Base64Encode" => TextTransformService.Base64Encode(text),
            "Base64Decode" => TextTransformService.Base64Decode(text),
            "UrlEncode"   => TextTransformService.UrlEncode(text),
            "UrlDecode"   => TextTransformService.UrlDecode(text),
            "TrimDedupe"  => TextTransformService.TrimAndRemoveDuplicateLines(text),
            "TsvToMarkdown" => TextTransformService.TsvToMarkdownTable(text),
            "LinesToJsonArray" => TextTransformService.LinesToJsonArray(text),
            "LinesToSqlIn" => TextTransformService.LinesToSqlIn(text),
            "XmlPretty" => TextTransformService.XmlPretty(text),
            "ExtractJsonKeys" => TextTransformService.ExtractJsonKeys(text),
            "HashSha256" => DevToolsService.ComputeSha256(text),
            "HashMd5" => DevToolsService.ComputeMd5(text),
            _             => null
        };

        if (result is not null)
            PasteHelper.TrySetClipboardText(result);
    }

    private async Task SafeCopyToClipboardAsync(ClipItem clip)
    {
        try
        {
            await CopyToClipboardAsync(clip).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Failed to copy clip to clipboard: {ex}");
        }
    }

    private async Task CopyToClipboardAsync(ClipItem clip)
    {
        if (clip.IsSensitive)
            return;

        if (clip.ContentType == ClipContentType.Image &&
            PasteHelper.TryNormalizeContainedImagePath(clip.ImagePath, out var normalizedPath))
        {
            var img = await PasteHelper.TryLoadClipboardImageAsync(normalizedPath, _lifetimeCts.Token).ConfigureAwait(true);
            if (img is not null && !_lifetimeCts.IsCancellationRequested)
            {
                var monitor = (Application.Current as App)?.ClipboardMonitor;
                using var suppression = monitor?.SuppressSelfCopy();
                if (PasteHelper.TrySetClipboardImage(img))
                    suppression?.MarkSucceeded();
            }
        }
        else if (!string.IsNullOrEmpty(clip.TextContent))
        {
            PasteHelper.TrySetClipboardText(clip.TextContent);
        }
    }
}
