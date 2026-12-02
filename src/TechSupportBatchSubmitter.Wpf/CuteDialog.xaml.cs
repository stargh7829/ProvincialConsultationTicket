using System.Windows;

namespace TechSupportBatchSubmitter.Wpf;

public partial class CuteDialog : Window
{
    public CuteDialog(string title, string message, bool showCancel, string? confirmText = null)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        if (confirmText is not null) OkButton.Content = confirmText;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
