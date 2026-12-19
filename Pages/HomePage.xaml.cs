using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class HomePage : Page
{
    public HomePage()
    {
        InitializeComponent();
    }

    private void NavigateCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            App.MainWindowInstance?.NavigateTo(tag);
        }
    }
}
