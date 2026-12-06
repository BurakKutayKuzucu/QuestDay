using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuestDay.Services;

public record SecretBundle(string GeminiApiKey, string GmailAppPassword);

public record SecretLoadResult(SecretBundle Secrets, bool CorruptedOrUnreadable, string? ErrorMessage);

/// <summary>
/// Stores sensitive credentials (Gemini API Key, Gmail App Password) encrypted via native Windows DPAPI
/// (crypt32.dll CryptProtectData / CryptUnprotectData, CurrentUser scope + app-specific entropy)
/// with zero external NuGet dependencies, secure memory zeroing, atomic flush, and silent legacy migration.
/// </summary>
public class SecretStoreService
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("QuestDay.DPAPI.v2.Entropy.2026");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public string SecretsFilePath { get; }

    public SecretStoreService(string? customDirectory = null)
    {
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "QuestDay");
        SecretsFilePath = Path.Combine(dir, "secrets.dpapi");
    }

    public SecretBundle Load() => LoadWithStatus().Secrets;

    /// <summary>
    /// Loads DPAPI secrets with app-specific entropy; transparently migrates legacy entropy-free secrets.dpapi.
    /// Reports CorruptedOrUnreadable = true if secrets.dpapi exists on disk but cannot be decrypted.
    /// </summary>
    public SecretLoadResult LoadWithStatus()
    {
        if (!File.Exists(SecretsFilePath))
            return new SecretLoadResult(new SecretBundle(string.Empty, string.Empty), false, null);

        byte[] encrypted;
        try
        {
            encrypted = File.ReadAllBytes(SecretsFilePath);
        }
        catch (Exception ex)
        {
            return new SecretLoadResult(new SecretBundle(string.Empty, string.Empty), true, ex.Message);
        }

        // 1. Try current v2 format (with app-specific entropy)
        if (TryDecryptBundle(encrypted, useEntropy: true, out var v2Bundle))
            return new SecretLoadResult(v2Bundle!, false, null);

        // 2. Fallback: legacy v1 format (without entropy) -> silently migrate to v2
        if (TryDecryptBundle(encrypted, useEntropy: false, out var legacyBundle))
        {
            try { Save(legacyBundle!); } catch { }
            return new SecretLoadResult(legacyBundle!, false, null);
        }

        return new SecretLoadResult(
            new SecretBundle(string.Empty, string.Empty),
            true,
            "Kayıtlı DPAPI şifre dosyası çözülemedi. Mail & AI Ayarları'ndan anahtarlarını yeniden girip kaydet.");
    }

    private static bool TryDecryptBundle(byte[] encrypted, bool useEntropy, out SecretBundle? bundle)
    {
        byte[]? plainBytes = null;
        try
        {
            plainBytes = Unprotect(encrypted, useEntropy);
            string json = Encoding.UTF8.GetString(plainBytes);
            bundle = JsonSerializer.Deserialize<SecretBundle>(json);
            return bundle != null;
        }
        catch
        {
            bundle = null;
            return false;
        }
        finally
        {
            if (plainBytes != null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public void Save(SecretBundle secrets)
    {
        string? dir = Path.GetDirectoryName(SecretsFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(secrets);
        byte[] plainBytes = Encoding.UTF8.GetBytes(json);
        byte[] encrypted;
        try
        {
            encrypted = Protect(plainBytes, useEntropy: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }

        string tempFile = SecretsFilePath + ".tmp";
        using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(encrypted, 0, encrypted.Length);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tempFile, SecretsFilePath, overwrite: true);
    }

    public static byte[] Protect(byte[] plainBytes, bool useEntropy = true)
    {
        var inputBlob = new DATA_BLOB();
        var entropyBlob = new DATA_BLOB();
        var outputBlob = new DATA_BLOB();
        IntPtr entropyBlobPtr = IntPtr.Zero;
        try
        {
            inputBlob.cbData = plainBytes.Length;
            inputBlob.pbData = Marshal.AllocHGlobal(Math.Max(1, plainBytes.Length));
            if (plainBytes.Length > 0)
                Marshal.Copy(plainBytes, 0, inputBlob.pbData, plainBytes.Length);

            if (useEntropy)
            {
                entropyBlob.cbData = AppEntropy.Length;
                entropyBlob.pbData = Marshal.AllocHGlobal(AppEntropy.Length);
                Marshal.Copy(AppEntropy, 0, entropyBlob.pbData, AppEntropy.Length);
                entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, false);
            }

            if (!CryptProtectData(ref inputBlob, "QuestDaySecrets", entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outputBlob))
                throw new InvalidOperationException($"Windows DPAPI şifreleme hatası (kod: {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero)
            {
                ZeroNativeBuffer(inputBlob.pbData, inputBlob.cbData);
                Marshal.FreeHGlobal(inputBlob.pbData);
            }
            if (entropyBlob.pbData != IntPtr.Zero)
            {
                ZeroNativeBuffer(entropyBlob.pbData, entropyBlob.cbData);
                Marshal.FreeHGlobal(entropyBlob.pbData);
            }
            if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }

    public static byte[] Unprotect(byte[] encryptedBytes, bool useEntropy = true)
    {
        var inputBlob = new DATA_BLOB();
        var entropyBlob = new DATA_BLOB();
        var outputBlob = new DATA_BLOB();
        IntPtr entropyBlobPtr = IntPtr.Zero;
        try
        {
            inputBlob.cbData = encryptedBytes.Length;
            inputBlob.pbData = Marshal.AllocHGlobal(Math.Max(1, encryptedBytes.Length));
            if (encryptedBytes.Length > 0)
                Marshal.Copy(encryptedBytes, 0, inputBlob.pbData, encryptedBytes.Length);

            if (useEntropy)
            {
                entropyBlob.cbData = AppEntropy.Length;
                entropyBlob.pbData = Marshal.AllocHGlobal(AppEntropy.Length);
                Marshal.Copy(AppEntropy, 0, entropyBlob.pbData, AppEntropy.Length);
                entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, false);
            }

            if (!CryptUnprotectData(ref inputBlob, IntPtr.Zero, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outputBlob))
                throw new InvalidOperationException($"Windows DPAPI şifre çözme hatası (kod: {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inputBlob.pbData);
            if (entropyBlob.pbData != IntPtr.Zero)
            {
                ZeroNativeBuffer(entropyBlob.pbData, entropyBlob.cbData);
                Marshal.FreeHGlobal(entropyBlob.pbData);
            }
            if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
            if (outputBlob.pbData != IntPtr.Zero)
            {
                ZeroNativeBuffer(outputBlob.pbData, outputBlob.cbData);
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static void ZeroNativeBuffer(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        byte[] zeros = new byte[length];
        Marshal.Copy(zeros, 0, ptr, length);
    }
}
