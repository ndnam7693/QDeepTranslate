using System.IO;
using QDeepTranslate.Models;
using QDeepTranslate.Services;
using QDeepTranslate.UI;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"QDeepSettingsTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void EncryptsAndPersistsApiKeysWithDpapi()
    {
        var svc = new SettingsService(_tempDir);
        var s = new AppSettings();
        svc.SetApiKeys(s, "deepl-test-key:fx", "gemini-test-key", "sk-openai-test");
        svc.Save(s);

        // Plaintext key must never appear in settings.json
        var rawJson = File.ReadAllText(svc.SettingsPath);
        Assert.DoesNotContain("gemini-test-key", rawJson);
        Assert.DoesNotContain("deepl-test-key:fx", rawJson);

        var reloaded = new SettingsService(_tempDir);
        Assert.Equal("deepl-test-key:fx", reloaded.GetDeepLApiKey());
        Assert.Equal("gemini-test-key", reloaded.GetGeminiApiKey());
        Assert.Equal("sk-openai-test", reloaded.GetOpenAIApiKey());
    }

    [Fact]
    public void FallsBackToEnvironmentVariable_WhenStoredKeyIsEmpty()
    {
        string? prev = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", "env-gemini-fallback-123");
            var svc = new SettingsService(_tempDir);
            Assert.Equal("env-gemini-fallback-123", svc.GetGeminiApiKey());

            // Stored key takes precedence over env var
            var s = svc.Current;
            svc.SetApiKeys(s, null, "stored-gemini-456", null);
            svc.Save(s);
            Assert.Equal("stored-gemini-456", svc.GetGeminiApiKey());
        }
        finally
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", prev);
        }
    }

    [Fact]
    public void DefaultsNewOptionalFeaturesToOff_AndPreservesLegacyJsonCompatibility()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.EnableSecondTranslationLayer);
        Assert.Equal("ja", defaults.SecondLayerTargetLanguage);
        Assert.False(defaults.EnableWheelZoomOnPopup);
        Assert.False(defaults.EnableJapaneseRomajiLayer);
        Assert.False(defaults.EnableJapaneseStudyMode);
        Assert.Equal("vi", defaults.UiLanguage);

        // Simulate legacy v1.0.2 settings.json without the new properties
        var svc = new SettingsService(_tempDir);
        File.WriteAllText(svc.SettingsPath, """
        {
          "ActiveEngine": "Google",
          "PrimaryTargetLanguage": "vi",
          "SecondaryTargetLanguage": "en",
          "Theme": "Dark"
        }
        """);

        var legacyLoaded = new SettingsService(_tempDir);
        Assert.Equal("Dark", legacyLoaded.Current.Theme);
        Assert.False(legacyLoaded.Current.EnableSecondTranslationLayer);
        Assert.Equal("ja", legacyLoaded.Current.SecondLayerTargetLanguage);
        Assert.False(legacyLoaded.Current.EnableWheelZoomOnPopup);
        Assert.False(legacyLoaded.Current.EnableJapaneseRomajiLayer);
        Assert.False(legacyLoaded.Current.EnableJapaneseStudyMode);
        Assert.Equal("vi", legacyLoaded.Current.UiLanguage);

        // Save and reload enabled values without altering translation routing
        legacyLoaded.Current.EnableSecondTranslationLayer = true;
        legacyLoaded.Current.SecondLayerTargetLanguage = "en";
        legacyLoaded.Current.EnableWheelZoomOnPopup = true;
        legacyLoaded.Current.EnableJapaneseRomajiLayer = true;
        legacyLoaded.Current.EnableJapaneseStudyMode = true;
        legacyLoaded.Current.UiLanguage = "ja";
        legacyLoaded.Save(legacyLoaded.Current);

        var reloaded = new SettingsService(_tempDir);
        Assert.True(reloaded.Current.EnableSecondTranslationLayer);
        Assert.Equal("en", reloaded.Current.SecondLayerTargetLanguage);
        Assert.True(reloaded.Current.EnableWheelZoomOnPopup);
        Assert.True(reloaded.Current.EnableJapaneseRomajiLayer);
        Assert.True(reloaded.Current.EnableJapaneseStudyMode);
        Assert.Equal("ja", reloaded.Current.UiLanguage);
        Assert.Equal("vi", reloaded.Current.PrimaryTargetLanguage);
        Assert.Equal("en", reloaded.Current.SecondaryTargetLanguage);
    }

    [Fact]
    public void NormalizesInvalidUiLanguageToVietnamese()
    {
        var svc = new SettingsService(_tempDir);
        File.WriteAllText(svc.SettingsPath, """
        {
          "UiLanguage": "fr-FR"
        }
        """);

        var loaded = new SettingsService(_tempDir);
        Assert.Equal("vi", loaded.Current.UiLanguage);

        loaded.Current.UiLanguage = "EN-US";
        loaded.Save(loaded.Current);
        var reloaded = new SettingsService(_tempDir);
        Assert.Equal("en", reloaded.Current.UiLanguage);
    }

    [Fact]
    public void TryParsePopupFontSize_AcceptsDotAndCommaDecimalsRegardlessOfCulture()
    {
        Assert.True(SettingsWindow.TryParsePopupFontSize("13.5", out double fDot));
        Assert.Equal(13.5, fDot);

        Assert.True(SettingsWindow.TryParsePopupFontSize("13,5", out double fComma));
        Assert.Equal(13.5, fComma);

        Assert.True(SettingsWindow.TryParsePopupFontSize(" 11 ", out double fMin));
        Assert.Equal(11.0, fMin);

        Assert.True(SettingsWindow.TryParsePopupFontSize("26", out double fMax));
        Assert.Equal(26.0, fMax);

        Assert.False(SettingsWindow.TryParsePopupFontSize("10.5", out _));
        Assert.False(SettingsWindow.TryParsePopupFontSize("26.5", out _));
        Assert.False(SettingsWindow.TryParsePopupFontSize("abc", out _));
        Assert.False(SettingsWindow.TryParsePopupFontSize("", out _));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
