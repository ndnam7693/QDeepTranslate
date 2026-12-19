using System.Net.Http;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class DeepLEngine : ITranslationEngine
{
    private readonly HttpClient _http;
    private readonly SettingsService _settings;

    public string Name => "DeepL";
    public string DisplayName => "DeepL";
    public bool RequiresApiKey => true;

    public DeepLEngine(HttpClient httpClient, SettingsService settings)
    {
        _http = httpClient;
        _settings = settings;
    }

    public bool IsConfigured() => !string.IsNullOrWhiteSpace(_settings.GetDeepLApiKey());

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        var apiKey = _settings.GetDeepLApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new TranslationResult
            {
                Success = false,
                EngineUsed = Name,
                TargetLanguage = request.TargetLanguage,
                RequiresApiKeySetup = true,
                ErrorMessage = LocalizationService.Get("err.deepl.missing_key")
            };
        }

        string baseUrl = apiKey.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
            ? "https://api-free.deepl.com/v2/translate"
            : "https://api.deepl.com/v2/translate";

        string targetLang = MapDeepLTarget(request.TargetLanguage);

        var bodyDict = new Dictionary<string, object>
        {
            ["text"] = new[] { request.Text },
            ["target_lang"] = targetLang
        };

        if (!string.IsNullOrWhiteSpace(request.SourceLanguage) &&
            !string.Equals(request.SourceLanguage, "auto", StringComparison.OrdinalIgnoreCase))
        {
            bodyDict["source_lang"] = MapDeepLSource(request.SourceLanguage);
        }

        // Append Glossary context cue via DeepL context parameter if matched terms exist
        if (request.GlossaryMatches.Count > 0)
        {
            var terms = string.Join("; ", request.GlossaryMatches.Take(10).Select(g => $"{g.Source} = {g.Target}"));
            bodyDict["context"] = $"Technical glossary: {terms}";
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            var payload = JsonSerializer.Serialize(bodyDict);
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {apiKey}");

            using var resp = await _http.SendAsync(req, cts.Token);
            var json = await resp.Content.ReadAsStringAsync(cts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                string detail = (int)resp.StatusCode == 400 && json.Contains("target_lang", StringComparison.OrdinalIgnoreCase)
                    ? LocalizationService.Format("err.deepl.unsupported_target", targetLang)
                    : $"DeepL HTTP {(int)resp.StatusCode}: {ExtractErrorMessage(json)}";

                return new TranslationResult
                {
                    Success = false,
                    EngineUsed = Name,
                    TargetLanguage = request.TargetLanguage,
                    ErrorMessage = detail
                };
            }

            using var doc = JsonDocument.Parse(json);
            var first = doc.RootElement.GetProperty("translations")[0];
            string translated = first.GetProperty("text").GetString() ?? "";
            string detected = first.TryGetProperty("detected_source_language", out var ds)
                ? ds.GetString()?.ToLowerInvariant() ?? request.SourceLanguage
                : request.SourceLanguage;

            return new TranslationResult
            {
                Success = true,
                TranslatedText = translated.Trim(),
                DetectedSourceLanguage = detected,
                TargetLanguage = request.TargetLanguage,
                EngineUsed = Name,
                MatchedGlossary = request.GlossaryMatches
            };
        }
        catch (Exception ex)
        {
            return new TranslationResult
            {
                Success = false,
                EngineUsed = Name,
                TargetLanguage = request.TargetLanguage,
                ErrorMessage = LocalizationService.Format("err.deepl.api", ex.Message)
            };
        }
    }

    private static string MapDeepLTarget(string code) => code.ToLowerInvariant() switch
    {
        "en" => "EN-US",
        "vi" => "VI",
        "ja" => "JA",
        "zh" => "ZH-HANS",
        _ => code.ToUpperInvariant()
    };

    private static string MapDeepLSource(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "ZH",
        _ => code.ToUpperInvariant()
    };

    private static string ExtractErrorMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var msg))
                return msg.GetString() ?? json;
        }
        catch { }
        return json.Length > 140 ? json[..140] : json;
    }
}
