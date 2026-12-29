using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SmartClipVault.Services;

namespace SmartClipVault.Views;

public partial class LocalAiWindow : Window
{
    private readonly LocalAiService _aiService;
    private readonly string _prompt;
    private CancellationTokenSource? _runCts;
    private bool _isRunning;

    public LocalAiWindow(LocalAiService aiService, string prompt, string defaultModel = "qwen2.5:0.5b")
    {
        InitializeComponent();
        _aiService = aiService;
        _prompt = prompt;

        foreach (ComboBoxItem item in ModelCombo.Items)
        {
            if (string.Equals(item.Tag as string, defaultModel, StringComparison.OrdinalIgnoreCase))
            {
                ModelCombo.SelectedItem = item;
                break;
            }
        }
        if (ModelCombo.SelectedIndex < 0)
            ModelCombo.SelectedIndex = 0;

        Loaded += async (_, _) => await InitializeOrPromptAsync().ConfigureAwait(true);
        ModelCombo.SelectionChanged += async (_, _) =>
        {
            if (IsLoaded && !_isRunning && SetupNoticeBorder.Visibility == Visibility.Visible)
                await InitializeOrPromptAsync().ConfigureAwait(true);
        };
        Closed += (_, _) =>
        {
            _runCts?.Cancel();
            _runCts?.Dispose();
            _runCts = null;
        };
    }

    private string SelectedModel => (ModelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "qwen2.5:0.5b";

    private async Task InitializeOrPromptAsync()
    {
        var model = SelectedModel;
        var binaryExists = _aiService.IsLocalBinaryInstalled();
        var serverUp = await _aiService.IsServerReachableAsync().ConfigureAwait(true);

        if (!serverUp && binaryExists)
        {
            _runCts?.Cancel();
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            var ct = _runCts.Token;
            try
            {
                SetupProgressBar.Visibility = Visibility.Visible;
                SetupProgressBar.IsIndeterminate = true;
                var progress = new Progress<(string Status, double? Percent)>(p => StatusText.Text = p.Status);
                await _aiService.EnsureServerRunningAsync(progress, ct).ConfigureAwait(true);
                serverUp = await _aiService.IsServerReachableAsync(ct).ConfigureAwait(true);
            }
            catch
            {
                serverUp = false;
            }
            finally
            {
                SetupProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        var modelReady = serverUp && await _aiService.IsModelAvailableAsync(model).ConfigureAwait(true);

        if (serverUp && modelReady)
        {
            SetupNoticeBorder.Visibility = Visibility.Collapsed;
            await RunGenerationAsync().ConfigureAwait(true);
            return;
        }

        var needsBinary = !serverUp && !binaryExists;
        var binaryNote = needsBinary
            ? "• Ollama portable runtime (~450 MB–1 GB zip)\n"
            : string.Empty;

        StatusText.Text = "Setup required for Local AI";
        SetupNoticeText.Text =
            $"To run offline AI locally, SmartClipVault will download into:\n{_aiService.BaseDirectory}\n\n" +
            $"{binaryNote}" +
            $"• Model: {model}\n\n" +
            "Click 'Download & Run' to proceed, or Cancel.";
        SetupNoticeBorder.Visibility = Visibility.Visible;
    }

    private async void OnConfirmDownloadClick(object sender, RoutedEventArgs e)
    {
        SetupNoticeBorder.Visibility = Visibility.Collapsed;
        await RunGenerationAsync().ConfigureAwait(true);
    }

    private async void OnRunAgainClick(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            return;

        SetupNoticeBorder.Visibility = Visibility.Collapsed;
        await InitializeOrPromptAsync().ConfigureAwait(true);
    }

    private async Task RunGenerationAsync()
    {
        if (_isRunning)
            return;

        _isRunning = true;
        RunAgainButton.IsEnabled = false;
        ModelCombo.IsEnabled = false;
        ResponseBox.Text = string.Empty;
        SetupProgressBar.Visibility = Visibility.Visible;
        SetupProgressBar.IsIndeterminate = true;

        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;

        var progress = new Progress<(string Status, double? Percent)>(p =>
        {
            StatusText.Text = p.Status;
            if (p.Percent is double pct)
            {
                SetupProgressBar.IsIndeterminate = false;
                SetupProgressBar.Value = Math.Clamp(pct, 0, 100);
            }
            else
            {
                SetupProgressBar.IsIndeterminate = true;
            }
        });

        try
        {
            var model = SelectedModel;
            if (!await _aiService.IsServerReachableAsync(ct).ConfigureAwait(true))
            {
                if (!_aiService.IsLocalBinaryInstalled())
                    await _aiService.DownloadAndExtractOllamaAsync(progress, ct).ConfigureAwait(true);

                await _aiService.EnsureServerRunningAsync(progress, ct).ConfigureAwait(true);
            }

            if (!await _aiService.IsModelAvailableAsync(model, ct).ConfigureAwait(true))
                await _aiService.PullModelAsync(model, progress, ct).ConfigureAwait(true);

            SetupProgressBar.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Generating with {model}…";

            await foreach (var chunk in _aiService.GenerateStreamAsync(model, _prompt, ct).ConfigureAwait(true))
            {
                ResponseBox.AppendText(chunk);
                ResponseBox.ScrollToEnd();
            }

            StatusText.Text = $"Done ({model})";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Local AI error";
            ResponseBox.Text = $"Error: {ex.Message}";
        }
        finally
        {
            SetupProgressBar.Visibility = Visibility.Collapsed;
            RunAgainButton.IsEnabled = true;
            ModelCombo.IsEnabled = true;
            _isRunning = false;
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ResponseBox.Text) && PasteHelper.TrySetClipboardText(ResponseBox.Text))
            ToastWindow.ShowToast("Copied AI response!");
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _runCts?.Cancel();
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnCloseClick(sender, e);
        }
    }
}
