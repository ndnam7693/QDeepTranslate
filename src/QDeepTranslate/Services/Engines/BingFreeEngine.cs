using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class BingFreeEngine : ITranslationEngine
{
    private readonly HttpClient _http;
    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public string Name => "Bing";
    public string DisplayName => "Bing";
    public bool RequiresApiKey => false;

    public BingFreeEngine(HttpClient httpClient)
    {
        _http = httpClient;
    }

    public bool IsConfigured() => true;

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return new TranslationResult { Success = true, EngineUsed = Name, TargetLanguage = request.TargetLanguage };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var token = await GetEdgeTokenAsync(cts.Token);
            if (!string.IsNullOrWhiteSpace(token))
            {
                string to = MapBingLang(request.TargetLanguage);
                string fromParam = request.SourceLanguage is "auto" or "" ? "" : $"&from={Uri.EscapeDataString(MapBingLang(request.SourceLanguage))}";
                string url = $"https://api-edge.cognitive.microsofttranslator.com/translate?api-version=3.0&to={Uri.EscapeDataString(to)}{fromParam}";

                var payload = JsonSerializer.Serialize(new[] { new { Text = request.Text } });
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var resp = await _http.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(json);
                    var first = doc.RootElement[0];
                    string translated = first.GetProperty("translations")[0].GetProperty("text").GetString() ?? "";
                    string detected = first.TryGetProperty("detectedLanguage", out var dl)
                        ? dl.GetProperty("language").GetString() ?? request.SourceLanguage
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
            }

            // Secondary zero-key fallback: MyMemory (requires explicit source lang, not "auto")
            string srcFallback = request.SourceLanguage is "auto" or "" ? LanguageDetector.Detect(request.Text) : request.SourceLanguage;
            if (srcFallback == "auto") srcFallback = "en";
            string mmUrl = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(request.Text)}&langpair={Uri.EscapeDataString(srcFallback)}|{Uri.EscapeDataString(request.TargetLanguage)}";
            using var mmResp = await _http.GetAsync(mmUrl, cts.Token);
            if (mmResp.IsSuccessStatusCode)
            {
                var mmJson = await mmResp.Content.ReadAsStringAsync(cts.Token);
                using var mmDoc = JsonDocument.Parse(mmJson);
                if (mmDoc.RootElement.TryGetProperty("responseData", out var rd) &&
                    rd.TryGetProperty("translatedText", out var tt))
                {
                    return new TranslationResult
                    {
                        Success = true,
                        TranslatedText = (tt.GetString() ?? "").Trim(),
                        DetectedSourceLanguage = srcFallback,
                        TargetLanguage = request.TargetLanguage,
                        EngineUsed = Name,
                        MatchedGlossary = request.GlossaryMatches
                    };
                }
            }

            return new TranslationResult
            {
                Success = false,
                EngineUsed = Name,
                TargetLanguage = request.TargetLanguage,
                ErrorMessage = LocalizationService.Get("err.bing.connect")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TranslationResult
            {
                Success = false,
                EngineUsed = Name,
                TargetLanguage = request.TargetLanguage,
                ErrorMessage = LocalizationService.Format("err.bing.api", ex.Message)
            };
        }
    }

    private async Task<string?> GetEdgeTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            return _cachedToken;

        try
        {
            using var resp = await _http.GetAsync("https://edge.microsoft.com/translate/auth", ct);
            if (!resp.IsSuccessStatusCode) return null;
            var token = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (!string.IsNullOrEmpty(token))
            {
                _cachedToken = token;
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(8);
                return token;
            }
        }
        catch
        {
            // Ignore and fallback
        }
        return null;
    }

    private static string MapBingLang(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "zh-Hans",
        _ => code.ToLowerInvariant()
    };
}
