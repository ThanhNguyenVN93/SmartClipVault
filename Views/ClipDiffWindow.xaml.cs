using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SmartClipVault.Models;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class ClipDiffWindow : Window
{
    public enum DiffAction
    {
        None,
        DeleteOlder,
        Merged
    }

    private sealed record DiffRow(string DisplayLine, Brush RowBackground, Brush RowForeground);

    private static readonly Brush UnchangedBg = Brushes.Transparent;
    private static readonly Brush AddedBg = CreateFrozenBrush(0x1E, 0x3A, 0x29);
    private static readonly Brush RemovedBg = CreateFrozenBrush(0x3F, 0x22, 0x24);
    private static readonly Brush UnchangedFg = CreateFrozenBrush(0xBB, 0xBB, 0xBB);
    private static readonly Brush AddedFg = CreateFrozenBrush(0x98, 0xC3, 0x79);
    private static readonly Brush RemovedFg = CreateFrozenBrush(0xE0, 0x6C, 0x75);
    private static readonly Brush SameBadgeBg = CreateFrozenBrush(0x1E, 0x46, 0x2E);
    private static readonly Brush DiffBadgeBg = CreateFrozenBrush(0x4A, 0x38, 0x1E);

    private readonly ClipItem _newerClip;
    private readonly ClipItem _olderClip;

    public DiffAction ResultAction { get; private set; } = DiffAction.None;
    public long? ClipIdToDelete { get; private set; }
    public string? MergedText { get; private set; }

    public ClipDiffWindow(ClipItem clipA, ClipItem clipB)
    {
        InitializeComponent();

        // Order so newerClip is first, olderClip is second.
        if (clipA.CreatedAt >= clipB.CreatedAt)
        {
            _newerClip = clipA;
            _olderClip = clipB;
        }
        else
        {
            _newerClip = clipB;
            _olderClip = clipA;
        }

        LeftMetaText.Text = $"A (Newer): #{_newerClip.Id} · {_newerClip.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        RightMetaText.Text = $"B (Older): #{_olderClip.Id} · {_olderClip.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        RefreshDiff();
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void RefreshDiff()
    {
        var ignoreWs = IgnoreWhitespaceCheckBox.IsChecked == true;
        var areSame = ClipDiffService.AreEquivalent(
            _newerClip.TextContent,
            _olderClip.TextContent,
            ignoreWhitespace: ignoreWs,
            ignoreCase: false);

        var lines = ClipDiffService.ComputeLineDiff(
            _newerClip.TextContent,
            _olderClip.TextContent,
            ignoreWhitespace: ignoreWs,
            ignoreCase: false);

        var rows = new List<DiffRow>(lines.Count);
        var diffCount = 0;
        foreach (var line in lines)
        {
            switch (line.Kind)
            {
                case DiffLineKind.Added:
                    diffCount++;
                    rows.Add(new DiffRow($"+ {line.Text}", AddedBg, AddedFg));
                    break;
                case DiffLineKind.Removed:
                    diffCount++;
                    rows.Add(new DiffRow($"- {line.Text}", RemovedBg, RemovedFg));
                    break;
                default:
                    rows.Add(new DiffRow($"  {line.Text}", UnchangedBg, UnchangedFg));
                    break;
            }
        }

        DiffListBox.ItemsSource = rows;

        if (areSame)
        {
            StatusBadge.Background = SameBadgeBg;
            StatusBadgeText.Foreground = AddedFg;
            StatusBadgeText.Text = TryFindResource("Diff_StatusSame") as string ?? "✓ Identical content";
            DeleteDuplicateButton.IsEnabled = true;
            DeleteDuplicateButton.Visibility = Visibility.Visible;
        }
        else
        {
            StatusBadge.Background = DiffBadgeBg;
            StatusBadgeText.Foreground = CreateFrozenBrush(0xE5, 0xC0, 0x7B);
            var simPct = (int)Math.Round(ClipDiffService.ComputeSimilarity(_newerClip.TextContent, _olderClip.TextContent) * 100);
            var fmt = TryFindResource("Diff_StatusDifferent") as string ?? "≠ {0} differing line(s)";
            StatusBadgeText.Text = $"{string.Format(fmt, diffCount)} · {simPct}%";
            DeleteDuplicateButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCompareOptionChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            RefreshDiff();
    }

    private void OnDeleteDuplicateClick(object sender, RoutedEventArgs e)
    {
        ClipIdToDelete = _olderClip.Id;
        ResultAction = DiffAction.DeleteOlder;
        DialogResult = true;
    }

    private void OnDeleteOlderClick(object sender, RoutedEventArgs e)
    {
        ClipIdToDelete = _olderClip.Id;
        ResultAction = DiffAction.DeleteOlder;
        DialogResult = true;
    }

    private void OnMergeCopyClick(object sender, RoutedEventArgs e)
    {
        MergedText = ClipDiffService.Merge(new[] { _newerClip.TextContent, _olderClip.TextContent });
        ResultAction = DiffAction.Merged;
        DialogResult = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }
}
