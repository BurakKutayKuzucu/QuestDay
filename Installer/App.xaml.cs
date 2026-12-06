using System.Windows;

namespace QuestDaySetup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isUninstall = e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        bool isSilent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        bool noLaunch = e.Args.Any(a => a.Equals("--nolaunch", StringComparison.OrdinalIgnoreCase));

        if (isUninstall)
        {
            HandleUninstall(isSilent);
            Shutdown(0);
            return;
        }

        if (isSilent)
        {
            try
            {
                var opts = new InstallOptions(
                    InstallDir: InstallerEngine.DefaultInstallDir,
                    CreateDesktopShortcut: true,
                    CreateStartMenuShortcut: true,
                    StartWithWindows: true,
                    LaunchAfterInstall: !noLaunch);

                InstallerEngine.Install(opts);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(1);
            }
            return;
        }

        var wizard = new SetupWindow();
        MainWindow = wizard;
        wizard.Closed += (_, _) => Shutdown(0);
        wizard.Show();
    }

    private static void HandleUninstall(bool isSilent)
    {
        if (isSilent)
        {
            InstallerEngine.Uninstall(removeUserData: false);
            return;
        }

        var confirm = MessageBox.Show(
            "QuestDay bilgisayarından kaldırılsın mı?",
            "QuestDay Kaldırıcı",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        var removeData = MessageBox.Show(
            "Görev, alışkanlık ve RPG seviye geçmişin (%AppData%\\QuestDay) de silinsin mi?\n\n'Hayır' dersen kayıtların korunur.",
            "QuestDay Kaldırıcı",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        InstallerEngine.Uninstall(removeUserData: removeData == MessageBoxResult.Yes);

        MessageBox.Show(
            "QuestDay başarıyla kaldırıldı.",
            "QuestDay Kaldırıcı",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }
}
