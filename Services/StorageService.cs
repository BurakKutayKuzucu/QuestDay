using System.IO;
using System.Text.Json;
using QuestDay.Models;

namespace QuestDay.Services;

/// <summary>
/// Atomic JSON storage in %AppData%\QuestDay (independent of process WorkingDirectory).
/// Includes transient lock retry, rolling last-good backup, automatic corruption recovery,
/// and 7-day daily backup snapshots to prevent any data loss.
/// </summary>
public class StorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _ioLock = new();
    private const long MaxImportFileBytes = 20 * 1024 * 1024; // 20 MB

    public string DataDirectory { get; }
    public string DataFilePath { get; }
    public string LastGoodFilePath { get; }
    public string BackupsDirectory { get; }

    /// <summary>
    /// Guard flag: if an existing data.json could neither be read nor recovered from backup,
    /// we refuse to overwrite it with an empty AppData on subsequent saves.
    /// </summary>
    public bool SaveGuardBlocked { get; private set; }

    public StorageService(string? customDirectory = null)
    {
        DataDirectory = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "QuestDay"
        );
        DataFilePath = Path.Combine(DataDirectory, "data.json");
        LastGoodFilePath = Path.Combine(DataDirectory, "data.json.lastgood");
        BackupsDirectory = Path.Combine(DataDirectory, "backups");
    }

    public AppData Load()
    {
        lock (_ioLock)
        {
            SaveGuardBlocked = false;

            // 1. Try primary data.json with transient retry (e.g., AV/boot lock)
            if (File.Exists(DataFilePath))
            {
                if (TryReadAndDeserialize(DataFilePath, out var primary) && primary != null)
                {
                    if (MigrateLegacySettings(primary))
                        SaveInternal(primary);
                    EnsureDailyBackup(DataFilePath);
                    return primary;
                }

                // Primary exists but failed to read/parse -> preserve forensic copy
                TryCopyFile(DataFilePath, DataFilePath + $".corrupt.{DateTime.Now:yyyyMMddHHmmss}");

                // 2. Attempt automatic recovery from rolling last-good backup
                if (File.Exists(LastGoodFilePath) && TryReadAndDeserialize(LastGoodFilePath, out var recovered) && recovered != null)
                {
                    MigrateLegacySettings(recovered);
                    SaveInternal(recovered);
                    return recovered;
                }

                // 3. Attempt recovery from newest daily backup snapshot
                if (TryRecoverFromDailyBackups(out var dailyRecovered) && dailyRecovered != null)
                {
                    MigrateLegacySettings(dailyRecovered);
                    SaveInternal(dailyRecovered);
                    return dailyRecovered;
                }

                // Primary existed and ALL recovery failed -> block automatic overwrite so raw file is never lost
                SaveGuardBlocked = true;
                return new AppData();
            }

            // Primary missing -> check if lastgood or daily backup exists
            if (File.Exists(LastGoodFilePath) && TryReadAndDeserialize(LastGoodFilePath, out var fromLastGood) && fromLastGood != null)
            {
                return fromLastGood;
            }

            if (TryRecoverFromDailyBackups(out var fromDaily) && fromDaily != null)
            {
                return fromDaily;
            }

            return new AppData();
        }
    }

    public void Save(AppData data)
    {
        lock (_ioLock)
        {
            SaveInternal(data);
        }
    }

    private void SaveInternal(AppData data)
    {
        if (SaveGuardBlocked)
            return;

        Directory.CreateDirectory(DataDirectory);

        string json = JsonSerializer.Serialize(data, JsonOptions);
        string tempFile = DataFilePath + ".tmp";

        // Atomic write via temp file -> flush -> move
        using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var sw = new StreamWriter(fs))
        {
            sw.Write(json);
            sw.Flush();
            fs.Flush(flushToDisk: true);
        }

        // Before replacing data.json, preserve previous known-good version as .lastgood
        if (File.Exists(DataFilePath))
        {
            TryCopyFile(DataFilePath, LastGoodFilePath);
        }

        File.Move(tempFile, DataFilePath, overwrite: true);

        // Also update .lastgood if it didn't exist yet (first-ever save)
        if (!File.Exists(LastGoodFilePath))
        {
            TryCopyFile(DataFilePath, LastGoodFilePath);
        }

        EnsureDailyBackup(DataFilePath);
    }

    /// <summary>
    /// Exports a clean atomic JSON snapshot of AppData (never includes DPAPI secrets).
    /// </summary>
    public void ExportBackupTo(string destinationPath, AppData data)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new InvalidOperationException("Dışa aktarma dosya yolu boş olamaz.");

        lock (_ioLock)
        {
            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(data, JsonOptions);
            string temp = destinationPath + ".tmp";
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs))
            {
                sw.Write(json);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, destinationPath, overwrite: true);
        }
    }

    /// <summary>
    /// Safely validates and restores an exported QuestDay JSON backup.
    /// Rejects invalid/corrupt files without touching current data, and saves a pre-import snapshot first.
    /// </summary>
    public AppData ImportBackupFrom(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Seçilen yedek dosyası bulunamadı.");

        var fi = new FileInfo(sourcePath);
        if (fi.Length == 0)
            throw new InvalidOperationException("Seçilen yedek dosyası boş.");
        if (fi.Length > MaxImportFileBytes)
            throw new InvalidOperationException("Yedek dosyası 20 MB güvenlik sınırını aşıyor.");

        string rawJson = File.ReadAllText(sourcePath);
        using (var doc = JsonDocument.Parse(rawJson))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Geçersiz yedek formatı: JSON kök öğesi nesne (object) olmalıdır.");

            bool hasKnownKey =
                doc.RootElement.TryGetProperty("Tasks", out _) || doc.RootElement.TryGetProperty("tasks", out _) ||
                doc.RootElement.TryGetProperty("Habits", out _) || doc.RootElement.TryGetProperty("habits", out _) ||
                doc.RootElement.TryGetProperty("Settings", out _) || doc.RootElement.TryGetProperty("settings", out _);

            if (!hasKnownKey)
                throw new InvalidOperationException("Bu JSON dosyası geçerli bir QuestDay yedeği gibi görünmüyor.");
        }

        var imported = JsonSerializer.Deserialize<AppData>(rawJson, JsonOptions)
            ?? throw new InvalidOperationException("Yedek dosyası ayrıştırılamadı.");

        // Ensure non-null collections for backward compatibility
        imported.Tasks ??= [];
        imported.Habits ??= [];
        imported.HabitCompletionsByDate ??= [];
        imported.HabitMissedByDate ??= [];
        imported.RoadmapTabs ??= [];
        imported.PendingMailItems ??= [];
        imported.MailSettings ??= new();
        imported.Settings ??= new();
        MigrateLegacySettings(imported);

        lock (_ioLock)
        {
            if (File.Exists(DataFilePath))
            {
                Directory.CreateDirectory(BackupsDirectory);
                string preImportBackup = Path.Combine(BackupsDirectory, $"pre_import_{DateTime.Now:yyyyMMdd_HHmmss}.json");
                TryCopyFile(DataFilePath, preImportBackup);
            }

            SaveGuardBlocked = false;
            SaveInternal(imported);
        }

        return imported;
    }

    private static bool MigrateLegacySettings(AppData data)
    {
        data.MailSettings ??= new();
        string resolved = MailAnalyzerService.ResolveModelId(data.MailSettings.GeminiModel);
        if (!string.Equals(data.MailSettings.GeminiModel, resolved, StringComparison.Ordinal))
        {
            data.MailSettings.GeminiModel = resolved;
            return true;
        }
        return false;
    }

    private static bool TryReadAndDeserialize(string path, out AppData? data)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                {
                    data = null;
                    return false;
                }

                data = JsonSerializer.Deserialize<AppData>(json, JsonOptions);
                return data != null;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(150);
            }
            catch
            {
                data = null;
                return false;
            }
        }

        data = null;
        return false;
    }

    private bool TryRecoverFromDailyBackups(out AppData? data)
    {
        try
        {
            if (!Directory.Exists(BackupsDirectory))
            {
                data = null;
                return false;
            }

            var files = Directory.GetFiles(BackupsDirectory, "data_*.json")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                if (TryReadAndDeserialize(file, out var recovered) && recovered != null)
                {
                    data = recovered;
                    return true;
                }
            }
        }
        catch { }

        data = null;
        return false;
    }

    private void EnsureDailyBackup(string sourcePath)
    {
        try
        {
            Directory.CreateDirectory(BackupsDirectory);
            string todayBackup = Path.Combine(BackupsDirectory, $"data_{DateTime.Today:yyyy-MM-dd}.json");
            if (!File.Exists(todayBackup) && File.Exists(sourcePath))
            {
                File.Copy(sourcePath, todayBackup, overwrite: false);

                // Keep last 7 daily snapshots
                var oldBackups = Directory.GetFiles(BackupsDirectory, "data_*.json")
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                    .Skip(7);
                foreach (string old in oldBackups)
                {
                    try { File.Delete(old); } catch { }
                }
            }
        }
        catch { }
    }

    private static void TryCopyFile(string src, string dst)
    {
        try
        {
            if (File.Exists(src))
                File.Copy(src, dst, overwrite: true);
        }
        catch { }
    }
}
