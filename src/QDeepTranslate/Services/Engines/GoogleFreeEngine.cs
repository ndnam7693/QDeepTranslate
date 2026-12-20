using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class GoogleFreeEngine : ITranslationEngine
{
    private sealed record GoogleEndpoint(
        string Id,
        string BaseUrlTemplate,
        Func<string, string, (string TranslatedText, string DetectedLang)> Parser);

    private static readonly GoogleEndpoint[] Endpoints =
    {
        new(
            "googleapis-gtx",
            "https://translate.googleapis.com/translate_a/single?client=gtx&sl={0}&tl={1}&dt=t",
            ParseSingleArrayResponse),
        new(
            "clients5-dict",
            "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl={0}&tl={1}",
            ParseDictChromeResponse),
        new(
            "google-at",
            "https://translate.google.com/translate_a/single?client=at&sl={0}&tl={1}&dt=t",
            ParseSingleArrayResponse)
    };

    private readonly HttpClient _http;
    private readonly TimeSpan _cooldownDuration;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);

    public string Name => "Google";
    public string DisplayName => "Google";
    public bool RequiresApiKey => false;

    public GoogleFreeEngine(HttpClient httpClient, TimeSpan? cooldownDuration = null)
    {
        _http = httpClient;
        _cooldownDuration = cooldownDuration ?? TimeSpan.FromSeconds(60);
    }

    public bool IsConfigured() => true;

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return new TranslationResult { Success = true, EngineUsed = Name, TargetLanguage = request.TargetLanguage };

        string sl = string.IsNullOrWhiteSpace(request.SourceLanguage) ? "auto" : MapCode(request.SourceLanguage);
        string tl = MapCode(request.TargetLanguage);

        int lastStatus = 0;
        string? lastError = null;

        try
        {
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TimeSpan.FromSeconds(10));

            foreach (var endpoint in SelectEndpointsForAttempt())
            {
                if (totalCts.IsCancellationRequested) break;

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(5));

                try
                {
                    using var resp = await SendEndpointRequestAsync(endpoint, sl, tl, request.Text, attemptCts.Token);
                    int code = (int)resp.StatusCode;

                    if (code is 429 or 403)
                    {
                        lastStatus = code;
                        _cooldownUntil[endpoint.Id] = DateTimeOffset.UtcNow + _cooldownDuration;
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        lastStatus = code;
                        continue;
                    }

                    var json = await resp.Content.ReadAsStringAsync(attemptCts.Token);
                    var (translated, detected) = endpoint.Parser(json, request.SourceLanguage);
                    if (!string.IsNullOrWhiteSpace(translated))
                    {
                        return new TranslationResult
                        {
                            Success = true,
                            TranslatedText = translated,
                            DetectedSourceLanguage = detected,
                            TargetLanguage = request.TargetLanguage,
                            EngineUsed = Name,
                            MatchedGlossary = request.GlossaryMatches
                        };
                    }

                    lastError = "Empty Google response.";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }

        string errMsg = lastStatus == 429
            ? LocalizationService.Get("err.google.rate_limit")
            : lastStatus > 0
                ? $"Google HTTP {lastStatus}"
                : LocalizationService.Format("err.google.api", lastError ?? "Timeout");

        return new TranslationResult
        {
            Success = false,
            EngineUsed = Name,
            TargetLanguage = request.TargetLanguage,
            ErrorMessage = errMsg
        };
    }

    private IEnumerable<GoogleEndpoint> SelectEndpointsForAttempt()
    {
        var now = DateTimeOffset.UtcNow;
        var active = Endpoints
            .Where(ep => !_cooldownUntil.TryGetValue(ep.Id, out var until) || now >= until)
            .ToArray();

        if (active.Length > 0)
            return active;

        // All endpoints are cooling down: retry only the one expiring earliest
        var earliest = Endpoints
            .OrderBy(ep => _cooldownUntil.TryGetValue(ep.Id, out var until) ? until : DateTimeOffset.MinValue)
            .First();
        return new[] { earliest };
    }

    private async Task<HttpResponseMessage> SendEndpointRequestAsync(
        GoogleEndpoint endpoint,
        string sl,
        string tl,
        string text,
        CancellationToken ct)
    {
        string baseUrl = string.Format(endpoint.BaseUrlTemplate, Uri.EscapeDataString(sl), Uri.EscapeDataString(tl));
        if (text.Length > 1000)
        {
            using var form = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("q", text) });
            return await _http.PostAsync(baseUrl, form, ct);
        }

        string url = $"{baseUrl}&q={Uri.EscapeDataString(text)}";
        return await _http.GetAsync(url, ct);
    }

    /// <summary>
    /// Parses Google translate_a/single nested segment arrays and optional root[2] detected language.
    /// </summary>
    public static (string TranslatedText, string DetectedLang) ParseSingleArrayResponse(
        string json,
        string fallbackSourceLang)
    {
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

        string detected = fallbackSourceLang;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String)
            detected = root[2].GetString() ?? detected;

        return (sb.ToString().Trim(), detected);
    }

    /// <summary>
    /// Parses Google dict-chrome-ex responses: [["text","en"]] (auto) or ["text"] (explicit source).
    /// </summary>
    public static (string TranslatedText, string DetectedLang) ParseDictChromeResponse(
        string json,
        string fallbackSourceLang)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            return (string.Empty, fallbackSourceLang);

        var sb = new StringBuilder();
        string detected = fallbackSourceLang;

        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0)
            {
                if (item[0].ValueKind == JsonValueKind.String)
                    sb.Append(item[0].GetString());
                if (item.GetArrayLength() > 1 && item[1].ValueKind == JsonValueKind.String)
                    detected = item[1].GetString() ?? detected;
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                sb.Append(item.GetString());
            }
        }

        return (sb.ToString().Trim(), detected);
    }

    private static string MapCode(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "zh-CN",
        _ => code.ToLowerInvariant()
    };
}
