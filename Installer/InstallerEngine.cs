using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace QuestDaySetup;

public record InstallOptions(
    string InstallDir,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcut,
    bool StartWithWindows,
    bool LaunchAfterInstall
);

public static class InstallerEngine
{
    public const string AppName = "QuestDay";
    public const string AppVersion = "1.0.0";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\QuestDay";

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        AppName);

    public static string DesktopShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        $"{AppName}.lnk");

    public static string StartMenuFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        AppName);

    public static void Install(InstallOptions options, Action<int, string>? onProgress = null)
    {
        onProgress?.Invoke(10, "Çalışan QuestDay süreçleri kontrol ediliyor...");
        StopRunningQuestDay();

        onProgress?.Invoke(25, "Kurulum klasörü hazırlanıyor...");
        Directory.CreateDirectory(options.InstallDir);

        onProgress?.Invoke(45, "Uygulama dosyaları çıkarılıyor...");
        ExtractPayloadFile("Payload.QuestDay.exe", Path.Combine(options.InstallDir, "QuestDay.exe"));
        ExtractPayloadFile("Payload.QuestDay.dll", Path.Combine(options.InstallDir, "QuestDay.dll"));
        ExtractPayloadFile("Payload.QuestDay.deps.json", Path.Combine(options.InstallDir, "QuestDay.deps.json"));
        ExtractPayloadFile("Payload.QuestDay.runtimeconfig.json", Path.Combine(options.InstallDir, "QuestDay.runtimeconfig.json"));
        ExtractPayloadFile("Payload.questday.ico", Path.Combine(options.InstallDir, "questday.ico"));

        onProgress?.Invoke(65, "Kaldırma aracı kopyalanıyor...");
        string uninstallerDir = Path.Combine(options.InstallDir, "Uninstaller");
        Directory.CreateDirectory(uninstallerDir);
        string uninstallerExe = CopySelfForUninstaller(uninstallerDir);

        string exePath = Path.Combine(options.InstallDir, "QuestDay.exe");
        string icoPath = Path.Combine(options.InstallDir, "questday.ico");

        onProgress?.Invoke(80, "Kısayollar oluşturuluyor...");
        if (options.CreateDesktopShortcut)
        {
            CreateShortcut(DesktopShortcutPath, exePath, options.InstallDir, icoPath, "QuestDay — Masaüstü RPG Takvim & Görev Widget'ı");
        }

        if (options.CreateStartMenuShortcut)
        {
            Directory.CreateDirectory(StartMenuFolderPath);
            CreateShortcut(
                Path.Combine(StartMenuFolderPath, $"{AppName}.lnk"),
                exePath, options.InstallDir, icoPath,
                "QuestDay — Masaüstü RPG Takvim & Görev Widget'ı");

            if (!string.IsNullOrEmpty(uninstallerExe))
            {
                CreateShortcut(
                    Path.Combine(StartMenuFolderPath, "QuestDay'i Kaldır.lnk"),
                    uninstallerExe, uninstallerDir, icoPath,
                    "QuestDay uygulamasını bilgisayardan kaldır",
                    arguments: "--uninstall");
            }
        }

        onProgress?.Invoke(90, "Windows kayıtları güncelleniyor...");
        SetAutoStart(options.StartWithWindows, exePath);
        RegisterUninstallEntry(options.InstallDir, icoPath, uninstallerExe);

        onProgress?.Invoke(100, "Kurulum tamamlandı!");

        if (options.LaunchAfterInstall && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = options.InstallDir,
                UseShellExecute = true
            });
        }
    }

    public static void Uninstall(bool removeUserData)
    {
        StopRunningQuestDay();

        string installDir = GetRegisteredInstallDir() ?? DefaultInstallDir;

        TryDeleteFile(DesktopShortcutPath);
        TryDeleteDirectory(StartMenuFolderPath);

        SetAutoStart(false, string.Empty);
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        }
        catch { }

        if (removeUserData)
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                AppName);
            TryDeleteDirectory(appDataDir);
        }

        if (IsSafeInstallDirectory(installDir, requireExeCheck: true))
        {
            string normalizedDir = Path.GetFullPath(installDir);
            // Schedule cleanup after this uninstaller process exits
            try
            {
                string cmdArgs = $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{normalizedDir}\"";
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmdArgs,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch { }
        }
    }

    /// <summary>
    /// Validates that an uninstall target path is strictly the QuestDay user install directory
    /// and contains no cmd.exe shell metacharacters before scheduling recursive deletion.
    /// </summary>
    public static bool IsSafeInstallDirectory(string? candidateDir, bool requireExeCheck = false)
    {
        if (string.IsNullOrWhiteSpace(candidateDir)) return false;

        // Reject shell metacharacters / quotes / newlines
        char[] forbidden = ['"', '&', '|', '<', '>', '^', '%', ';', '\r', '\n'];
        if (candidateDir.IndexOfAny(forbidden) >= 0) return false;

        string normalized;
        string expectedRoot;
        try
        {
            normalized = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            expectedRoot = Path.GetFullPath(DefaultInstallDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        // Reject drive roots
        string? root = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase)) return false;

        // Must match or reside strictly inside %LocalAppData%\Programs\QuestDay
        bool matchesDefault = string.Equals(normalized, expectedRoot, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(expectedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!matchesDefault) return false;

        if (!Directory.Exists(normalized)) return false;
        if (requireExeCheck && !File.Exists(Path.Combine(normalized, "QuestDay.exe"))) return false;

        return true;
    }

    private static void StopRunningQuestDay()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName(AppName))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
    }

    private static void ExtractPayloadFile(string resourceName, string targetPath)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Gömülü dosya bulunamadı: {resourceName}");

        using var fs = File.Create(targetPath);
        stream.CopyTo(fs);
    }

    private static string CopySelfForUninstaller(string uninstallerDir)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            return string.Empty;

        string sourceDir = Path.GetDirectoryName(currentExe) ?? string.Empty;
        string[] setupFiles =
        [
            "QuestDaySetup.exe",
            "QuestDaySetup.dll",
            "QuestDaySetup.deps.json",
            "QuestDaySetup.runtimeconfig.json"
        ];

        foreach (var fileName in setupFiles)
        {
            string src = Path.Combine(sourceDir, fileName);
            string dst = Path.Combine(uninstallerDir, fileName);
            if (File.Exists(src) && !string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(src, dst, overwrite: true);
            }
        }

        return Path.Combine(uninstallerDir, "QuestDaySetup.exe");
    }

    private static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string iconPath,
        string description,
        string? arguments = null)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;

        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell == null) return;

        try
        {
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDirectory;
            shortcut.IconLocation = iconPath;
            shortcut.Description = description;
            if (!string.IsNullOrWhiteSpace(arguments))
                shortcut.Arguments = arguments;
            shortcut.Save();
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void SetAutoStart(bool enable, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;

            if (enable && !string.IsNullOrWhiteSpace(exePath))
                key.SetValue(AppName, $"\"{exePath}\"");
            else
                key.DeleteValue(AppName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static void RegisterUninstallEntry(string installDir, string icoPath, string uninstallerExe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath, writable: true);
            if (key == null) return;

            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", AppName);
            key.SetValue("DisplayIcon", icoPath);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("UninstallString", $"\"{uninstallerExe}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{uninstallerExe}\" --uninstall --silent");
            key.SetValue("EstimatedSize", 520, RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static string? GetRegisteredInstallDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, writable: false);
            return key?.GetValue("InstallLocation") as string;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
