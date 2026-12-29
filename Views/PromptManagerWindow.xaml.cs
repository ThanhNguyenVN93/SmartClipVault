using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SmartClipVault.Data;
using SmartClipVault.Models;

namespace SmartClipVault.Views;

public partial class PromptManagerWindow : Window
{
    private sealed record PromptRow(SavedPrompt Prompt, string TitleLine, string MetaLine, string UseText);

    private readonly DatabaseService _db;
    private List<SavedPrompt> _allPrompts = [];

    public bool Changed { get; private set; }

    public PromptManagerWindow(DatabaseService db)
    {
        InitializeComponent();
        _db = db;
        Loaded += async (_, _) => await RefreshListAsync().ConfigureAwait(true);
    }

    private async Task RefreshListAsync()
    {
        _allPrompts = await _db.GetSavedPromptsAsync().ConfigureAwait(true);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        IEnumerable<SavedPrompt> source = _allPrompts;
        if (!string.IsNullOrEmpty(q))
        {
            source = source.Where(p =>
                p.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Trigger.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Tags.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Content.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        PromptListBox.ItemsSource = source.Select(p =>
        {
            var pin = p.IsPinned ? "📌 " : string.Empty;
            var trig = string.IsNullOrWhiteSpace(p.Trigger) ? string.Empty : $"  [{p.Trigger}]";
            var tags = string.IsNullOrWhiteSpace(p.Tags) ? string.Empty : $"  {p.Tags}";
            var preview = p.Content.ReplaceLineEndings(" ").Trim();
            if (preview.Length > 80) preview = preview[..77] + "...";
            return new PromptRow(
                p,
                $"{pin}{p.Title}{trig}{tags}",
                $"{p.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {preview}",
                $"{p.UseCount}x");
        }).ToList();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private SavedPrompt? SelectedPrompt => (PromptListBox.SelectedItem as PromptRow)?.Prompt;

    private async void OnEditClick(object sender, RoutedEventArgs e)
    {
        var p = SelectedPrompt;
        if (p is null) return;

        var dlg = new Window
        {
            Title = $"Edit Prompt — {p.Title}",
            Width = 460,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4))
        };

        var bg = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26));
        var fg = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
        var panel = new DockPanel { Margin = new Thickness(12) };

        var btnBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var okBtn = new Button { Content = "Save", Width = 80, IsDefault = true };
        okBtn.Click += (_, _) => dlg.DialogResult = true;
        btnBar.Children.Add(okBtn);
        DockPanel.SetDock(btnBar, Dock.Bottom);
        panel.Children.Add(btnBar);

        var metaGrid = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var titleBox = new TextBox { Text = p.Title, Background = bg, Foreground = fg, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 6) };
        var trigBox = new TextBox { Text = p.Trigger, Background = bg, Foreground = fg, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 6) };
        var tagsBox = new TextBox { Text = p.Tags, Background = bg, Foreground = fg, Padding = new Thickness(6, 4, 6, 4) };
        metaGrid.Children.Add(new TextBlock { Text = "Title:" });
        metaGrid.Children.Add(titleBox);
        metaGrid.Children.Add(new TextBlock { Text = "Trigger (e.g. /rev):" });
        metaGrid.Children.Add(trigBox);
        metaGrid.Children.Add(new TextBlock { Text = "Tags:" });
        metaGrid.Children.Add(tagsBox);
        DockPanel.SetDock(metaGrid, Dock.Top);
        panel.Children.Add(metaGrid);

        var contentBox = new TextBox
        {
            Text = p.Content,
            Background = bg,
            Foreground = fg,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(6)
        };
        panel.Children.Add(contentBox);
        dlg.Content = panel;

        if (dlg.ShowDialog() == true &&
            !string.IsNullOrWhiteSpace(titleBox.Text) &&
            !string.IsNullOrWhiteSpace(contentBox.Text))
        {
            await _db.UpdateSavedPromptAsync(p.Id, titleBox.Text, contentBox.Text, trigBox.Text, tagsBox.Text, p.IsPinned).ConfigureAwait(true);
            Changed = true;
            await RefreshListAsync().ConfigureAwait(true);
        }
    }

    private async void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        var p = SelectedPrompt;
        if (p is null) return;

        await _db.SavePromptAsync($"{p.Title} (Copy)", p.Content, string.Empty, p.Tags, false).ConfigureAwait(true);
        Changed = true;
        await RefreshListAsync().ConfigureAwait(true);
    }

    private async void OnTogglePinClick(object sender, RoutedEventArgs e)
    {
        var p = SelectedPrompt;
        if (p is null) return;

        await _db.SetSavedPromptPinnedAsync(p.Id, !p.IsPinned).ConfigureAwait(true);
        Changed = true;
        await RefreshListAsync().ConfigureAwait(true);
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var p = SelectedPrompt;
        if (p is null) return;

        await _db.DeleteSavedPromptAsync(p.Id).ConfigureAwait(true);
        Changed = true;
        await RefreshListAsync().ConfigureAwait(true);
    }

    private async void OnDeleteUnusedClick(object sender, RoutedEventArgs e)
    {
        var unused = _allPrompts.Where(p => p.UseCount == 0 && !p.IsPinned).ToList();
        if (unused.Count == 0)
        {
            ToastWindow.ShowToast("No unused unpinned prompts.");
            return;
        }

        foreach (var p in unused)
            await _db.DeleteSavedPromptAsync(p.Id).ConfigureAwait(true);

        Changed = true;
        await RefreshListAsync().ConfigureAwait(true);
        ToastWindow.ShowToast($"Deleted {unused.Count} unused prompt(s).");
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
