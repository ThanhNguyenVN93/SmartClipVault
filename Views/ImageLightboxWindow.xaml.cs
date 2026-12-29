using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class ImageLightboxWindow : Window
{
    private enum ToolMode { Redact, Crop }

    private static readonly Brush ActiveBtnBg = CreateFrozenBrush(0x0E, 0x63, 0x9C);
    private static readonly Brush InactiveBtnBg = CreateFrozenBrush(0x2D, 0x2D, 0x30);
    private static readonly Brush RedactStroke = CreateFrozenBrush(0xF4, 0x87, 0x71);
    private static readonly Brush RedactFill = CreateFrozenBrush(0xAA, 0x00, 0x00, 0x00);
    private static readonly Brush CropStroke = CreateFrozenBrush(0x00, 0x7A, 0xCC);
    private static readonly Brush CropFill = CreateFrozenBrush(0x33, 0x00, 0x7A, 0xCC);

    private readonly BitmapSource _originalImage;
    private readonly Action<BitmapSource>? _onSaveToVault;
    private BitmapSource _baseImage;
    private readonly List<Rect> _redactRects = [];
    private ToolMode _mode = ToolMode.Redact;
    private Point _dragStart;
    private bool _isDragging;

    public ImageLightboxWindow(BitmapSource image, string? metaSummary = null, Action<BitmapSource>? onSaveToVault = null)
    {
        InitializeComponent();
        _originalImage = image;
        _baseImage = image;
        _onSaveToVault = onSaveToVault;

        if (_onSaveToVault is null)
            SaveToVaultBtn.Visibility = Visibility.Collapsed;

        DisplayImage.Source = image;
        DisplayImage.Width = image.PixelWidth;
        DisplayImage.Height = image.PixelHeight;
        DisplayImage.Stretch = Stretch.Fill;
        RedactCanvas.Width = image.PixelWidth;
        RedactCanvas.Height = image.PixelHeight;

        if (!string.IsNullOrWhiteSpace(metaSummary))
            InfoText.Text = $"{metaSummary}  ·  Ctrl+Wheel zoom";
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        => CreateFrozenBrush(0xFF, r, g, b);

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private void SetMode(ToolMode mode)
    {
        _mode = mode;
        RedactModeBtn.Background = mode == ToolMode.Redact ? ActiveBtnBg : InactiveBtnBg;
        CropModeBtn.Background = mode == ToolMode.Crop ? ActiveBtnBg : InactiveBtnBg;
        DragRect.Stroke = mode == ToolMode.Redact ? RedactStroke : CropStroke;
        DragRect.Fill = mode == ToolMode.Redact ? RedactFill : CropFill;
    }

    private void OnRedactModeClick(object sender, RoutedEventArgs e) => SetMode(ToolMode.Redact);
    private void OnCropModeClick(object sender, RoutedEventArgs e) => SetMode(ToolMode.Crop);

    private BitmapSource GetCurrentRenderedBitmap()
    {
        if (_redactRects.Count == 0)
            return _baseImage;

        int w = _baseImage.PixelWidth;
        int h = _baseImage.PixelHeight;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(_baseImage, new Rect(0, 0, w, h));
            foreach (var r in _redactRects)
                dc.DrawRectangle(Brushes.Black, null, r);
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private void RenderCurrent()
    {
        DisplayImage.Source = GetCurrentRenderedBitmap();
        DisplayImage.Width = _baseImage.PixelWidth;
        DisplayImage.Height = _baseImage.PixelHeight;
        RedactCanvas.Width = _baseImage.PixelWidth;
        RedactCanvas.Height = _baseImage.PixelHeight;
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(RedactCanvas);
        _isDragging = true;
        RedactCanvas.CaptureMouse();

        Canvas.SetLeft(DragRect, _dragStart.X);
        Canvas.SetTop(DragRect, _dragStart.Y);
        DragRect.Width = 0;
        DragRect.Height = 0;
        DragRect.Visibility = Visibility.Visible;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var cur = e.GetPosition(RedactCanvas);
        Canvas.SetLeft(DragRect, Math.Min(_dragStart.X, cur.X));
        Canvas.SetTop(DragRect, Math.Min(_dragStart.Y, cur.Y));
        DragRect.Width = Math.Abs(cur.X - _dragStart.X);
        DragRect.Height = Math.Abs(cur.Y - _dragStart.Y);
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        RedactCanvas.ReleaseMouseCapture();
        DragRect.Visibility = Visibility.Collapsed;

        var end = e.GetPosition(RedactCanvas);
        var x = Math.Max(0, Math.Min(_dragStart.X, end.X));
        var y = Math.Max(0, Math.Min(_dragStart.Y, end.Y));
        var w = Math.Min(RedactCanvas.Width - x, Math.Abs(end.X - _dragStart.X));
        var h = Math.Min(RedactCanvas.Height - y, Math.Abs(end.Y - _dragStart.Y));

        if (w < 6 || h < 6)
            return;

        if (_mode == ToolMode.Redact)
        {
            _redactRects.Add(new Rect(x, y, w, h));
            RenderCurrent();
        }
        else
        {
            var rendered = GetCurrentRenderedBitmap();
            if (rendered.PixelWidth <= 0 || rendered.PixelHeight <= 0)
                return;

            int ix = Math.Clamp((int)Math.Floor(x), 0, rendered.PixelWidth - 1);
            int iy = Math.Clamp((int)Math.Floor(y), 0, rendered.PixelHeight - 1);
            int iw = Math.Clamp((int)Math.Round(w), 1, rendered.PixelWidth - ix);
            int ih = Math.Clamp((int)Math.Round(h), 1, rendered.PixelHeight - iy);

            var cropped = new CroppedBitmap(rendered, new Int32Rect(ix, iy, iw, ih));
            cropped.Freeze();
            _baseImage = cropped;
            _redactRects.Clear();
            RenderCurrent();
        }
    }

    private void OnUndoRedactClick(object sender, RoutedEventArgs e)
    {
        if (_redactRects.Count > 0)
        {
            _redactRects.RemoveAt(_redactRects.Count - 1);
            RenderCurrent();
        }
    }

    private void OnResetAllClick(object sender, RoutedEventArgs e)
    {
        _baseImage = _originalImage;
        _redactRects.Clear();
        RenderCurrent();
    }

    private void OnSaveToVaultClick(object sender, RoutedEventArgs e)
    {
        if (_onSaveToVault is null)
            return;

        var bmp = GetCurrentRenderedBitmap();
        _onSaveToVault(bmp);
        ToastWindow.ShowToast("Saved edited image to Vault!");
    }

    private void OnCopyImageClick(object sender, RoutedEventArgs e)
    {
        var bmp = GetCurrentRenderedBitmap();
        if (PasteHelper.TrySetClipboardImage(bmp))
            ToastWindow.ShowToast(_redactRects.Count > 0 ? "Copied redacted image!" : "Copied image!");
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => SetZoom(ImageScale.ScaleX * 1.25);
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => SetZoom(ImageScale.ScaleX / 1.25);
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => SetZoom(1.0);

    private void OnScrollerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            SetZoom(e.Delta > 0 ? ImageScale.ScaleX * 1.15 : ImageScale.ScaleX / 1.15);
        }
    }

    private void SetZoom(double scale)
    {
        var clamped = Math.Clamp(scale, 0.2, 5.0);
        ImageScale.ScaleX = clamped;
        ImageScale.ScaleY = clamped;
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
