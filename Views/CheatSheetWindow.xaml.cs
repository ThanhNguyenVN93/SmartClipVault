using System.Windows;
using System.Windows.Input;

namespace SmartClipVault.Views;

public partial class CheatSheetWindow : Window
{
    public CheatSheetWindow()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F1)
        {
            e.Handled = true;
            Close();
        }
    }
}
