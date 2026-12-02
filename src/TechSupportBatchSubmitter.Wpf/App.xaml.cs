using System.IO;
using System.Windows;
using TechSupportBatchSubmitter.Wpf.Consultation;
using TechSupportBatchSubmitter.Wpf.Services;
using MessageBox = System.Windows.MessageBox;

namespace TechSupportBatchSubmitter.Wpf;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        EnsureWindowsDirectoryEnvironment();

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"省平台预检遇到问题。\n\n{args.Exception.Message}",
                "省人社运维协同咨询工单工具",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        base.OnStartup(e);

        try
        {
            var window = new ProvincialConsultationWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            WriteStartupDiagnostic(ex);
            MessageBox.Show(
                $"程序启动失败。\n\n{ex.Message}",
                "省人社运维协同咨询工单工具",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static void EnsureWindowsDirectoryEnvironment()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("windir")))
        {
            return;
        }

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(systemRoot) && Directory.Exists(systemRoot))
        {
            Environment.SetEnvironmentVariable("windir", systemRoot, EnvironmentVariableTarget.Process);
        }
    }

    private static void WriteStartupDiagnostic(Exception exception)
    {
        try
        {
            var directory = Path.Combine(ApplicationPaths.RootDirectory, "ProvincialConsultation");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "startup-error.txt");
            File.WriteAllText(
                path,
                $"{DateTimeOffset.Now:O}{Environment.NewLine}{exception}");
        }
        catch
        {
            // The diagnostic path is best-effort only.
        }
    }
}
