using System.IO;
using System.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Drawing = System.Drawing;

namespace QDeepTranslate.Services.Ocr;

public sealed record OcrRecognitionResult(bool Success, string Text, string LanguageUsed, string? ErrorMessage = null);

public sealed class WindowsOcrService
{
    public IReadOnlyList<string> GetAvailableLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(l => l.LanguageTag)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public async Task<OcrRecognitionResult> RecognizeAsync(Drawing.Bitmap bitmap, string preferredLanguage = "auto")
    {
        try
        {
            byte[] pngBytes = ScreenCaptureService.BitmapToPngBytes(bitmap);
            using var ms = new MemoryStream(pngBytes);
            using var ras = ms.AsRandomAccessStream();

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            if (!string.Equals(preferredLanguage, "auto", StringComparison.OrdinalIgnoreCase))
            {
                var explicitEngine = CreateEngine(preferredLanguage);
                if (explicitEngine == null)
                {
                    return new OcrRecognitionResult(false, string.Empty, preferredLanguage,
                        LocalizationService.Format("err.ocr.lang_missing", preferredLanguage));
                }

                var explicitRes = await explicitEngine.RecognizeAsync(softwareBitmap);
                return new OcrRecognitionResult(true, FormatOcrLines(explicitRes), explicitEngine.RecognizerLanguage.LanguageTag);
            }

            // Auto mode: prefer en-US first; if Japanese available, also check Japanese if result is empty or short/garbled
            var available = OcrEngine.AvailableRecognizerLanguages.ToList();
            if (available.Count == 0)
            {
                return new OcrRecognitionResult(false, string.Empty, "none",
                    LocalizationService.Get("err.ocr.no_pack"));
            }

            var enLang = available.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            var jaLang = available.FirstOrDefault(l => l.LanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase));

            OcrEngine? primaryEngine = enLang != null ? OcrEngine.TryCreateFromLanguage(enLang) : OcrEngine.TryCreateFromUserProfileLanguages();
            primaryEngine ??= OcrEngine.TryCreateFromLanguage(available[0]);

            string primaryText = string.Empty;
            string primaryTag = primaryEngine?.RecognizerLanguage.LanguageTag ?? "en-US";

            if (primaryEngine != null)
            {
                var res = await primaryEngine.RecognizeAsync(softwareBitmap);
                primaryText = FormatOcrLines(res);
            }

            // If Japanese is installed and English result looks empty or mostly symbols, try Japanese
            if (jaLang != null && primaryTag != jaLang.LanguageTag && NeedsJapaneseRetry(primaryText))
            {
                var jaEngine = OcrEngine.TryCreateFromLanguage(jaLang);
                if (jaEngine != null)
                {
                    var jaRes = await jaEngine.RecognizeAsync(softwareBitmap);
                    var jaText = FormatOcrLines(jaRes);
                    if (ContainsJapanese(jaText) || jaText.Length > primaryText.Length)
                        return new OcrRecognitionResult(true, jaText, jaLang.LanguageTag);
                }
            }

            return new OcrRecognitionResult(true, primaryText, primaryTag);
        }
        catch (Exception ex)
        {
            return new OcrRecognitionResult(false, string.Empty, preferredLanguage, LocalizationService.Format("err.ocr.failed", ex.Message));
        }
    }

    private static OcrEngine? CreateEngine(string langTag)
    {
        try
        {
            var lang = new Language(langTag);
            if (OcrEngine.IsLanguageSupported(lang))
                return OcrEngine.TryCreateFromLanguage(lang);

            var match = OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith(langTag, StringComparison.OrdinalIgnoreCase));
            return match != null ? OcrEngine.TryCreateFromLanguage(match) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatOcrLines(OcrResult result)
    {
        if (result.Lines == null || result.Lines.Count == 0)
            return result.Text?.Trim() ?? string.Empty;

        var sb = new StringBuilder();
        foreach (var line in result.Lines)
        {
            if (!string.IsNullOrWhiteSpace(line.Text))
                sb.AppendLine(line.Text.Trim());
        }
        return sb.ToString().Trim();
    }

    private static bool NeedsJapaneseRetry(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        int alphaNum = text.Count(char.IsLetterOrDigit);
        return alphaNum < 3;
    }

    private static bool ContainsJapanese(string text) =>
        text.Any(c => (c >= '\u3040' && c <= '\u30FF') || (c >= '\u4E00' && c <= '\u9FFF'));

    /// <summary>
    /// Detects typical en-US Windows OCR misreads when scanning Vietnamese text (umlauts/mid-word uppercase noise).
    /// </summary>
    public static bool LooksLikeGarbledVietnamese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        // Non-Vietnamese umlauts produced by en-US OCR reading Vietnamese ư, ơ, â, ă, đ
        const string umlautNoise = "öüäÖÜÄ";
        int umlautCount = text.Count(c => umlautNoise.Contains(c));
        if (umlautCount >= 1) return true;

        // Mid-word unexpected uppercase after lowercase (e.g. "chCr", "giÜ")
        int midWordUpperNoise = 0;
        for (int i = 1; i < text.Length; i++)
        {
            if (char.IsLower(text[i - 1]) && char.IsUpper(text[i]))
                midWordUpperNoise++;
        }

        // Combined with single acute/grave/tilde accents that en-US OCR still picks up ("tiép", "vå")
        int accentedChars = text.Count(c => "éèáàóòúùíìýỳÉÈÁÀÓÒÚÙÍÌåäöüÜ".Contains(c));
        return midWordUpperNoise >= 2 && accentedChars >= 1;
    }
}
