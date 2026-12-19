using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("QDeepTranslate.v1.DPAPI");

    private readonly string _settingsPath;
    private readonly object _sync = new();

    public AppSettings Current { get; private set; } = new();

    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(string? baseDirectory = null)
    {
        var dir = AppDataPaths.ResolveUserDataDirectory(baseDirectory);
        _settingsPath = Path.Combine(dir, "settings.json");
        Load();
    }

    public string SettingsPath => _settingsPath;

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (File.Exists(_settingsPath))
            {
                try
                {
                    var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.UiLanguage = LocalizationService.NormalizeLanguageCode(loaded.UiLanguage);
                        Current = loaded;
                        return Current;
                    }
                }
                catch
                {
                    // Fallback to defaults if corrupted
                }
            }

            Current = new AppSettings();
            Current.UiLanguage = LocalizationService.NormalizeLanguageCode(Current.UiLanguage);
            SaveInternal(Current);
            return Current;
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_sync)
        {
            settings.UiLanguage = LocalizationService.NormalizeLanguageCode(settings.UiLanguage);
            Current = settings;
            SaveInternal(settings);
        }
        SettingsChanged?.Invoke(this, Current);
    }

    public string GetDeepLApiKey()
    {
        var saved = Unprotect(Current.DeepLApiKeyEnc);
        return !string.IsNullOrWhiteSpace(saved)
            ? saved
            : Environment.GetEnvironmentVariable("DEEPL_API_KEY") ?? string.Empty;
    }

    public string GetGeminiApiKey()
    {
        var saved = Unprotect(Current.GeminiApiKeyEnc);
        if (!string.IsNullOrWhiteSpace(saved)) return saved;
        return Environment.GetEnvironmentVariable("GEMINI_API_KEY")
            ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
            ?? string.Empty;
    }

    public string GetOpenAIApiKey()
    {
        var saved = Unprotect(Current.OpenAIApiKeyEnc);
        return !string.IsNullOrWhiteSpace(saved)
            ? saved
            : Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? string.Empty;
    }

    public void SetApiKeys(AppSettings settings, string? deepLKey, string? geminiKey, string? openAiKey)
    {
        if (deepLKey != null) settings.DeepLApiKeyEnc = Protect(deepLKey.Trim());
        if (geminiKey != null) settings.GeminiApiKeyEnc = Protect(geminiKey.Trim());
        if (openAiKey != null) settings.OpenAIApiKeyEnc = Protect(openAiKey.Trim());
    }

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public static string Unprotect(string encryptedBase64)
    {
        if (string.IsNullOrWhiteSpace(encryptedBase64)) return string.Empty;
        try
        {
            var protectedBytes = Convert.FromBase64String(encryptedBase64);
            var bytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            // Gracefully return empty if portable folder moved to another user/machine
            return string.Empty;
        }
    }

    private void SaveInternal(AppSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json, Encoding.UTF8);
        }
        catch
        {
            // Ignore write errors in read-only locations during portable testing
        }
    }
}
