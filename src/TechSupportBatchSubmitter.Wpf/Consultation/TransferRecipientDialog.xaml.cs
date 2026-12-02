using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

public partial class TransferRecipientDialog : Window
{
    private readonly Func<string, Task<MatchingRecipients>> _find;
    private bool _closed;

    internal TransferRecipientDialog(Func<string, Task<MatchingRecipients>> find, string previousName,
        MatchingRecipients? initialMatches, string? message)
    {
        _find = find;
        InitializeComponent();
        NameInput.Text = previousName;
        if (initialMatches is not null) ShowMatches(initialMatches);
        if (message is not null) Result.Text = message;
    }

    internal ProvincialIdentity? Recipient { get; private set; }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void NameInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !SearchButton.IsEnabled) return;
        e.Handled = true;
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        var name = NameInput.Text.Trim();
        Matches.ItemsSource = null;
        if (name.Length == 0)
        {
            Result.Text = "请输入转办人的平台姓名。";
            return;
        }

        Result.Text = "正在查询平台人员目录…";
        SearchButton.IsEnabled = NameInput.IsEnabled = false;
        try
        {
            var matches = await _find(name);
            if (_closed) return;
            ShowMatches(matches);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Result.Text = error.Message;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_closed) SearchButton.IsEnabled = NameInput.IsEnabled = true;
        }
    }

    private void ShowMatches(MatchingRecipients matches)
    {
        Matches.ItemsSource = matches.People;
        if (matches.People.Length == 1) Matches.SelectedIndex = 0;
        Result.Text = matches.People.Length == 0 ? "未找到匹配人员，请核对姓名。"
            : matches.Complete ? $"找到 {matches.People.Length} 人，请核对姓名和登录名。"
            : "当前显示部分结果，请按更完整的姓名查询。";
    }

    private void Match_Changed(object sender, SelectionChangedEventArgs e) =>
        ConfirmButton.IsEnabled = Matches.SelectedItem is ProvincialIdentity;

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (Matches.SelectedItem is not ProvincialIdentity recipient) return;
        Recipient = recipient;
        DialogResult = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }
}
