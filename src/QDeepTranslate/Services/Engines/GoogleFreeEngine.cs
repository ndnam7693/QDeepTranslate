using System.Net.Http;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class GoogleFreeEngine : ITranslationEngine
{
    private readonly HttpClient _http;

    public string Name => "Google";
    public string DisplayName => "Google";
    public bool RequiresApiKey => false;

    public GoogleFreeEngine(HttpClient httpClient)
    {
        _http = httpClient;
    }

    public bool IsConfigured() => true;

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return new TranslationResult { Success = true, EngineUsed = Name, TargetLanguage = request.TargetLanguage };

        string sl = string.IsNullOrWhiteSpace(request.SourceLanguage) ? "auto" : MapCode(request.SourceLanguage);
        string tl = MapCode(request.TargetLanguage);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            HttpResponseMessage resp;
            if (request.Text.Length > 1000)
            {
                string postUrl = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t";
                using var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("q", request.Text)
                });
                resp = await _http.PostAsync(postUrl, form, cts.Token);
            }
            else
            {
                string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t&q={Uri.EscapeDataString(request.Text)}";
                resp = await _http.GetAsync(url, cts.Token);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new TranslationResult
                    {
                        Success = false,
                        EngineUsed = Name,
                        TargetLanguage = request.TargetLanguage,
                        ErrorMessage = $"Google HTTP {(int)resp.StatusCode}"
                    };
                }

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var sb = new StringBuilder();
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Array)
                {
                    foreach (var seg in root[0].EnumerateArray())
                    {
                        if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                            sb.Append(seg[0].GetString());
                    }
                }

                string detected = request.SourceLanguage;
                if (root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String)
                    detected = root[2].GetString() ?? detected;

                return new TranslationResult
                {
                    Success = true,
                    TranslatedText = sb.ToString().Trim(),
                    DetectedSourceLanguage = detected,
                    TargetLanguage = request.TargetLanguage,
                    EngineUsed = Name,
                    MatchedGlossary = request.GlossaryMatches
                };
            }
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
                ErrorMessage = LocalizationService.Format("err.google.api", ex.Message)
            };
        }
    }

    private static string MapCode(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "zh-CN",
        _ => code.ToLowerInvariant()
    };
}
