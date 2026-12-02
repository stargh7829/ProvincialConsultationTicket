using System.Windows;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

public partial class AccountBindingDialog : Window
{
    private readonly BoundAccounts _accounts;
    private readonly AccountChoice _account;

    internal AccountBindingDialog(BoundAccounts accounts, AccountChoice account)
    {
        _accounts = accounts;
        _account = account;
        InitializeComponent();
        BindingTitle.Text = $"绑定{account.Label}";
        try
        {
            var existing = _accounts.Read(account.Slot);
            LoginName.Text = existing?.Login ?? "";
            RemoveButton.IsEnabled = existing is not null;
            BindingStatus.Text = existing is null ? "填写后保存到该位置。" : "更新绑定时请重新输入密码。";
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or
                                      System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LoginName.Text = "";
            RemoveButton.IsEnabled = true;
            BindingStatus.Text = "这个位置的绑定无法读取。可以重新保存或解绑。";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _accounts.Save(_account.Slot, LoginName.Text, PasswordField.Password);
            PasswordField.Clear();
            DialogResult = true;
        }
        catch (Exception error)
        {
            BindingStatus.Text = error is ArgumentException ? error.Message : "无法保存绑定，请检查本机账号目录。";
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = new CuteDialog("解绑账号",
            $"是否清除「{_account.Label}」在本机保存的登录信息？", showCancel: true) { Owner = this };
        if (confirmation.ShowDialog() != true)
        {
            return;
        }

        try
        {
            _accounts.Remove(_account.Slot);
            DialogResult = true;
        }
        catch
        {
            BindingStatus.Text = "无法清除绑定，请检查本机账号目录。";
        }
    }
}
