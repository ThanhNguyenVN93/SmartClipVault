using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class StickyNoteWindow : Window
{
    private readonly string? _text;
    private readonly BitmapSource? _image;

    public StickyNoteWindow(string text)
    {
        InitializeComponent();
        _text = text;
        NoteTextBox.Text = text;
        NoteTextBox.Visibility = Visibility.Visible;
    }

    public StickyNoteWindow(BitmapSource image)
    {
        InitializeComponent();
        _image = image;
        NoteImage.Source = image;
        ImageScrollViewer.Visibility = Visibility.Visible;
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_text is not null && PasteHelper.TrySetClipboardText(_text))
            ToastWindow.ShowToast("Copied sticky note!");
        else if (_image is not null && PasteHelper.TrySetClipboardImage(_image))
            ToastWindow.ShowToast("Copied sticky image!");
    }

    private void OnToggleOpacityClick(object sender, RoutedEventArgs e)
    {
        Opacity = Opacity < 0.9 ? 1.0 : 0.75;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
