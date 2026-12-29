using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class PromptVariablesWindow : Window
{
    private readonly string _template;
    private readonly string? _currentClip;
    private readonly IReadOnlyList<PromptVariable> _variables;
    private readonly Func<string, string?>? _includeResolver;
    private readonly Func<string, string?>? _boardResolver;
    private readonly Func<int, string?>? _indexedClipResolver;
    private readonly Func<string?>? _starredResolver;
    private readonly Dictionary<string, string> _rememberedValues;
    private readonly Dictionary<string, Func<string>> _valueGetters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<string>> _valueSetters = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Dictionary<string, string>> _profiles;
    private UIElement? _firstInput;

    public string? ExpandedResult { get; private set; }
    public bool ChainRequested { get; private set; }

    public PromptVariablesWindow(
        string template,
        string? currentClip,
        IReadOnlyList<PromptVariable> variables,
        Func<string, string?>? includeResolver = null,
        Func<string, string?>? boardResolver = null,
        Func<int, string?>? indexedClipResolver = null,
        Func<string?>? starredResolver = null)
    {
        InitializeComponent();
        _template = template;
        _currentClip = currentClip;
        _variables = variables;
        _includeResolver = includeResolver;
        _boardResolver = boardResolver;
        _indexedClipResolver = indexedClipResolver;
        _starredResolver = starredResolver;
        _rememberedValues = PromptMemoryService.Load();
        _profiles = PromptMemoryService.LoadProfiles();

        var warnings = PlaceholderService.ValidateTemplate(_template, _includeResolver, _boardResolver);
        if (warnings.Count > 0)
        {
            ValidationText.Text = string.Join(Environment.NewLine, warnings);
            ValidationBanner.Visibility = Visibility.Visible;
        }

        BuildFields();
        RefreshProfilesCombo();
        UpdatePreview();

        Loaded += (_, _) =>
        {
            if (_firstInput is not null)
                _firstInput.Focus();
        };
    }

    public static string? PromptAndExpand(
        Window? owner,
        string template,
        string? currentClip,
        Func<string, string?>? includeResolver = null,
        Func<string, string?>? boardResolver = null,
        Func<int, string?>? indexedClipResolver = null,
        Func<string?>? starredResolver = null)
        => PromptAndExpand(owner, template, currentClip, out _, includeResolver, boardResolver, indexedClipResolver, starredResolver);

    public static string? PromptAndExpand(
        Window? owner,
        string template,
        string? currentClip,
        out bool chainRequested,
        Func<string, string?>? includeResolver = null,
        Func<string, string?>? boardResolver = null,
        Func<int, string?>? indexedClipResolver = null,
        Func<string?>? starredResolver = null)
    {
        chainRequested = false;
        var variables = PlaceholderService.ParseVariables(template, includeResolver);
        if (variables.Count == 0)
            return PlaceholderService.Expand(template, currentClip, null, includeResolver, boardResolver, indexedClipResolver, starredResolver);

        var dlg = new PromptVariablesWindow(template, currentClip, variables, includeResolver, boardResolver, indexedClipResolver, starredResolver);
        if (owner is not null && owner.IsVisible)
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (dlg.ShowDialog() == true)
        {
            chainRequested = dlg.ChainRequested;
            return dlg.ExpandedResult;
        }
        return null;
    }

    private void BuildFields()
    {
        var labelBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
        var textBoxStyle = (Style)FindResource("VarTextBox");

        foreach (var v in _variables)
        {
            var container = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var labelPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            labelPanel.Children.Add(new TextBlock
            {
                Text = v.Label,
                Foreground = labelBrush,
                FontWeight = FontWeights.Medium
            });
            if (v.IsRequired)
            {
                labelPanel.Children.Add(new TextBlock
                {
                    Text = " *",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0x87, 0x71)),
                    FontWeight = FontWeights.Bold
                });
            }
            container.Children.Add(labelPanel);

            _rememberedValues.TryGetValue(v.Key, out var remembered);

            if (v.Kind == PromptVariableKind.Select)
            {
                var initial = !string.IsNullOrEmpty(remembered) &&
                              v.Options.Contains(remembered, StringComparer.Ordinal)
                    ? remembered
                    : v.DefaultValue;

                var combo = new ComboBox
                {
                    ItemsSource = v.Options,
                    SelectedItem = initial,
                    Padding = new Thickness(6, 4, 6, 4)
                };
                if (combo.SelectedIndex < 0 && v.Options.Count > 0)
                    combo.SelectedIndex = 0;

                combo.SelectionChanged += (_, _) => UpdatePreview();
                container.Children.Add(combo);
                _valueGetters[v.Key] = () => combo.SelectedItem?.ToString() ?? v.DefaultValue;
                _valueSetters[v.Key] = val =>
                {
                    if (v.Options.Contains(val, StringComparer.Ordinal))
                        combo.SelectedItem = val;
                };
                _firstInput ??= combo;
            }
            else if (v.Kind == PromptVariableKind.Multiline)
            {
                var tb = new TextBox
                {
                    Style = textBoxStyle,
                    Text = !string.IsNullOrEmpty(remembered) ? remembered : v.DefaultValue,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    Height = 72,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                tb.TextChanged += (_, _) => UpdatePreview();
                container.Children.Add(tb);
                _valueGetters[v.Key] = () => tb.Text;
                _valueSetters[v.Key] = val => tb.Text = val;
                _firstInput ??= tb;
            }
            else
            {
                var tb = new TextBox
                {
                    Style = textBoxStyle,
                    Text = !string.IsNullOrEmpty(remembered) ? remembered : v.DefaultValue
                };
                tb.TextChanged += (_, _) => UpdatePreview();
                container.Children.Add(tb);
                _valueGetters[v.Key] = () => tb.Text;
                _valueSetters[v.Key] = val => tb.Text = val;
                _firstInput ??= tb;
            }

            FieldsPanel.Children.Add(container);
        }
    }

    private Dictionary<string, string> CollectValues()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _valueGetters)
            values[kv.Key] = kv.Value();
        return values;
    }

    private string BuildFinalText(Dictionary<string, string> values, out int redactedCount)
    {
        var expanded = PlaceholderService.Expand(_template, _currentClip, values, _includeResolver, _boardResolver, _indexedClipResolver, _starredResolver);
        if (SafeRedactCheckBox.IsChecked == true)
            return SecretDetector.Redact(expanded, out redactedCount);

        redactedCount = 0;
        return expanded;
    }

    private void RefreshProfilesCombo(string? selectName = null)
    {
        _profiles = PromptMemoryService.LoadProfiles();
        ProfileCombo.Items.Clear();
        foreach (var name in _profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var item = new ComboBoxItem { Content = name, Tag = name };
            ProfileCombo.Items.Add(item);
            if (!string.IsNullOrEmpty(selectName) && string.Equals(name, selectName, StringComparison.OrdinalIgnoreCase))
                ProfileCombo.SelectedItem = item;
        }
        DeleteProfileButton.Visibility = ProfileCombo.SelectedItem is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is ComboBoxItem { Tag: string name } &&
            _profiles.TryGetValue(name, out var profileValues))
        {
            foreach (var kv in profileValues)
            {
                if (_valueSetters.TryGetValue(kv.Key, out var setter))
                    setter(kv.Value);
            }
            DeleteProfileButton.Visibility = Visibility.Visible;
            UpdatePreview();
        }
        else
        {
            DeleteProfileButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSaveProfileClick(object sender, RoutedEventArgs e)
    {
        var promptWin = new Window
        {
            Title = "Save Profile",
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4))
        };
        var panel = new StackPanel { Margin = new Thickness(12) };
        var box = new TextBox { Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26)), Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4)), Padding = new Thickness(6, 4, 6, 4) };
        if (ProfileCombo.SelectedItem is ComboBoxItem { Tag: string currentName })
            box.Text = currentName;
        var okBtn = new Button { Content = "OK", Width = 70, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        okBtn.Click += (_, _) => promptWin.DialogResult = true;
        panel.Children.Add(new TextBlock { Text = "Profile name:", Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(box);
        panel.Children.Add(okBtn);
        promptWin.Content = panel;
        box.Focus();

        if (promptWin.ShowDialog() == true && !string.IsNullOrWhiteSpace(box.Text))
        {
            var profileName = box.Text.Trim();
            PromptMemoryService.SaveProfile(profileName, FilterNonSensitiveValues(CollectValues()));
            RefreshProfilesCombo(profileName);
        }
    }

    private void OnDeleteProfileClick(object sender, RoutedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is ComboBoxItem { Tag: string name })
        {
            PromptMemoryService.DeleteProfile(name);
            RefreshProfilesCombo();
        }
    }

    private void UpdatePreview()
    {
        var values = CollectValues();
        var missingRequired = _variables.Any(v =>
            v.IsRequired &&
            (!values.TryGetValue(v.Key, out var val) || string.IsNullOrWhiteSpace(val)));
        ApplyButton.IsEnabled = !missingRequired;
        ChainButton.IsEnabled = !missingRequired;
        AskLocalAiButton.IsEnabled = !missingRequired;

        var preview = BuildFinalText(values, out var redactedCount);
        PreviewText.Text = preview;

        var charCount = preview.Length;
        var approxTokens = charCount == 0 ? 0 : Math.Max(1, (charCount + 3) / 4);
        var statsFmt = TryFindResource("PromptVars_StatsFormat") as string ?? "{0} chars · ~{1} tokens";
        var statsText = string.Format(statsFmt, charCount, approxTokens);

        int budget = 0;
        if (TokenBudgetCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out var parsedBudget))
        {
            budget = parsedBudget;
        }

        if (budget > 0 && approxTokens > budget)
        {
            PreviewStatsText.Text = $"{statsText}  (! > {budget / 1024}K)";
            PreviewStatsText.Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0x87, 0x71));
        }
        else
        {
            PreviewStatsText.Text = statsText;
            PreviewStatsText.Foreground = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
        }

        if (redactedCount > 0)
        {
            var redactFmt = TryFindResource("PromptVars_RedactedCount") as string ?? "{0} secret(s) redacted";
            RedactedBadgeText.Text = string.Format(redactFmt, redactedCount);
            RedactedBadgeText.Visibility = Visibility.Visible;
        }
        else
        {
            RedactedBadgeText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSafeRedactChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            UpdatePreview();
    }

    private void OnTokenBudgetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            UpdatePreview();
    }

    private static Dictionary<string, string> FilterNonSensitiveValues(Dictionary<string, string> values)
        => values
            .Where(kv => !SecretDetector.IsSensitive(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (!ApplyButton.IsEnabled)
            return;

        var values = CollectValues();
        PromptMemoryService.SaveValues(FilterNonSensitiveValues(values));
        ExpandedResult = BuildFinalText(values, out _);
        ChainRequested = false;
        DialogResult = true;
    }

    private void OnAskLocalAiClick(object sender, RoutedEventArgs e)
    {
        if (!AskLocalAiButton.IsEnabled)
            return;

        var values = CollectValues();
        PromptMemoryService.SaveValues(FilterNonSensitiveValues(values));
        var expanded = BuildFinalText(values, out _);
        if (Application.Current is App app)
            app.ShowLocalAiWindow(this, expanded);
    }

    private void OnApplyAndChainClick(object sender, RoutedEventArgs e)
    {
        if (!ChainButton.IsEnabled)
            return;

        var values = CollectValues();
        PromptMemoryService.SaveValues(FilterNonSensitiveValues(values));
        ExpandedResult = BuildFinalText(values, out _);
        ChainRequested = true;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            return;
        }

        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            OnApplyClick(sender, e);
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (Keyboard.FocusedElement is TextBox tb && tb.AcceptsReturn)
                return;
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase)
                return;
            if (Keyboard.FocusedElement is DependencyObject d && IsInsideOpenComboBox(d))
                return;
            e.Handled = true;
            OnApplyClick(sender, e);
        }
    }

    private static bool IsInsideOpenComboBox(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is ComboBox cb)
                return cb.IsDropDownOpen;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
}
