using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SmartClipVault.Models;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class QuickPasteWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private record ClipRow(
        int Index,
        string Preview,
        ClipItem? Clip,
        SavedPrompt? Prompt,
        ImageSource? Thumbnail,
        Visibility ImageVisibility,
        Visibility TextVisibility,
        string MetaInfo,
        Brush PinButtonBackground,
        Brush PinButtonForeground,
        string PinTooltip);

    private enum QuickFilter { All, Text, Image, Pinned, Prompts }

    private static readonly Brush ActiveFilterBrush = CreateFrozenBrush(0x26, 0x4F, 0x78);
    private static readonly Brush InactiveFilterBrush = CreateFrozenBrush(0x2D, 0x2D, 0x30);
    private static readonly Brush PinnedButtonBg = CreateFrozenBrush(0x26, 0x4F, 0x78);
    private static readonly Brush UnpinnedButtonBg = Brushes.Transparent;
    private static readonly Brush PinnedButtonFg = CreateFrozenBrush(0x9C, 0xDC, 0xFE);
    private static readonly Brush UnpinnedButtonFg = CreateFrozenBrush(0x80, 0x80, 0x80);

    private const int PreviewTargetPixelSize = 360;
    private const int MaxPreviewDecodedDimension = 720;
    private const int MaxDimensionsCacheEntries = 256;

    private List<ClipItem> _allClips = [];
    private List<ClipItem> _clips = [];
    private List<SavedPrompt> _allPrompts = [];
    private List<ClipRow> _displayedRows = [];
    private QuickFilter _activeFilter = QuickFilter.All;
    private string _searchText = string.Empty;
    private readonly Dictionary<string, string> _dimensionsCache = new(StringComparer.OrdinalIgnoreCase);
    private POINT _lastCursorPos;
    private bool _hasCursorPos;
    private bool _isOpening;
    private bool _isPasting;
    private bool _isDialogOpen;
    private bool _allowClose;

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public QuickPasteWindow()
    {
        InitializeComponent();
    }

    private static ImageSource? LoadPreviewImage(string? imagePath)
    {
        if (!PasteHelper.TryValidateImagePath(imagePath, out var validatedPath))
            return null;

        return PasteHelper.LoadBitmapFromValidatedPath(
            validatedPath,
            PreviewTargetPixelSize,
            MaxPreviewDecodedDimension);
    }

    private string? GetImageDimensions(string? imagePath)
    {
        if (!PasteHelper.TryValidateImagePath(imagePath, out var validatedPath))
            return null;

        if (_dimensionsCache.TryGetValue(validatedPath, out var cached))
            return cached;

        if (!PasteHelper.TryGetValidatedImageDimensions(validatedPath, out var pixelWidth, out var pixelHeight))
            return null;

        if (_dimensionsCache.Count >= MaxDimensionsCacheEntries)
            _dimensionsCache.Clear();

        var dims = $"{pixelWidth}×{pixelHeight}";
        _dimensionsCache[validatedPath] = dims;
        return dims;
    }

    private static string FormatRelativeTimestamp(DateTime createdAt)
    {
        var age = DateTime.UtcNow - createdAt.ToUniversalTime();
        if (age.TotalSeconds < 60) return "just now";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}m ago";
        if (age.TotalHours < 24) return $"{(int)age.TotalHours}h ago";
        return $"{(int)age.TotalDays}d ago";
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnOpenMainClick(object sender, RoutedEventArgs e)
    {
        Hide();
        (Application.Current as App)?.ShowMainWindow();
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen)
            return;

        _isDialogOpen = true;
        try
        {
            (Application.Current as App)?.ShowSettingsWindow(this);
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (IsVisible)
        {
            Activate();
            SearchBox.Focus();
            (Application.Current as App)?.RefreshQuickPasteIfVisible();
        }
    }

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || Application.Current is not App app)
            return;

        var selectedRow = ClipList.SelectedItem as ClipRow;
        if (selectedRow is null && ClipList.Items.Count > 0)
            selectedRow = ClipList.Items[0] as ClipRow;
        if (selectedRow?.Clip is null)
            return;

        var confirmMsg = TryFindResource("Dlg_ConfirmDelete") as string ?? "Delete this clip permanently?";
        MessageBoxResult confirm;
        _isDialogOpen = true;
        try
        {
            confirm = MessageBox.Show(this, confirmMsg, "SmartClipVault", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (IsVisible)
        {
            Activate();
            SearchBox.Focus();
        }

        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            var clipId = selectedRow.Clip.Id;
            await app.DeleteClipFromQuickPasteAsync(clipId).ConfigureAwait(true);
            _allClips.RemoveAll(c => c.Id == clipId);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"QuickPaste delete failed: {ex}");
        }
    }

    private async void OnRowPinClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: ClipItem clip } || Application.Current is not App app)
            return;

        try
        {
            await app.TogglePinClipFromQuickPasteAsync(clip).ConfigureAwait(true);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"QuickPaste pin toggle failed: {ex}");
        }
    }

    public void BeginLoading(bool startOnPrompts = false)
    {
        _clips = [];
        _displayedRows = [];
        _activeFilter = startOnPrompts ? QuickFilter.Prompts : QuickFilter.All;
        _searchText = string.Empty;
        SearchBox.Text = string.Empty;
        ClipList.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
        ClipList.Visibility = Visibility.Visible;
    }

    public void LoadClips(IEnumerable<ClipItem> clips, IEnumerable<SavedPrompt>? savedPrompts = null)
    {
        ArgumentNullException.ThrowIfNull(clips);

        _allClips = [.. clips];
        if (savedPrompts is not null)
            _allPrompts = [.. savedPrompts];
        ApplyFilter();
    }

    private void OnFilterAllClick(object sender, RoutedEventArgs e)
    {
        _activeFilter = QuickFilter.All;
        ApplyFilter();
    }

    private void OnFilterTextClick(object sender, RoutedEventArgs e)
    {
        _activeFilter = QuickFilter.Text;
        ApplyFilter();
    }

    private void OnFilterImagesClick(object sender, RoutedEventArgs e)
    {
        _activeFilter = QuickFilter.Image;
        ApplyFilter();
    }

    private void OnFilterPinnedClick(object sender, RoutedEventArgs e)
    {
        _activeFilter = QuickFilter.Pinned;
        ApplyFilter();
    }

    private void OnFilterPromptsClick(object sender, RoutedEventArgs e)
    {
        _activeFilter = QuickFilter.Prompts;
        ApplyFilter();
    }

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchText = SearchBox.Text;
        ApplyFilter();
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            ClipList.Focus();
            if (ClipList.SelectedIndex < 0 && ClipList.Items.Count > 0)
                ClipList.SelectedIndex = 0;
            e.Handled = true;
        }
    }

    private void ApplyFilter()
    {
        FilterAllButton.Background = _activeFilter == QuickFilter.All ? ActiveFilterBrush : InactiveFilterBrush;
        FilterTextButton.Background = _activeFilter == QuickFilter.Text ? ActiveFilterBrush : InactiveFilterBrush;
        FilterImagesButton.Background = _activeFilter == QuickFilter.Image ? ActiveFilterBrush : InactiveFilterBrush;
        FilterPinnedButton.Background = _activeFilter == QuickFilter.Pinned ? ActiveFilterBrush : InactiveFilterBrush;
        FilterPromptsButton.Background = _activeFilter == QuickFilter.Prompts ? ActiveFilterBrush : InactiveFilterBrush;

        var rows = new List<ClipRow>();
        var triggerQuery = _searchText.Trim();
        var isTriggerSearch = _activeFilter == QuickFilter.All &&
                              (triggerQuery.StartsWith('/') || triggerQuery.StartsWith(';'));

        if (_activeFilter == QuickFilter.Prompts || isTriggerSearch)
        {
            IEnumerable<SavedPrompt> promptSource = _allPrompts;
            if (!string.IsNullOrEmpty(triggerQuery))
            {
                promptSource = promptSource.Where(p =>
                    (!string.IsNullOrEmpty(p.Trigger) && p.Trigger.Contains(triggerQuery, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(p.Tags) && p.Tags.Contains(triggerQuery, StringComparison.OrdinalIgnoreCase)) ||
                    p.Title.Contains(triggerQuery, StringComparison.OrdinalIgnoreCase) ||
                    p.Content.Contains(triggerQuery, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var p in promptSource.Take(9))
            {
                var pinBadge = p.IsPinned ? "📌 " : "★ ";
                var triggerTag = string.IsNullOrWhiteSpace(p.Trigger) ? string.Empty : $"[{p.Trigger}]  ";
                var tagsTag = string.IsNullOrWhiteSpace(p.Tags) ? string.Empty : $"{p.Tags}  ·  ";
                var preview = $"{pinBadge}{p.Title} — {p.Content.ReplaceLineEndings(" ").Trim()}";
                if (preview.Length > 120)
                    preview = preview[..117] + "...";

                rows.Add(new ClipRow(
                    rows.Count + 1,
                    preview,
                    null,
                    p,
                    null,
                    Visibility.Collapsed,
                    Visibility.Visible,
                    $"{triggerTag}{tagsTag}Prompt · {p.UseCount}x",
                    UnpinnedButtonBg,
                    UnpinnedButtonFg,
                    string.Empty));
            }
        }

        if (_activeFilter != QuickFilter.Prompts)
        {
            IEnumerable<ClipItem> source = _activeFilter switch
            {
                QuickFilter.Text => _allClips.Where(c => c.ContentType == ClipContentType.Text),
                QuickFilter.Image => _allClips.Where(c => c.ContentType == ClipContentType.Image),
                QuickFilter.Pinned => _allClips.Where(c => c.PinBoardId.HasValue),
                _ => _allClips
            };

            if (!string.IsNullOrEmpty(_searchText))
            {
                var search = _searchText;
                source = source.Where(c =>
                    !c.IsSensitive &&
                    ((c.TextContent?.Contains(search, StringComparison.OrdinalIgnoreCase) == true) ||
                     (c.OcrText?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)));
            }

            _clips = [.. source];

            var pinTip = TryFindResource("QuickPaste_PinTip") as string ?? "Pin to board";
            var unpinTip = TryFindResource("QuickPaste_UnpinTip") as string ?? "Unpin from board";
            var pinnedLabel = TryFindResource("QuickPaste_PinnedBadge") as string ?? "Pinned";

            var remaining = 9 - rows.Count;
            var count = Math.Min(_clips.Count, remaining);
            for (int i = 0; i < count; i++)
            {
                var clip = _clips[i];
                ImageSource? thumb = null;
                string? dims = null;
                if (!clip.IsSensitive && clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(clip.ImagePath))
                {
                    thumb = LoadPreviewImage(clip.ImagePath);
                    if (thumb is not null)
                        dims = GetImageDimensions(clip.ImagePath);
                }

                var timestamp = FormatRelativeTimestamp(clip.CreatedAt);
                var isPinned = clip.PinBoardId.HasValue;
                var metaInfo = dims is not null ? $"{dims}  {timestamp}" : timestamp;
                if (isPinned)
                    metaInfo = $"{metaInfo}  ·  {pinnedLabel}";

                var hasImage = thumb is not null;
                rows.Add(new ClipRow(
                    rows.Count + 1,
                    PasteHelper.FormatClipPreview(clip),
                    clip,
                    null,
                    thumb,
                    hasImage ? Visibility.Visible : Visibility.Collapsed,
                    hasImage ? Visibility.Collapsed : Visibility.Visible,
                    metaInfo,
                    isPinned ? PinnedButtonBg : UnpinnedButtonBg,
                    isPinned ? PinnedButtonFg : UnpinnedButtonFg,
                    isPinned ? unpinTip : pinTip));
            }
        }
        else
        {
            _clips = [];
        }

        _displayedRows = rows;
        ClipList.ItemsSource = rows;
        if (rows.Count > 0)
        {
            EmptyText.Visibility = Visibility.Collapsed;
            ClipList.Visibility = Visibility.Visible;
            ClipList.SelectedIndex = 0;
        }
        else
        {
            ClipList.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Visible;
        }

        if (IsVisible)
        {
            UpdateLayout();
            ClampToMonitorWorkArea();
        }
    }

    public void ShowNearCursor()
    {
        var ownHwnd = new WindowInteropHelper(this).EnsureHandle();
        PasteHelper.CaptureForegroundWindow(ownHwnd);

        if (GetCursorPos(out var pos))
        {
            _lastCursorPos = pos;
            _hasCursorPos = true;
            PositionAtCursor(pos);
        }

        _isOpening = true;
        try
        {
            Show();
            Activate();
            SearchBox.Focus();
        }
        finally
        {
            _isOpening = false;
        }

        UpdateLayout();
        ClampToMonitorWorkArea();
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_isOpening || _isPasting || _isDialogOpen || _allowClose || !IsVisible)
            return;

        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }

        if (!SearchBox.IsFocused)
        {
            if (e.Key >= Key.D1 && e.Key <= Key.D9)
            {
                _ = PasteAtIndexAsync(e.Key - Key.D1);
                e.Handled = true;
                return;
            }

            if (e.Key >= Key.NumPad1 && e.Key <= Key.NumPad9)
            {
                _ = PasteAtIndexAsync(e.Key - Key.NumPad1);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            _ = PasteAtIndexAsync(ClipList.SelectedIndex);
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        if (ItemsControl.ContainerFromElement(ClipList, source) is not ListBoxItem item)
            return;

        var idx = ClipList.ItemContainerGenerator.IndexFromContainer(item);
        if (idx >= 0)
        {
            e.Handled = true;
            _ = PasteAtIndexAsync(idx);
        }
    }

    private async System.Threading.Tasks.Task PasteAtIndexAsync(int idx)
    {
        if (_isPasting || idx < 0 || idx >= _displayedRows.Count)
            return;

        var row = _displayedRows[idx];
        if (row.Prompt is SavedPrompt prompt)
        {
            _isPasting = true;
            try
            {
                var latestText = _allClips
                    .FirstOrDefault(c => c.ContentType == ClipContentType.Text &&
                                         !c.IsSensitive &&
                                         !string.IsNullOrEmpty(c.TextContent))
                    ?.TextContent;

                var appRef = Application.Current as App;
                Func<string, string?>? includeResolver = appRef is null ? null : appRef.ResolveSavedPromptContent;
                Func<string, string?>? boardResolver = appRef is null ? null : appRef.ResolveBoardContextText;
                Func<int, string?>? indexedClipResolver = appRef is null ? null : appRef.ResolveClipAtIndex;
                Func<string?>? starredResolver = appRef is null ? null : appRef.ResolveStarredClipsText;

                if (PlaceholderService.HasInteractiveVariables(prompt.Content, includeResolver))
                {
                    Hide();
                    var expanded = PromptVariablesWindow.PromptAndExpand(null, prompt.Content, latestText, includeResolver, boardResolver, indexedClipResolver, starredResolver);
                    if (expanded is null)
                        return;
                    PlaceholderService.SetLastOutput(expanded);
                    await PasteHelper.PasteTextAsync(expanded, null).ConfigureAwait(true);
                }
                else
                {
                    var expanded = PlaceholderService.Expand(prompt.Content, latestText, null, includeResolver, boardResolver, indexedClipResolver, starredResolver);
                    PlaceholderService.SetLastOutput(expanded);
                    await PasteHelper.PasteTextAsync(expanded, Hide).ConfigureAwait(true);
                }

                if (appRef is not null)
                    await appRef.IncrementSavedPromptUseCountAsync(prompt.Id).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"QuickPaste prompt failed: {ex}");
                if (IsVisible)
                    Hide();
            }
            finally
            {
                _isPasting = false;
            }
            return;
        }

        var clip = row.Clip;
        if (clip is null || clip.IsSensitive)
            return;

        _isPasting = true;
        try
        {
            if (clip.ContentType == ClipContentType.Image && !string.IsNullOrWhiteSpace(clip.ImagePath))
                await PasteHelper.PasteImageAsync(clip.ImagePath, Hide).ConfigureAwait(true);
            else if (!string.IsNullOrEmpty(clip.TextContent))
            {
                var textToPaste = clip.TextContent;
                if (PlaceholderService.HasPlaceholders(textToPaste))
                {
                    var latestText = _clips
                        .FirstOrDefault(c => c.Id != clip.Id &&
                                             c.ContentType == ClipContentType.Text &&
                                             !c.IsSensitive &&
                                             !string.IsNullOrEmpty(c.TextContent))
                        ?.TextContent;

                    if (PlaceholderService.HasInteractiveVariables(textToPaste))
                    {
                        Hide();
                        var expanded = PromptVariablesWindow.PromptAndExpand(null, textToPaste, latestText);
                        if (expanded is null)
                            return;
                        await PasteHelper.PasteTextAsync(expanded, null).ConfigureAwait(true);
                        return;
                    }

                    textToPaste = PlaceholderService.Expand(textToPaste, latestText);
                }

                await PasteHelper.PasteTextAsync(textToPaste, Hide).ConfigureAwait(true);
            }
            else
                Hide();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"QuickPaste failed: {ex}");
            if (IsVisible)
                Hide();
        }
        finally
        {
            _isPasting = false;
        }
    }

    private void PositionAtCursor(POINT pos)
    {
        var dipPoint = DeviceToDip(pos);
        Left = dipPoint.X;
        Top = dipPoint.Y;
    }

    private void ClampToMonitorWorkArea()
    {
        if (!_hasCursorPos)
            return;

        var hMonitor = MonitorFromPoint(_lastCursorPos, MonitorDefaultToNearest);
        if (hMonitor == IntPtr.Zero)
            return;

        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref info))
            return;

        var topLeft = DeviceToDip(new POINT { X = info.rcWork.Left, Y = info.rcWork.Top });
        var bottomRight = DeviceToDip(new POINT { X = info.rcWork.Right, Y = info.rcWork.Bottom });

        var popupWidth = ActualWidth > 0 ? ActualWidth : Width;
        var popupHeight = ActualHeight > 0 ? ActualHeight : 120;

        var maxLeft = Math.Max(topLeft.X, bottomRight.X - popupWidth);
        var maxTop = Math.Max(topLeft.Y, bottomRight.Y - popupHeight);

        Left = Math.Clamp(Left, topLeft.X, maxLeft);
        Top = Math.Clamp(Top, topLeft.Y, maxTop);
    }

    private Point DeviceToDip(POINT devicePoint)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
            return source.CompositionTarget.TransformFromDevice.Transform(new Point(devicePoint.X, devicePoint.Y));

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        return new Point(devicePoint.X / scaleX, devicePoint.Y / scaleY);
    }
}
