using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SmartClipVault.Models;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class SettingsWindow : Window
{
    private const int MinMaxHistoryItems = 10;
    // SettingsService.Normalize clamps values < 10 to 10; represent UI "Unlimited" (Tag="0") as int.MaxValue.
    private const int UnlimitedMaxHistoryItems = int.MaxValue;

    private readonly SettingsService _settingsService;

    public SettingsWindow(SettingsService settingsService)
    {
        ArgumentNullException.ThrowIfNull(settingsService);
        _settingsService = settingsService;
        InitializeComponent();
        LoadFromSettings(_settingsService.GetSnapshot());
        RefreshStorageStats();
        RefreshSecurityHealth();
    }

    private void RefreshSecurityHealth()
    {
        var s = _settingsService.GetSnapshot();
        var pinStatus = s.PinHash is not null ? "PIN: On" : "PIN: Off";
        var autoDel = s.AutoDeleteSensitiveClips ? "60s Delete: On" : "60s Delete: Off";
        var sensitiveCount = (Application.Current as App)?.GetSensitiveClipCount() ?? 0;
        SecurityHealthText.Text = $"Health: {pinStatus} · {autoDel} · Sensitive clips in DB: {sensitiveCount}";
    }

    private void OnPurgeSensitiveClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            var count = app.PurgeAllSensitiveClips();
            RefreshSecurityHealth();
            RefreshStorageStats();
            ToastWindow.ShowToast($"Purged {count} sensitive clip(s).");
        }
    }

    private void RefreshStorageStats()
    {
        if (Application.Current is App app && app.GetStorageStats() is { } stats)
        {
            var mb = stats.ImageBytes / (1024.0 * 1024.0);
            var aiMb = app.GetLocalAiDiskUsageBytes() / (1024.0 * 1024.0);
            StorageStatsText.Text = $"Clips: {stats.TotalClips} · Images: {stats.ImageFileCount} ({mb:F2} MB) · Orphans: {stats.OrphanFileCount} · Local AI: {aiMb:F1} MB";
        }
        else
        {
            StorageStatsText.Text = "Storage stats unavailable.";
        }
    }

    private void OnCleanOrphanImagesClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            var deleted = app.CleanOrphanImages();
            RefreshStorageStats();
            ToastWindow.ShowToast($"Removed {deleted} orphan image(s).");
        }
    }

    private void OnDeleteOldImagesClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            var deleted = app.DeleteOldUnpinnedImages(30);
            RefreshStorageStats();
            ToastWindow.ShowToast($"Deleted {deleted} old unpinned image(s).");
        }
    }

    private void OnBackfillOcrClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            var queued = app.BackfillMissingOcr();
            ToastWindow.ShowToast(queued > 0
                ? $"Queued {queued} image(s) for background OCR."
                : "All images already have OCR text.");
        }
    }

    private void OnDeleteLocalAiClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app)
            return;

        var confirm = MessageBox.Show(this,
            "Delete downloaded Ollama runtime and local AI models from SmartClipVault's local-ai folder?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        var deleted = app.DeleteLocalAiData();
        RefreshStorageStats();
        ToastWindow.ShowToast(deleted || app.GetLocalAiDiskUsageBytes() == 0
            ? "Deleted Local AI runtime & models."
            : "Some Local AI files are in use and could not be deleted.");
    }

    private void OnExportSettingsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON Files (*.json)|*.json",
            FileName = $"smartclipvault-settings-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            System.IO.File.WriteAllText(dlg.FileName, _settingsService.ExportSanitizedJson());
            ToastWindow.ShowToast("Settings exported (PIN excluded).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnImportSettingsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON Files (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var info = new System.IO.FileInfo(dlg.FileName);
            if (info.Length > 1024 * 1024)
            {
                MessageBox.Show(this, "Settings file is too large.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var json = System.IO.File.ReadAllText(dlg.FileName);
            var imported = _settingsService.ImportFromJson(json);
            LoadFromSettings(imported);
            SecretDetector.ConfigureCustomTerms(imported.CustomRedactTerms);
            ClipboardMonitorService.ConfigureMaxImageWidth(imported.MaxImageWidth);
            ToastWindow.ShowToast("Settings imported and applied!");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadFromSettings(AppSettings s)
    {
        AutoStartCheck.IsChecked = s.AutoStartWithWindows;
        StartHiddenCheck.IsChecked = s.StartHiddenToTray;
        DoubleClickTrayCheck.IsChecked = s.DoubleClickTrayToToggle;
        ManageWinClipboardCheck.IsChecked = s.ManageWindowsClipboardHistory;
        QuickPasteHotkeyBox.Text = s.QuickPasteHotkey;
        MainWindowHotkeyBox.Text = s.MainWindowHotkey;
        OcrSnipHotkeyBox.Text = s.OcrSnipHotkey;
        PromptPaletteHotkeyBox.Text = s.PromptPaletteHotkey;
        CaptureHistoryCheck.IsChecked = s.CaptureHistory;
        AutoStarCheck.IsChecked = s.AutoStarOnDoubleCopy;
        ExcludedAppsBox.Text = string.Join(Environment.NewLine, s.ExcludedApps);
        CustomRedactTermsBox.Text = string.Join(Environment.NewLine, s.CustomRedactTerms);
        AutoClearDaysBox.Text = s.AutoClearDays.ToString(CultureInfo.InvariantCulture);
        AutoDeleteSensitiveCheck.IsChecked = s.AutoDeleteSensitiveClips;
        AutoDeduplicateCheck.IsChecked = s.AutoDeduplicateHistory;
        AutoClearClipboardCheck.IsChecked = s.AutoClearClipboardSecrets;
        BlurOnFocusLossCheck.IsChecked = s.BlurOnFocusLoss;
        IncludeImagesCheck.IsChecked = s.IncludeImagesInBackup;
        AutoBackupBeforeRestoreCheck.IsChecked = s.AutoBackupBeforeRestore;
        AutoBackupEvery7DaysCheck.IsChecked = s.AutoBackupEvery7Days;
        PlayToastSoundCheck.IsChecked = s.PlayToastSound;
        EnableOcrCheck.IsChecked = s.EnableOcr;
        CleanBrowserUrlsCheck.IsChecked = s.CleanTrackingUrlsFromBrowsers;
        TrimTerminalCheck.IsChecked = s.TrimTerminalCaptures;
        SelectComboByTag(LanguageCombo, s.Language, 0);
        SelectComboByTag(ThemeCombo, s.Theme, 0);
        DataDirectoryBox.Text = s.DataDirectory ?? string.Empty;
        var maxHistoryTag = s.MaxHistoryItems >= UnlimitedMaxHistoryItems
            ? "0"
            : s.MaxHistoryItems.ToString(CultureInfo.InvariantCulture);
        SelectComboByTag(MaxHistoryCombo, maxHistoryTag, 1);
        SelectComboByTag(MaxImageWidthCombo, s.MaxImageWidth.ToString(CultureInfo.InvariantCulture), 0);
        SelectComboByTag(AutoLockCombo, s.AutoLockMinutes.ToString(CultureInfo.InvariantCulture), 0);
        UpdatePinStatus(s.PinHash != null);

        foreach (ComboBoxItem item in FontScaleCombo.Items)
        {
            if (item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) &&
                Math.Abs(val - s.UiFontScale) < 0.01)
            {
                FontScaleCombo.SelectedItem = item;
                break;
            }
        }

        if (FontScaleCombo.SelectedItem is null && FontScaleCombo.Items.Count > 1)
            FontScaleCombo.SelectedIndex = 1;
    }

    private void UpdatePinStatus(bool pinIsSet)
    {
        PinStatusText.Text = pinIsSet
            ? Application.Current?.TryFindResource("Settings_PinStatus_Set") as string ?? "PIN is set"
            : Application.Current?.TryFindResource("Settings_PinStatus_NotSet") as string ?? "No PIN configured";
        RemovePinButton.IsEnabled = pinIsSet;
    }

    private static bool IsValidPin(string pin, out string error)
    {
        if (pin.Length < 4 || pin.Length > 8)
        {
            error = Application.Current?.TryFindResource("Settings_PinInvalidLength") as string
                ?? "PIN must be 4–8 digits.";
            return false;
        }
        foreach (var c in pin)
        {
            if (!char.IsAsciiDigit(c))
            {
                error = Application.Current?.TryFindResource("Settings_PinDigitsOnly") as string
                    ?? "PIN must contain only digits (0–9).";
                return false;
            }
        }
        error = string.Empty;
        return true;
    }

    private bool VerifyCurrentPinIfConfigured()
    {
        var current = _settingsService.GetSnapshot();
        if (current.PinHash is null || current.PinSalt is null)
            return true;

        var win = new Window
        {
            Title = Title,
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD4, 0xD4, 0xD4))
        };

        var bg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0x25, 0x26));
        var fg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD4, 0xD4, 0xD4));
        var panel = new StackPanel { Margin = new Thickness(14) };
        var pinBox = new PasswordBox { Background = bg, Foreground = fg, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 6, 0, 10) };
        var okBtn = new Button { Content = "OK", Width = 80, HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };

        panel.Children.Add(new TextBlock { Text = "Enter current PIN to continue:" });
        panel.Children.Add(pinBox);
        panel.Children.Add(okBtn);
        win.Content = panel;
        okBtn.Click += (_, _) => win.DialogResult = true;
        pinBox.Focus();

        if (win.ShowDialog() != true)
            return false;

        var entered = pinBox.Password;
        pinBox.Clear();

        if (Application.Current is App app)
        {
            if (app.TryVerifyPinWithCooldown(entered, out var cooldownSecs))
                return true;

            var msg = cooldownSecs > 0
                ? $"Too many failed attempts. Try again in {cooldownSecs}s."
                : (Application.Current?.TryFindResource("Lock_IncorrectPin") as string ?? "Incorrect PIN. Please try again.");
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (SettingsService.VerifyPin(entered, current.PinHash, current.PinSalt))
            return true;

        MessageBox.Show(this, Application.Current?.TryFindResource("Lock_IncorrectPin") as string ?? "Incorrect PIN. Please try again.",
            Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void OnSetPinClick(object sender, RoutedEventArgs e)
    {
        var newPin = NewPinBox.Password;
        var confirmPin = ConfirmPinBox.Password;

        if (!IsValidPin(newPin, out var pinError))
        {
            MessageBox.Show(this, pinError, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            NewPinBox.Focus();
            return;
        }

        if (newPin != confirmPin)
        {
            var msg = Application.Current?.TryFindResource("Settings_PinMismatch") as string
                ?? "PINs do not match.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            ConfirmPinBox.Focus();
            return;
        }

        if (!VerifyCurrentPinIfConfigured())
            return;

        var updated = _settingsService.GetSnapshot();
        var (hash, salt) = SettingsService.CreatePinHash(newPin);
        updated.PinHash = hash;
        updated.PinSalt = salt;

        try
        {
            _settingsService.Save(updated);
        }
        catch (Exception ex)
        {
            var fmt = Application.Current?.TryFindResource("Settings_SaveFailed") as string
                ?? "Failed to save settings: {0}";
            MessageBox.Show(this, string.Format(CultureInfo.CurrentCulture, fmt, ex.Message),
                Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        NewPinBox.Clear();
        ConfirmPinBox.Clear();
        UpdatePinStatus(pinIsSet: true);

        var successMsg = Application.Current?.TryFindResource("Settings_PinSaved") as string
            ?? "PIN saved successfully.";
        MessageBox.Show(this, successMsg, Title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnRemovePinClick(object sender, RoutedEventArgs e)
    {
        if (!VerifyCurrentPinIfConfigured())
            return;

        var updated = _settingsService.GetSnapshot();
        updated.PinHash = null;
        updated.PinSalt = null;

        try
        {
            _settingsService.Save(updated);
        }
        catch (Exception ex)
        {
            var fmt = Application.Current?.TryFindResource("Settings_SaveFailed") as string
                ?? "Failed to save settings: {0}";
            MessageBox.Show(this, string.Format(CultureInfo.CurrentCulture, fmt, ex.Message),
                Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        UpdatePinStatus(pinIsSet: false);

        var msg = Application.Current?.TryFindResource("Settings_PinRemoved") as string ?? "PIN removed.";
        MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var daysText = AutoClearDaysBox.Text.Trim();
        if (!int.TryParse(daysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ||
            days < 0 ||
            days > 36500)
        {
            var msg = Application.Current?.TryFindResource("Settings_InvalidAutoClearDays") as string
                ?? "Please enter a whole number of days between 0 and 36500.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            AutoClearDaysBox.Focus();
            AutoClearDaysBox.SelectAll();
            return;
        }

        var quickPasteHotkey = QuickPasteHotkeyBox.Text.Trim();
        if (!GlobalHotkeyService.TryParseHotkey(quickPasteHotkey, out _, out _))
        {
            var msg = Application.Current?.TryFindResource("Settings_InvalidHotkey") as string
                ?? "Invalid hotkey format. Use modifiers + key, e.g. Ctrl+Shift+V.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            QuickPasteHotkeyBox.Focus();
            QuickPasteHotkeyBox.SelectAll();
            return;
        }

        var mainWindowHotkey = MainWindowHotkeyBox.Text.Trim();
        if (!GlobalHotkeyService.TryParseHotkey(mainWindowHotkey, out _, out _))
        {
            var msg = Application.Current?.TryFindResource("Settings_InvalidHotkey") as string
                ?? "Invalid hotkey format. Use modifiers + key, e.g. Ctrl+Shift+M.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            MainWindowHotkeyBox.Focus();
            MainWindowHotkeyBox.SelectAll();
            return;
        }

        var ocrSnipHotkey = OcrSnipHotkeyBox.Text.Trim();
        if (!GlobalHotkeyService.TryParseHotkey(ocrSnipHotkey, out _, out _))
        {
            var msg = Application.Current?.TryFindResource("Settings_InvalidHotkey") as string
                ?? "Invalid hotkey format. Use modifiers + key, e.g. Ctrl+Shift+O.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            OcrSnipHotkeyBox.Focus();
            OcrSnipHotkeyBox.SelectAll();
            return;
        }

        var promptPaletteHotkey = PromptPaletteHotkeyBox.Text.Trim();
        if (!GlobalHotkeyService.TryParseHotkey(promptPaletteHotkey, out _, out _))
        {
            var msg = Application.Current?.TryFindResource("Settings_InvalidHotkey") as string
                ?? "Invalid hotkey format. Use modifiers + key, e.g. Ctrl+Shift+P.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            PromptPaletteHotkeyBox.Focus();
            PromptPaletteHotkeyBox.SelectAll();
            return;
        }

        var distinctHotkeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            quickPasteHotkey, mainWindowHotkey, ocrSnipHotkey, promptPaletteHotkey
        };
        if (distinctHotkeys.Count < 4)
        {
            var msg = Application.Current?.TryFindResource("Settings_DuplicateHotkey") as string
                ?? "All global hotkeys must be different.";
            MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            QuickPasteHotkeyBox.Focus();
            QuickPasteHotkeyBox.SelectAll();
            return;
        }

        var scale = 1.0;
        if (FontScaleCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScale))
        {
            scale = parsedScale;
        }

        var excluded = ExcludedAppsBox.Text
            .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var customRedact = CustomRedactTermsBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        SecretDetector.ConfigureCustomTerms(customRedact);

        var current = _settingsService.GetSnapshot();

        var language = current.Language;
        if (LanguageCombo.SelectedItem is ComboBoxItem langItem && langItem.Tag is string lang && !string.IsNullOrWhiteSpace(lang))
            language = lang;

        var theme = current.Theme;
        if (ThemeCombo.SelectedItem is ComboBoxItem themeItem && themeItem.Tag is string selectedTheme && !string.IsNullOrWhiteSpace(selectedTheme))
            theme = selectedTheme;

        var maxHistoryItems = current.MaxHistoryItems;
        if (MaxHistoryCombo.SelectedItem is ComboBoxItem maxItem && maxItem.Tag is string maxTag &&
            int.TryParse(maxTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHist))
        {
            maxHistoryItems = maxHist <= 0
                ? UnlimitedMaxHistoryItems
                : Math.Max(MinMaxHistoryItems, maxHist);
        }

        var maxImageWidth = current.MaxImageWidth;
        if (MaxImageWidthCombo.SelectedItem is ComboBoxItem imgWidthItem && imgWidthItem.Tag is string imgWidthTag &&
            int.TryParse(imgWidthTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedImgWidth))
        {
            maxImageWidth = Math.Max(0, parsedImgWidth);
        }
        ClipboardMonitorService.ConfigureMaxImageWidth(maxImageWidth);

        var autoLockMinutes = current.AutoLockMinutes;
        if (AutoLockCombo.SelectedItem is ComboBoxItem lockItem && lockItem.Tag is string lockTag &&
            int.TryParse(lockTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var autoLock))
        {
            autoLockMinutes = Math.Max(0, autoLock);
        }

        var updated = new AppSettings
        {
            AutoStartWithWindows = AutoStartCheck.IsChecked == true,
            StartHiddenToTray = StartHiddenCheck.IsChecked == true,
            DoubleClickTrayToToggle = DoubleClickTrayCheck.IsChecked == true,
            CaptureHistory = CaptureHistoryCheck.IsChecked == true,
            AutoStarOnDoubleCopy = AutoStarCheck.IsChecked == true,
            ExcludedApps = excluded,
            CustomRedactTerms = customRedact,
            AutoClearDays = days,
            UiFontScale = scale,
            IncludeImagesInBackup = IncludeImagesCheck.IsChecked == true,
            AutoBackupBeforeRestore = AutoBackupBeforeRestoreCheck.IsChecked == true,
            AutoBackupEvery7Days = AutoBackupEvery7DaysCheck.IsChecked == true,
            LastBackupUtc = current.LastBackupUtc,
            PlayToastSound = PlayToastSoundCheck.IsChecked == true,
            EnableOcr = EnableOcrCheck.IsChecked == true,
            CleanTrackingUrlsFromBrowsers = CleanBrowserUrlsCheck.IsChecked == true,
            TrimTerminalCaptures = TrimTerminalCheck.IsChecked == true,
            Language = language,
            Theme = theme,
            DataDirectory = string.IsNullOrWhiteSpace(DataDirectoryBox.Text) ? null : DataDirectoryBox.Text.Trim(),
            MaxHistoryItems = maxHistoryItems,
            MaxImageWidth = maxImageWidth,
            AutoLockMinutes = autoLockMinutes,
            PinHash = current.PinHash,
            PinSalt = current.PinSalt,
            QuickPasteHotkey = quickPasteHotkey,
            MainWindowHotkey = mainWindowHotkey,
            OcrSnipHotkey = ocrSnipHotkey,
            PromptPaletteHotkey = promptPaletteHotkey,
            LocalAiModel = current.LocalAiModel,
            AutoDeleteSensitiveClips = AutoDeleteSensitiveCheck.IsChecked == true,
            AutoDeduplicateHistory = AutoDeduplicateCheck.IsChecked == true,
            AutoClearClipboardSecrets = AutoClearClipboardCheck.IsChecked == true,
            BlurOnFocusLoss = BlurOnFocusLossCheck.IsChecked == true,
            ManageWindowsClipboardHistory = ManageWinClipboardCheck.IsChecked == true,
        };

        try
        {
            _settingsService.Save(updated);
        }
        catch (Exception ex)
        {
            var fmt = Application.Current?.TryFindResource("Settings_SaveFailed") as string
                ?? "Failed to save settings: {0}";
            string message;
            try
            {
                message = string.Format(CultureInfo.CurrentCulture, fmt, ex.Message);
            }
            catch (FormatException)
            {
                message = $"{fmt} {ex.Message}";
            }
            MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        (Application.Current as App)?.SetLanguage(updated.Language);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static void SelectComboByTag(ComboBox combo, string tagValue, int fallbackIndex)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag as string, tagValue, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > fallbackIndex)
            combo.SelectedIndex = fallbackIndex;
    }

    private void OnBrowseDataDirClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Data & Sync Folder"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            DataDirectoryBox.Text = dlg.FolderName;
        }
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(this,
            "Delete all unpinned, unstarred clipboard history? This cannot be undone.",
            "SmartClipVault", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
            return;

        if (Application.Current is App app)
        {
            if (app.MainWindow is MainWindow mw)
                mw.ClearUnpinnedHistoryFromSettings();
            else
                app.GetDatabaseService()?.ClearUnpinnedHistory();
        }
        ToastWindow.ShowToast("History cleared!");
    }

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        var current = _settingsService.GetSnapshot();
        defaults.PinHash = current.PinHash;
        defaults.PinSalt = current.PinSalt;
        LoadFromSettings(defaults);
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
            await app.CheckForUpdatesAsync().ConfigureAwait(true);
    }
}
