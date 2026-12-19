using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QDeepTranslate.Services;

public sealed record ConnectionTestResult(bool Success, string Message, string? ResolvedModel = null);

public static class ConnectionTester
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static async Task<ConnectionTestResult> TestGeminiAsync(
        string apiKey,
        string model,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ConnectionTestResult(false, LocalizationService.Get("conn.gemini.missing_key"));

        string cleanKey = apiKey.Trim();
        string requested = string.IsNullOrWhiteSpace(model) ? "auto" : model.Trim();
        var candidates = new List<string>();

        if (!string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(requested);
        }
        else
        {
            var discovered = await GeminiModelResolver.GetRankedCandidatesAsync(Http, cleanKey, ct: ct);
            candidates.AddRange(discovered.Take(5));
        }

        string probePayload = JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = "Hi" } } } },
            generationConfig = new { maxOutputTokens = 4 }
        });

        var sw = Stopwatch.StartNew();
        bool expandedFallback = false;
        int lastCode = 0;

        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (ct.IsCancellationRequested) break;

                string candidate = candidates[i];
                string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(candidate)}:generateContent?key={Uri.EscapeDataString(cleanKey)}";

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(6));

                HttpResponseMessage resp;
                try
                {
                    using var content = new StringContent(probePayload, Encoding.UTF8, "application/json");
                    resp = await Http.PostAsync(url, content, attemptCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lastCode = 408;
                    if (!expandedFallback)
                    {
                        expandedFallback = true;
                        var discovered = await GeminiModelResolver.GetRankedCandidatesAsync(Http, cleanKey, excludeModel: candidate, ct: ct);
                        foreach (var alt in discovered.Take(5))
                        {
                            if (!candidates.Contains(alt, StringComparer.OrdinalIgnoreCase))
                                candidates.Add(alt);
                        }
                    }
                    continue;
                }

                using (resp)
                {
                    lastCode = (int)resp.StatusCode;

                    if (resp.IsSuccessStatusCode)
                    {
                        sw.Stop();
                        bool autoSwitched = !string.Equals(requested, candidate, StringComparison.OrdinalIgnoreCase);
                        string msg = autoSwitched
                            ? LocalizationService.Format("conn.gemini.ok_auto", sw.ElapsedMilliseconds, candidate)
                            : LocalizationService.Format("conn.gemini.ok", sw.ElapsedMilliseconds, candidate);
                        return new ConnectionTestResult(true, msg, candidate);
                    }

                    string rawErr = await resp.Content.ReadAsStringAsync(attemptCts.Token);
                    if (lastCode is 401 or 403 || (lastCode == 400 && rawErr.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase)))
                        return new ConnectionTestResult(false, LocalizationService.Format("conn.gemini.invalid_key", lastCode));

                    if (lastCode == 429)
                        return new ConnectionTestResult(false, LocalizationService.Get("conn.gemini.rate_limit"));

                    bool modelUnavailable = lastCode is 404 or 500 or 503 ||
                        (lastCode == 400 && (rawErr.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                                             rawErr.Contains("no longer available", StringComparison.OrdinalIgnoreCase) ||
                                             rawErr.Contains("deprecated", StringComparison.OrdinalIgnoreCase)));

                    if (modelUnavailable && !expandedFallback)
                    {
                        expandedFallback = true;
                        var discovered = await GeminiModelResolver.GetRankedCandidatesAsync(Http, cleanKey, excludeModel: candidate, ct: ct);
                        foreach (var alt in discovered.Take(5))
                        {
                            if (!candidates.Contains(alt, StringComparer.OrdinalIgnoreCase))
                                candidates.Add(alt);
                        }
                    }
                    else if (!modelUnavailable)
                    {
                        return new ConnectionTestResult(false, LocalizationService.Format("conn.gemini.http_err", lastCode));
                    }
                }
            }

            return new ConnectionTestResult(false, LocalizationService.Format("conn.gemini.no_model", lastCode));
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(false, LocalizationService.Format("conn.network_err", ex.Message));
        }
    }

    public static async Task<ConnectionTestResult> TestDeepLAsync(
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ConnectionTestResult(false, LocalizationService.Get("conn.deepl.missing_key"));

        string cleanKey = apiKey.Trim();
        string url = cleanKey.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
            ? "https://api-free.deepl.com/v2/usage"
            : "https://api.deepl.com/v2/usage";

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {cleanKey}");

            using var resp = await Http.SendAsync(req, ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                return code is 401 or 403
                    ? new ConnectionTestResult(false, LocalizationService.Format("conn.deepl.invalid_key", code))
                    : new ConnectionTestResult(false, LocalizationService.Format("conn.deepl.http_err", code));
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            long count = doc.RootElement.TryGetProperty("character_count", out var c) ? c.GetInt64() : 0;
            long limit = doc.RootElement.TryGetProperty("character_limit", out var l) ? l.GetInt64() : 0;

            return new ConnectionTestResult(true, LocalizationService.Format("conn.deepl.ok", sw.ElapsedMilliseconds, count.ToString("N0"), limit.ToString("N0")));
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(false, LocalizationService.Format("conn.network_err", ex.Message));
        }
    }

    public static async Task<ConnectionTestResult> TestOpenAiAsync(
        string apiKey,
        string baseUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ConnectionTestResult(false, LocalizationService.Get("conn.openai.missing_key"));

        string cleanBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com/v1"
            : baseUrl.Trim().TrimEnd('/');

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await Http.SendAsync(req, ct);
            sw.Stop();

            if (resp.IsSuccessStatusCode)
                return new ConnectionTestResult(true, LocalizationService.Format("conn.openai.ok", sw.ElapsedMilliseconds));

            int code = (int)resp.StatusCode;
            return code is 401 or 403
                ? new ConnectionTestResult(false, LocalizationService.Format("conn.openai.invalid_key", code))
                : new ConnectionTestResult(false, LocalizationService.Format("conn.openai.http_err", code));
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(false, LocalizationService.Format("conn.network_err", ex.Message));
        }
    }
}
