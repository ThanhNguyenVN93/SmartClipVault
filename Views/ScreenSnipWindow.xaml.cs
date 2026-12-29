using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartClipVault.Views;

public enum SnipAction
{
    OcrText,
    CopyImage,
    PinSticky
}

public partial class ScreenSnipWindow : Window
{
    private const int SRCCOPY = 0x00CC0020;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    private static readonly Brush ActiveModeBg = CreateFrozenBrush(0x0E, 0x63, 0x9C);
    private static readonly Brush InactiveModeBg = CreateFrozenBrush(0x2D, 0x2D, 0x30);

    private Point _startDip;
    private bool _isDragging;
    private bool _isClosed;
    private bool _isDelaying;

    public byte[]? CapturedPngBytes { get; private set; }
    public SnipAction SelectedAction { get; private set; } = SnipAction.OcrText;

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public ScreenSnipWindow()
    {
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            return;
        }
        if (e.Key is Key.D1 or Key.NumPad1) { SetAction(SnipAction.OcrText); e.Handled = true; }
        else if (e.Key is Key.D2 or Key.NumPad2) { SetAction(SnipAction.CopyImage); e.Handled = true; }
        else if (e.Key is Key.D3 or Key.NumPad3) { SetAction(SnipAction.PinSticky); e.Handled = true; }
    }

    private void OnModeOcrClick(object sender, RoutedEventArgs e) => SetAction(SnipAction.OcrText);
    private void OnModeImageClick(object sender, RoutedEventArgs e) => SetAction(SnipAction.CopyImage);
    private void OnModePinClick(object sender, RoutedEventArgs e) => SetAction(SnipAction.PinSticky);

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        base.OnClosed(e);
    }

    private void OnToolbarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private async void OnDelaySnipClick(object sender, RoutedEventArgs e)
    {
        if (_isDelaying || _isClosed)
            return;

        _isDelaying = true;
        DelaySnipBtn.IsEnabled = false;
        try
        {
            Hide();
            await Task.Delay(3000).ConfigureAwait(true);
            if (_isClosed)
                return;
            Show();
            Activate();
        }
        finally
        {
            _isDelaying = false;
            if (!_isClosed)
                DelaySnipBtn.IsEnabled = true;
        }
    }

    private void SetAction(SnipAction action)
    {
        SelectedAction = action;
        ModeOcrBtn.Background = action == SnipAction.OcrText ? ActiveModeBg : InactiveModeBg;
        ModeImageBtn.Background = action == SnipAction.CopyImage ? ActiveModeBg : InactiveModeBg;
        ModePinBtn.Background = action == SnipAction.PinSticky ? ActiveModeBg : InactiveModeBg;
    }

    public static BitmapSource DecodePngToBitmapSource(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _startDip = e.GetPosition(OverlayCanvas);
        _isDragging = true;
        OverlayCanvas.CaptureMouse();

        Canvas.SetLeft(SelectionRect, _startDip.X);
        Canvas.SetTop(SelectionRect, _startDip.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        SelectionRect.Visibility = Visibility.Visible;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
            return;

        var current = e.GetPosition(OverlayCanvas);
        var x = Math.Min(_startDip.X, current.X);
        var y = Math.Min(_startDip.Y, current.Y);
        var w = Math.Abs(current.X - _startDip.X);
        var h = Math.Abs(current.Y - _startDip.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private async void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        OverlayCanvas.ReleaseMouseCapture();

        var endDip = e.GetPosition(OverlayCanvas);
        var dipX = Math.Min(_startDip.X, endDip.X);
        var dipY = Math.Min(_startDip.Y, endDip.Y);
        var dipW = Math.Abs(endDip.X - _startDip.X);
        var dipH = Math.Abs(endDip.Y - _startDip.Y);

        if (dipW < 8 || dipH < 8)
        {
            DialogResult = false;
            return;
        }

        var topLeftScreen = PointToScreen(new Point(dipX, dipY));
        var bottomRightScreen = PointToScreen(new Point(dipX + dipW, dipY + dipH));

        int px = (int)Math.Round(topLeftScreen.X);
        int py = (int)Math.Round(topLeftScreen.Y);
        int pw = Math.Max(1, (int)Math.Round(bottomRightScreen.X - topLeftScreen.X));
        int ph = Math.Max(1, (int)Math.Round(bottomRightScreen.Y - topLeftScreen.Y));

        Hide();
        await Task.Delay(60).ConfigureAwait(true);
        if (_isClosed)
            return;

        CapturedPngBytes = CaptureScreenRegionPng(px, py, pw, ph);
        if (!_isClosed)
            DialogResult = CapturedPngBytes is not null;
    }

    private static byte[]? CaptureScreenRegionPng(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > 64_000_000)
            return null;

        IntPtr desktopDc = IntPtr.Zero;
        IntPtr memoryDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            desktopDc = GetDC(IntPtr.Zero);
            if (desktopDc == IntPtr.Zero) return null;

            memoryDc = CreateCompatibleDC(desktopDc);
            if (memoryDc == IntPtr.Zero) return null;

            hBitmap = CreateCompatibleBitmap(desktopDc, width, height);
            if (hBitmap == IntPtr.Zero) return null;

            oldBitmap = SelectObject(memoryDc, hBitmap);
            if (!BitBlt(memoryDc, 0, 0, width, height, desktopDc, x, y, SRCCOPY))
                return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memoryDc != IntPtr.Zero)
                SelectObject(memoryDc, oldBitmap);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (memoryDc != IntPtr.Zero)
                DeleteDC(memoryDc);
            if (desktopDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, desktopDc);
        }
    }
}
