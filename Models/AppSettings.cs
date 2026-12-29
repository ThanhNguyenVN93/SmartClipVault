using System;
using System.Collections.Generic;

namespace SmartClipVault.Models;

public sealed class AppSettings
{
    public bool AutoStartWithWindows { get; set; }
    public bool StartHiddenToTray { get; set; }
    public bool DoubleClickTrayToToggle { get; set; } = true;
    public bool CaptureHistory { get; set; } = true;
    public List<string> ExcludedApps { get; set; } = ["KeePass", "Bitwarden", "1Password"];
    public int AutoClearDays { get; set; }
    public bool AutoStarOnDoubleCopy { get; set; }
    public double UiFontScale { get; set; } = 1.0;
    public bool IncludeImagesInBackup { get; set; } = true;
    public bool AutoBackupBeforeRestore { get; set; } = true;
    public bool AutoBackupEvery7Days { get; set; } = true;
    public DateTime? LastBackupUtc { get; set; }
    public bool PlayToastSound { get; set; } = true;
    public string Language { get; set; } = "en";
    public int MaxHistoryItems { get; set; } = 1000;
    public int MaxImageWidth { get; set; } = 0;
    public bool EnableOcr { get; set; } = true;
    public int AutoLockMinutes { get; set; } = 0;
    public string Theme { get; set; } = "Dark";
    public string? DataDirectory { get; set; }
    public string? PinHash { get; set; }
    public string? PinSalt { get; set; }
    public string QuickPasteHotkey { get; set; } = "Ctrl+Shift+V";
    public string MainWindowHotkey { get; set; } = "Ctrl+Shift+M";
    public string OcrSnipHotkey { get; set; } = "Ctrl+Shift+O";
    public string PromptPaletteHotkey { get; set; } = "Ctrl+Shift+P";
    public string LocalAiModel { get; set; } = "qwen2.5:0.5b";
    public bool AutoDeleteSensitiveClips { get; set; }
    public bool AutoClearClipboardSecrets { get; set; } = true;
    public bool BlurOnFocusLoss { get; set; }
    public bool CleanTrackingUrlsFromBrowsers { get; set; } = true;
    public bool TrimTerminalCaptures { get; set; } = true;
    public bool AutoDeduplicateHistory { get; set; }
    public bool ManageWindowsClipboardHistory { get; set; } = true;
    public List<string> CustomRedactTerms { get; set; } = [];
}
