using System.Windows;
using System.Windows.Input;

namespace QuestDaySetup;

public partial class SetupWindow : Window
{
    private bool _isInstalled;

    public SetupWindow()
    {
        InitializeComponent();
        InstallPathText.Text = InstallerEngine.DefaultInstallDir;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalled)
        {
            Close();
            return;
        }

        InstallButton.IsEnabled = false;
        CancelButton.IsEnabled = false;

        var options = new InstallOptions(
            InstallDir: InstallerEngine.DefaultInstallDir,
            CreateDesktopShortcut: DesktopShortcutCheck.IsChecked == true,
            CreateStartMenuShortcut: StartMenuCheck.IsChecked == true,
            StartWithWindows: AutoStartCheck.IsChecked == true,
            LaunchAfterInstall: LaunchNowCheck.IsChecked == true);

        try
        {
            await Task.Run(() =>
            {
                InstallerEngine.Install(options, (pct, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        StatusText.Text = msg;
                        if (ProgressFill.Parent is FrameworkElement parent)
                            ProgressFill.Width = parent.ActualWidth * (pct / 100.0);
                    });
                });
            });

            _isInstalled = true;
            InstallButton.Content = "Bitir";
            InstallButton.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
            InstallButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Kurulum hatası: " + ex.Message;
            InstallButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
        }
    }
}
