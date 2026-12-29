using System;
using System.Windows;
using System.Windows.Input;

namespace SmartClipVault.Views;

public partial class SequenceHudWindow : Window
{
    public event EventHandler? SkipRequested;
    public event EventHandler? ClearRequested;

    private bool _positioned;

    public SequenceHudWindow()
    {
        InitializeComponent();
    }

    public void UpdateState(int remainingCount, string nextPreview)
    {
        if (remainingCount <= 0)
        {
            if (IsVisible)
                Hide();
            return;
        }

        CountBadge.Text = $"Queue ({remainingCount})";
        PreviewText.Text = nextPreview.ReplaceLineEndings(" ").Trim();

        if (!_positioned)
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - 436;
            Top = area.Bottom - 64;
            _positioned = true;
        }

        if (!IsVisible)
            Show();
    }

    private void OnDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
        => SkipRequested?.Invoke(this, EventArgs.Empty);

    private void OnClearClick(object sender, RoutedEventArgs e)
        => ClearRequested?.Invoke(this, EventArgs.Empty);
}
