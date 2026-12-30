using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class BingFreeEngine : ITranslationEngine
{
    private const int MaxChunkChars = 900;

    private sealed record BingSession(
        string Origin,
        string Ig,
        string Iid,
        string Key,
        string Token,
        DateTimeOffset ExpiresAt);

    private static readonly Regex IgRegex = new(@"IG\s*:\s*""([A-Za-z0-9]+)""", RegexOptions.Compiled);
    private static readonly Regex IidRegex = new(@"data-iid=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex AbuseTokenRegex = new(@"params_AbusePreventionHelper\s*=\s*\[(\d+)\s*,\s*""([^""]+)""", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private BingSession? _cachedSession;
    private int _requestSeq;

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
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            var bingResult = await TranslateViaBingV3Async(request, cts.Token);
            if (bingResult != null)
                return bingResult;

            // Secondary zero-key fallback: MyMemory (guarded against quota-warning HTTP 200 payloads and 500-char limit)
            if (request.Text.Length <= 500)
            {
                string srcFallback = request.SourceLanguage is "auto" or "" ? LanguageDetector.Detect(request.Text) : request.SourceLanguage;
                if (srcFallback == "auto") srcFallback = "en";
                string mmUrl = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(request.Text)}&langpair={Uri.EscapeDataString(srcFallback)}|{Uri.EscapeDataString(request.TargetLanguage)}";
                using var mmResp = await _http.GetAsync(mmUrl, cts.Token);
                if (mmResp.IsSuccessStatusCode)
                {
                    var mmJson = await mmResp.Content.ReadAsStringAsync(cts.Token);
                    if (TryParseMyMemoryResponse(mmJson, out string mmText))
                    {
                        return new TranslationResult
                        {
                            Success = true,
                            TranslatedText = mmText,
                            DetectedSourceLanguage = srcFallback,
                            TargetLanguage = request.TargetLanguage,
                            EngineUsed = Name,
                            MatchedGlossary = request.GlossaryMatches
                        };
                    }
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

    private async Task<TranslationResult?> TranslateViaBingV3Async(TranslationRequest request, CancellationToken ct)
    {
        var chunks = SplitIntoChunks(request.Text, MaxChunkChars);
        var combined = new StringBuilder();
        string detectedLang = request.SourceLanguage;

        for (int i = 0; i < chunks.Count; i++)
        {
            var chunkRes = await TranslateSingleChunkViaBingV3Async(
                chunks[i],
                request.SourceLanguage,
                request.TargetLanguage,
                allowRetryFreshSession: true,
                ct);

            if (!chunkRes.Ok)
                return null;

            if (i == 0 && !string.IsNullOrWhiteSpace(chunkRes.DetectedLang))
                detectedLang = chunkRes.DetectedLang;

            if (i > 0 && combined.Length > 0 && !char.IsWhiteSpace(combined[^1]))
                combined.Append(' ');

            combined.Append(chunkRes.TranslatedText);
        }

        string finalText = combined.ToString().Trim();
        if (string.IsNullOrWhiteSpace(finalText))
            return null;

        return new TranslationResult
        {
            Success = true,
            TranslatedText = finalText,
            DetectedSourceLanguage = detectedLang,
            TargetLanguage = request.TargetLanguage,
            EngineUsed = Name,
            MatchedGlossary = request.GlossaryMatches
        };
    }

    private async Task<(bool Ok, string TranslatedText, string DetectedLang)> TranslateSingleChunkViaBingV3Async(
        string chunk,
        string sourceLang,
        string targetLang,
        bool allowRetryFreshSession,
        CancellationToken ct)
    {
        var session = await GetOrRefreshSessionAsync(forceRefresh: false, ct);
        if (session == null)
            return (false, string.Empty, sourceLang);

        int seq = Interlocked.Increment(ref _requestSeq);
        string fromLang = sourceLang is "auto" or "" ? "auto-detect" : MapBingLang(sourceLang);
        string toLang = MapBingLang(targetLang);
        string url = $"{session.Origin}/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(session.Ig)}&IID={Uri.EscapeDataString(session.Iid)}.{seq}";

        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("fromLang", fromLang),
            new KeyValuePair<string, string>("to", toLang),
            new KeyValuePair<string, string>("text", chunk),
            new KeyValuePair<string, string>("token", session.Token),
            new KeyValuePair<string, string>("key", session.Key)
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        req.Headers.TryAddWithoutValidation("Referer", $"{session.Origin}/translator");

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (allowRetryFreshSession && (int)resp.StatusCode is 401 or 403 or 429)
            {
                InvalidateSession(session);
                return await TranslateSingleChunkViaBingV3Async(chunk, sourceLang, targetLang, allowRetryFreshSession: false, ct);
            }
            return (false, string.Empty, sourceLang);
        }

        var json = await resp.Content.ReadAsStringAsync(ct);
        var (ok, shouldRefreshSession, translated, detected) = ParseBingV3Response(json, sourceLang);
        if (ok)
            return (true, translated, detected);

        if (shouldRefreshSession && allowRetryFreshSession)
        {
            InvalidateSession(session);
            return await TranslateSingleChunkViaBingV3Async(chunk, sourceLang, targetLang, allowRetryFreshSession: false, ct);
        }

        return (false, string.Empty, sourceLang);
    }

    private async Task<BingSession?> GetOrRefreshSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        var current = _cachedSession;
        if (!forceRefresh && current != null && DateTimeOffset.UtcNow < current.ExpiresAt)
            return current;

        await _sessionLock.WaitAsync(ct);
        try
        {
            current = _cachedSession;
            if (!forceRefresh && current != null && DateTimeOffset.UtcNow < current.ExpiresAt)
                return current;

            using var resp = await _http.GetAsync("https://www.bing.com/translator", ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            string html = await resp.Content.ReadAsStringAsync(ct);
            var igMatch = IgRegex.Match(html);
            var abuseMatch = AbuseTokenRegex.Match(html);
            if (!igMatch.Success || !abuseMatch.Success)
                return null;

            var iidMatch = IidRegex.Match(html);
            string origin = resp.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "https://www.bing.com";
            string iid = iidMatch.Success ? iidMatch.Groups[1].Value : "translator.5028";

            var fresh = new BingSession(
                Origin: origin,
                Ig: igMatch.Groups[1].Value,
                Iid: iid,
                Key: abuseMatch.Groups[1].Value,
                Token: abuseMatch.Groups[2].Value,
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10));

            _cachedSession = fresh;
            Interlocked.Exchange(ref _requestSeq, 0);
            return fresh;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private void InvalidateSession(BingSession expired)
    {
        Interlocked.CompareExchange(ref _cachedSession, null, expired);
    }

    public Task<string?> TransliterateJapaneseToRomajiAsync(string japaneseText, CancellationToken ct = default) =>
        TransliterateJapaneseToRomajiCoreAsync(japaneseText, allowRetryFreshSession: true, ct);

    private async Task<string?> TransliterateJapaneseToRomajiCoreAsync(
        string japaneseText,
        bool allowRetryFreshSession,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(japaneseText))
            return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var session = await GetOrRefreshSessionAsync(forceRefresh: false, cts.Token);
            if (session == null)
                return null;

            int seq = Interlocked.Increment(ref _requestSeq);
            string url = $"{session.Origin}/ttransliteratev3?isVertical=1&IG={Uri.EscapeDataString(session.Ig)}&IID={Uri.EscapeDataString(session.Iid)}.{seq}";

            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("language", "ja"),
                new KeyValuePair<string, string>("fromScript", "Jpan"),
                new KeyValuePair<string, string>("toScript", "Latn"),
                new KeyValuePair<string, string>("text", japaneseText),
                new KeyValuePair<string, string>("token", session.Token),
                new KeyValuePair<string, string>("key", session.Key)
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            req.Headers.TryAddWithoutValidation("Referer", $"{session.Origin}/translator");

            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if (allowRetryFreshSession && (int)resp.StatusCode is 401 or 403 or 429)
                {
                    InvalidateSession(session);
                    return await TransliterateJapaneseToRomajiCoreAsync(japaneseText, allowRetryFreshSession: false, ct);
                }
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            var parsed = ParseBingTransliterateResponse(json);
            if (!string.IsNullOrWhiteSpace(parsed))
                return parsed;

            if (allowRetryFreshSession && json.Contains("statusCode", StringComparison.OrdinalIgnoreCase) &&
                !json.Contains("\"statusCode\":400", StringComparison.OrdinalIgnoreCase))
            {
                InvalidateSession(session);
                return await TransliterateJapaneseToRomajiCoreAsync(japaneseText, allowRetryFreshSession: false, ct);
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static string? ParseBingTransliterateResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return null;

            var first = root[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("text", out var txtProp) ||
                txtProp.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string text = (txtProp.GetString() ?? string.Empty).Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<string> SplitIntoChunks(string text, int maxChunkLength = MaxChunkChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChunkLength)
            return new[] { text };

        var chunks = new List<string>();
        int start = 0;
        int minPreferredCut = Math.Max(1, maxChunkLength / 3);

        while (start < text.Length)
        {
            int remaining = text.Length - start;
            if (remaining <= maxChunkLength)
            {
                chunks.Add(text[start..]);
                break;
            }

            int cut = -1;
            int searchEnd = start + maxChunkLength;

            int nlIdx = text.LastIndexOf('\n', searchEnd - 1, maxChunkLength);
            if (nlIdx >= start + minPreferredCut)
            {
                cut = nlIdx + 1;
            }
            else
            {
                for (int i = searchEnd - 1; i >= start + minPreferredCut; i--)
                {
                    char c = text[i];
                    if (c is '。' or '！' or '？' ||
                        ((c is '.' or '!' or '?') && (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1]))))
                    {
                        cut = i + 1;
                        break;
                    }
                }
            }

            if (cut <= start)
            {
                int wsIdx = text.LastIndexOf(' ', searchEnd - 1, maxChunkLength);
                cut = wsIdx > start + minPreferredCut ? wsIdx + 1 : searchEnd;
            }

            chunks.Add(text[start..cut]);
            start = cut;
        }

        return chunks;
    }

    public static (bool Ok, bool ShouldRefreshSession, string TranslatedText, string DetectedLang) ParseBingV3Response(
        string json,
        string fallbackSourceLang)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("statusCode", out var scProp) &&
                    scProp.ValueKind == JsonValueKind.Number &&
                    scProp.TryGetInt32(out int statusCode))
                {
                    // HTTP 200 payload with statusCode 400 is a bad/oversized request, not an expired session token
                    bool refresh = statusCode != 400;
                    return (false, refresh, string.Empty, fallbackSourceLang);
                }
                return (false, true, string.Empty, fallbackSourceLang);
            }

            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return (false, false, string.Empty, fallbackSourceLang);

            var first = root[0];
            if (!first.TryGetProperty("translations", out var translations) ||
                translations.ValueKind != JsonValueKind.Array ||
                translations.GetArrayLength() == 0)
            {
                return (false, false, string.Empty, fallbackSourceLang);
            }

            string translated = (translations[0].TryGetProperty("text", out var txt) ? txt.GetString() : null)?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(translated))
                return (false, false, string.Empty, fallbackSourceLang);

            string detected = fallbackSourceLang;
            if (first.TryGetProperty("detectedLanguage", out var dl) &&
                dl.TryGetProperty("language", out var dlLang) &&
                dlLang.ValueKind == JsonValueKind.String)
            {
                detected = dlLang.GetString() ?? detected;
            }

            return (true, false, translated, detected);
        }
        catch
        {
            return (false, false, string.Empty, fallbackSourceLang);
        }
    }

    public static bool TryParseMyMemoryResponse(string json, out string translatedText)
    {
        translatedText = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("responseStatus", out var statusProp) &&
                statusProp.ValueKind == JsonValueKind.Number &&
                statusProp.TryGetInt32(out int statusCode) &&
                statusCode != 200)
            {
                return false;
            }

            if (!root.TryGetProperty("responseData", out var rd) ||
                !rd.TryGetProperty("translatedText", out var tt))
            {
                return false;
            }

            string text = (tt.GetString() ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text) ||
                text.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            translatedText = text;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string MapBingLang(string code) => code.ToLowerInvariant() switch
    {
        "zh" => "zh-Hans",
        _ => code.ToLowerInvariant()
    };
}
