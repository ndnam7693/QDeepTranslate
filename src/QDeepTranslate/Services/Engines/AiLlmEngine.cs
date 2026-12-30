using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services.Engines;

public sealed class AiLlmEngine : ITranslationEngine
{
    private readonly HttpClient _http;
    private readonly SettingsService _settings;
    private readonly TimeSpan _textPerAttemptTimeout;
    private readonly TimeSpan _textTotalTimeout;
    private string? _cachedWorkingGeminiModel;
    private IReadOnlyList<string>? _cachedDiscoveredModels;
    private DateTimeOffset _cachedModelsAt = DateTimeOffset.MinValue;
    private string? _cachedModelsApiKey;

    public string Name => "AI";
    public string DisplayName => "AI";
    public bool RequiresApiKey => true;

    public AiLlmEngine(
        HttpClient httpClient,
        SettingsService settings,
        TimeSpan? textPerAttemptTimeout = null,
        TimeSpan? textTotalTimeout = null)
    {
        _http = httpClient;
        _settings = settings;
        _textPerAttemptTimeout = textPerAttemptTimeout ?? TimeSpan.FromSeconds(5.0);
        _textTotalTimeout = textTotalTimeout ?? TimeSpan.FromSeconds(12.0);
    }

    public bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(_settings.GetGeminiApiKey()) ||
        !string.IsNullOrWhiteSpace(_settings.GetOpenAIApiKey());

    private string ResolveActiveProvider()
    {
        var preferred = _settings.Current.AiProvider;
        bool hasGemini = !string.IsNullOrWhiteSpace(_settings.GetGeminiApiKey());
        bool hasOpenAi = !string.IsNullOrWhiteSpace(_settings.GetOpenAIApiKey());

        if (string.Equals(preferred, "OpenAI", StringComparison.OrdinalIgnoreCase) && hasOpenAi)
            return "OpenAI";
        if (hasGemini) return "Gemini";
        if (hasOpenAi) return "OpenAI";
        return preferred;
    }

    public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken ct = default) =>
        TranslateAsync(request, null, ct);

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        Action<string>? onStatus,
        CancellationToken ct = default)
    {
        string provider = ResolveActiveProvider();
        string systemPrompt = BuildTextPrompt(request.TargetLanguage, request.GlossaryMatches);

        if (provider == "OpenAI")
            return await CallOpenAiTextAsync(request, systemPrompt, ct);

        return await CallGeminiTextAsync(request, systemPrompt, onStatus, ct);
    }

    public async Task<TranslationResult> TranslateImageAsync(
        byte[] pngBytes,
        string targetLanguage,
        IReadOnlyList<GlossaryEntry> glossaryHint,
        CancellationToken ct = default)
    {
        string provider = ResolveActiveProvider();
        string base64 = Convert.ToBase64String(pngBytes);
        string prompt = BuildVisionPrompt(targetLanguage, glossaryHint);

        var result = provider == "OpenAI"
            ? await CallOpenAiVisionAsync(base64, prompt, targetLanguage, glossaryHint, ct)
            : await CallGeminiVisionAsync(base64, prompt, targetLanguage, glossaryHint, ct);

        if (!result.Success) return result;

        var (extracted, translated) = ParseVisionResponse(result.TranslatedText);
        var matched = glossaryHint
            .Where(g => extracted.Contains(g.Source, StringComparison.OrdinalIgnoreCase))
            .ToList();

        string normalizedReqTarget = string.IsNullOrWhiteSpace(targetLanguage)
            ? "vi"
            : targetLanguage.Trim().ToLowerInvariant();
        string resolvedTarget = normalizedReqTarget == "vi"
            ? LanguageDetector.ResolveTargetLanguage(
                extracted,
                _settings.Current.PrimaryTargetLanguage,
                _settings.Current.SecondaryTargetLanguage)
            : normalizedReqTarget;

        return new TranslationResult
        {
            Success = true,
            ExtractedSourceText = extracted,
            TranslatedText = translated,
            DetectedSourceLanguage = LanguageDetector.Detect(extracted),
            TargetLanguage = resolvedTarget,
            EngineUsed = result.EngineUsed,
            MatchedGlossary = matched
        };
    }

    public async Task<TranslationResult> RewriteAsync(
        string sourceText,
        string styleKey,
        IReadOnlyList<GlossaryEntry> glossaryMatches,
        string? targetLangOverride = null,
        CancellationToken ct = default,
        Action<string>? onStatus = null)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
            return new TranslationResult { Success = true, EngineUsed = "Write" };

        string provider = ResolveActiveProvider();
        string detectedLang = LanguageDetector.Detect(sourceText);
        string effectiveTarget = string.IsNullOrWhiteSpace(targetLangOverride) ||
                                 string.Equals(targetLangOverride, "auto", StringComparison.OrdinalIgnoreCase)
            ? detectedLang
            : targetLangOverride.Trim().ToLowerInvariant();

        string systemPrompt = BuildRewritePrompt(styleKey, sourceText, detectedLang, targetLangOverride, glossaryMatches);

        var request = new TranslationRequest
        {
            Text = sourceText,
            SourceLanguage = detectedLang,
            TargetLanguage = effectiveTarget,
            PreferredEngine = "Write",
            GlossaryMatches = glossaryMatches
        };

        var result = provider == "OpenAI"
            ? await CallOpenAiTextAsync(request, systemPrompt, ct)
            : await CallGeminiTextAsync(request, systemPrompt, onStatus, ct);

        return new TranslationResult
        {
            Success = result.Success,
            TranslatedText = result.TranslatedText,
            DetectedSourceLanguage = detectedLang,
            TargetLanguage = effectiveTarget,
            EngineUsed = "Write",
            ErrorMessage = result.ErrorMessage,
            MatchedGlossary = glossaryMatches
        };
    }

    public async Task<string?> CompleteRawPromptAsync(
        string systemPrompt,
        string userText,
        TimeSpan? totalTimeout = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userText) || !IsConfigured())
            return null;

        var total = totalTimeout ?? TimeSpan.FromSeconds(6.0);
        var perAttempt = TimeSpan.FromSeconds(Math.Min(4.0, total.TotalSeconds));
        string provider = ResolveActiveProvider();

        try
        {
            if (provider == "OpenAI")
            {
                string key = _settings.GetOpenAIApiKey();
                if (string.IsNullOrWhiteSpace(key))
                    return null;

                string baseUrl = string.IsNullOrWhiteSpace(_settings.Current.OpenAIBaseUrl)
                    ? "https://api.openai.com/v1"
                    : _settings.Current.OpenAIBaseUrl.TrimEnd('/');
                string model = string.IsNullOrWhiteSpace(_settings.Current.OpenAIModel)
                    ? "gpt-4o-mini"
                    : _settings.Current.OpenAIModel.Trim();

                var openAiBody = new
                {
                    model,
                    temperature = 0.1,
                    messages = new object[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = userText }
                    }
                };

                var openAiRes = await ExecuteOpenAiAsync(
                    $"{baseUrl}/chat/completions",
                    key,
                    openAiBody,
                    targetLang: "ja",
                    glossary: Array.Empty<GlossaryEntry>(),
                    timeout: total,
                    ct: ct);
                return openAiRes.Success ? openAiRes.TranslatedText : null;
            }

            string geminiKey = _settings.GetGeminiApiKey();
            if (string.IsNullOrWhiteSpace(geminiKey))
                return null;

            var geminiBody = new
            {
                systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
                contents = new[] { new { parts = new[] { new { text = userText } } } },
                generationConfig = new { temperature = 0.1 }
            };

            var geminiRes = await ExecuteGeminiWithAutoFallbackAsync(
                geminiKey,
                geminiBody,
                targetLang: "ja",
                glossary: Array.Empty<GlossaryEntry>(),
                perAttemptTimeout: perAttempt,
                totalTimeout: total,
                onStatus: null,
                ct: ct);
            return geminiRes.Success ? geminiRes.TranslatedText : null;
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

    private async Task<TranslationResult> CallGeminiTextAsync(
        TranslationRequest request,
        string systemPrompt,
        Action<string>? onStatus,
        CancellationToken ct)
    {
        string key = _settings.GetGeminiApiKey();
        if (string.IsNullOrWhiteSpace(key))
            return MissingKeyResult(request.TargetLanguage);

        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { parts = new[] { new { text = request.Text } } } },
            generationConfig = new { temperature = 0.1 }
        };

        return await ExecuteGeminiWithAutoFallbackAsync(
            key,
            body,
            request.TargetLanguage,
            request.GlossaryMatches,
            _textPerAttemptTimeout,
            _textTotalTimeout,
            onStatus,
            ct);
    }

    private async Task<TranslationResult> CallGeminiVisionAsync(
        string pngBase64,
        string prompt,
        string targetLanguage,
        IReadOnlyList<GlossaryEntry> glossaryHint,
        CancellationToken ct)
    {
        string key = _settings.GetGeminiApiKey();
        if (string.IsNullOrWhiteSpace(key))
            return MissingKeyResult(targetLanguage);

        var body = new
        {
            contents = new[]
            {
                new
                {
                    parts = new object[]
                    {
                        new { text = prompt },
                        new { inlineData = new { mimeType = "image/png", data = pngBase64 } }
                    }
                }
            },
            generationConfig = new { temperature = 0.1 }
        };

        return await ExecuteGeminiWithAutoFallbackAsync(
            key,
            body,
            targetLanguage,
            glossaryHint,
            TimeSpan.FromSeconds(15.0),
            TimeSpan.FromSeconds(24.0),
            null,
            ct);
    }

    private async Task<IReadOnlyList<string>> GetCachedRankedCandidatesAsync(
        string apiKey,
        string? excludeModel,
        CancellationToken ct)
    {
        if (_cachedDiscoveredModels != null &&
            string.Equals(_cachedModelsApiKey, apiKey, StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow - _cachedModelsAt < TimeSpan.FromMinutes(10))
        {
            return _cachedDiscoveredModels
                .Where(m => string.IsNullOrEmpty(excludeModel) || !string.Equals(m, excludeModel, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        using var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        listCts.CancelAfter(TimeSpan.FromSeconds(4));
        var discovered = await GeminiModelResolver.GetRankedCandidatesAsync(_http, apiKey, excludeModel: null, ct: listCts.Token);
        if (discovered.Count > 0)
        {
            _cachedDiscoveredModels = discovered;
            _cachedModelsApiKey = apiKey;
            _cachedModelsAt = DateTimeOffset.UtcNow;
        }

        return discovered
            .Where(m => string.IsNullOrEmpty(excludeModel) || !string.Equals(m, excludeModel, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task<TranslationResult> ExecuteGeminiWithAutoFallbackAsync(
        string apiKey,
        object body,
        string targetLang,
        IReadOnlyList<GlossaryEntry> glossary,
        TimeSpan perAttemptTimeout,
        TimeSpan totalTimeout,
        Action<string>? onStatus,
        CancellationToken ct)
    {
        const int maxAttempts = 3;
        try
        {
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(totalTimeout);

            var jsonPayload = JsonSerializer.Serialize(body);
            string configured = _settings.Current.GeminiModel?.Trim() ?? "auto";
            bool isAutoModel = string.IsNullOrWhiteSpace(configured) || string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase);

            var candidates = new List<string>();
            if (!isAutoModel)
            {
                candidates.Add(configured);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(_cachedWorkingGeminiModel))
                    candidates.Add(_cachedWorkingGeminiModel);

                var discovered = await GetCachedRankedCandidatesAsync(apiKey, null, totalCts.Token);
                foreach (var d in discovered.Take(maxAttempts))
                {
                    if (!candidates.Contains(d, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(d);
                }
            }

            TranslationResult? lastFailure = null;
            bool expandedFallback = false;
            bool explicitModelDeprecated = false;
            int attempts = 0;

            for (int i = 0; i < candidates.Count && attempts < maxAttempts; i++)
            {
                if (totalCts.IsCancellationRequested) break;

                attempts++;
                string model = candidates[i];
                TranslationResult? okResult = null;
                int statusCode = 0;
                string rawError = string.Empty;

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                attemptCts.CancelAfter(perAttemptTimeout);

                try
                {
                    (okResult, statusCode, rawError) = await SendGeminiOnceAsync(
                        apiKey, model, jsonPayload, targetLang, glossary, attemptCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    statusCode = 408;
                    rawError = LocalizationService.Format(
                        "err.gemini.attempt_timeout",
                        model,
                        perAttemptTimeout.TotalSeconds.ToString("0.#"));
                }

                if (okResult != null)
                {
                    _cachedWorkingGeminiModel = model;
                    if (!isAutoModel && explicitModelDeprecated &&
                        !string.Equals(_settings.Current.GeminiModel, model, StringComparison.OrdinalIgnoreCase))
                    {
                        _settings.Current.GeminiModel = model;
                        _settings.Save(_settings.Current);
                    }
                    return okResult;
                }

                lastFailure = new TranslationResult
                {
                    Success = false,
                    EngineUsed = "AI (Gemini)",
                    TargetLanguage = targetLang,
                    ErrorMessage = $"Gemini HTTP {statusCode}: {ExtractGeminiError(rawError)}"
                };

                bool isDeprecatedOrMissing = statusCode == 404 ||
                    (statusCode == 400 && (rawError.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                                           rawError.Contains("no longer available", StringComparison.OrdinalIgnoreCase) ||
                                           rawError.Contains("deprecated", StringComparison.OrdinalIgnoreCase)));
                if (i == 0 && !isAutoModel && isDeprecatedOrMissing)
                    explicitModelDeprecated = true;

                bool shouldFallback = isDeprecatedOrMissing || statusCode is 408 or 429 or 500 or 503;

                if (!shouldFallback || attempts >= maxAttempts || totalCts.IsCancellationRequested)
                    break;

                if (i == 0)
                    onStatus?.Invoke(LocalizationService.Format("err.gemini.fallback_status", model));

                if (!expandedFallback)
                {
                    expandedFallback = true;
                    var discovered = await GetCachedRankedCandidatesAsync(apiKey, model, totalCts.Token);
                    foreach (var alt in discovered.Take(maxAttempts))
                    {
                        if (!candidates.Contains(alt, StringComparer.OrdinalIgnoreCase))
                            candidates.Add(alt);
                    }
                }
            }

            return lastFailure ?? new TranslationResult
            {
                Success = false,
                EngineUsed = "AI (Gemini)",
                TargetLanguage = targetLang,
                ErrorMessage = LocalizationService.Get("err.gemini.no_model")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new TranslationResult
            {
                Success = false,
                EngineUsed = "AI (Gemini)",
                TargetLanguage = targetLang,
                ErrorMessage = LocalizationService.Format("err.gemini.total_timeout", totalTimeout.TotalSeconds.ToString("0"))
            };
        }
        catch (Exception ex)
        {
            return new TranslationResult
            {
                Success = false,
                EngineUsed = "AI (Gemini)",
                TargetLanguage = targetLang,
                ErrorMessage = LocalizationService.Format("err.gemini.api", ex.Message)
            };
        }
    }

    private async Task<(TranslationResult? Result, int StatusCode, string RawError)> SendGeminiOnceAsync(
        string apiKey,
        string model,
        string jsonPayload,
        string targetLang,
        IReadOnlyList<GlossaryEntry> glossary,
        CancellationToken ct)
    {
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            return (null, (int)resp.StatusCode, json);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("candidates", out var candArr) ||
            candArr.ValueKind != JsonValueKind.Array ||
            candArr.GetArrayLength() == 0)
        {
            return (null, 422, LocalizationService.Get("err.gemini.safety_or_empty"));
        }

        var firstCand = candArr[0];
        if (!firstCand.TryGetProperty("content", out var contentEl) ||
            !contentEl.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return (null, 422, LocalizationService.Get("err.gemini.empty_response"));
        }

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)
                continue;
            if (part.TryGetProperty("text", out var txtProp) && txtProp.ValueKind == JsonValueKind.String)
                sb.Append(txtProp.GetString());
        }

        string text = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(text))
            return (null, 422, LocalizationService.Get("err.gemini.empty_content"));

        var ok = new TranslationResult
        {
            Success = true,
            TranslatedText = text,
            TargetLanguage = targetLang,
            EngineUsed = "AI (Gemini)",
            MatchedGlossary = glossary
        };
        return (ok, 200, string.Empty);
    }

    private static string ExtractGeminiError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                return Truncate(msg.GetString() ?? json, 160);
            }
        }
        catch { }
        return Truncate(json, 160);
    }

    private async Task<TranslationResult> CallOpenAiTextAsync(TranslationRequest request, string systemPrompt, CancellationToken ct)
    {
        string key = _settings.GetOpenAIApiKey();
        if (string.IsNullOrWhiteSpace(key))
            return MissingKeyResult(request.TargetLanguage);

        string baseUrl = string.IsNullOrWhiteSpace(_settings.Current.OpenAIBaseUrl)
            ? "https://api.openai.com/v1"
            : _settings.Current.OpenAIBaseUrl.TrimEnd('/');
        string model = string.IsNullOrWhiteSpace(_settings.Current.OpenAIModel) ? "gpt-4o-mini" : _settings.Current.OpenAIModel.Trim();

        var body = new
        {
            model,
            temperature = 0.1,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = request.Text }
            }
        };

        return await ExecuteOpenAiAsync($"{baseUrl}/chat/completions", key, body, request.TargetLanguage, request.GlossaryMatches, TimeSpan.FromSeconds(15), ct);
    }

    private async Task<TranslationResult> CallOpenAiVisionAsync(
        string pngBase64,
        string prompt,
        string targetLanguage,
        IReadOnlyList<GlossaryEntry> glossaryHint,
        CancellationToken ct)
    {
        string key = _settings.GetOpenAIApiKey();
        if (string.IsNullOrWhiteSpace(key))
            return MissingKeyResult(targetLanguage);

        string baseUrl = string.IsNullOrWhiteSpace(_settings.Current.OpenAIBaseUrl)
            ? "https://api.openai.com/v1"
            : _settings.Current.OpenAIBaseUrl.TrimEnd('/');
        string model = string.IsNullOrWhiteSpace(_settings.Current.OpenAIModel) ? "gpt-4o-mini" : _settings.Current.OpenAIModel.Trim();

        var body = new
        {
            model,
            temperature = 0.1,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = $"data:image/png;base64,{pngBase64}" } }
                    }
                }
            }
        };

        return await ExecuteOpenAiAsync($"{baseUrl}/chat/completions", key, body, targetLanguage, glossaryHint, TimeSpan.FromSeconds(25), ct);
    }

    private async Task<TranslationResult> ExecuteOpenAiAsync(
        string endpoint,
        string apiKey,
        object body,
        string targetLang,
        IReadOnlyList<GlossaryEntry> glossary,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, cts.Token);
            var json = await resp.Content.ReadAsStringAsync(cts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                return new TranslationResult
                {
                    Success = false,
                    EngineUsed = "AI (OpenAI)",
                    TargetLanguage = targetLang,
                    ErrorMessage = $"OpenAI HTTP {(int)resp.StatusCode}: {Truncate(json, 140)}"
                };
            }

            using var doc = JsonDocument.Parse(json);
            var text = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? "";

            return new TranslationResult
            {
                Success = true,
                TranslatedText = text.Trim(),
                TargetLanguage = targetLang,
                EngineUsed = "AI (OpenAI)",
                MatchedGlossary = glossary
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
                EngineUsed = "AI (OpenAI)",
                TargetLanguage = targetLang,
                ErrorMessage = LocalizationService.Format("err.openai.api", ex.Message)
            };
        }
    }

    private static string BuildTextPrompt(string targetLang, IReadOnlyList<GlossaryEntry> glossary)
    {
        string langLabel = targetLang.ToLowerInvariant() switch
        {
            "vi" => "Vietnamese",
            "en" => "English",
            "ja" => "Japanese",
            "zh" => "Simplified Chinese",
            _ => targetLang
        };

        var sb = new StringBuilder();
        sb.Append($"You are an expert technical translator (MEP, construction, engineering, business). Translate the user's text accurately and naturally into {langLabel}. ");
        sb.Append($"If the input mixes multiple languages (for example Vietnamese, English, and Japanese), translate and unify the ENTIRE text cleanly into {langLabel} while preserving equipment tags, codes, numbers, and units. ");
        sb.Append("Output ONLY the translated text, preserving line breaks, units, numbers, and formatting. Do not add explanations or quotes.");

        if (glossary.Count > 0)
        {
            sb.Append("\nMandatory terminology glossary (use these exact translations when the terms appear):");
            foreach (var g in glossary.Take(25))
            {
                sb.Append($"\n- {g.Source} => {g.Target}");
                if (!string.IsNullOrWhiteSpace(g.Note)) sb.Append($" ({g.Note})");
            }
        }
        return sb.ToString();
    }

    private static string BuildRewritePrompt(
        string styleKey,
        string sourceText,
        string detectedLang,
        string? targetLangOverride,
        IReadOnlyList<GlossaryEntry> glossary)
    {
        var style = RewriteStyle.Get(styleKey);
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(targetLangOverride) &&
            !string.Equals(targetLangOverride, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string explicitLang = targetLangOverride.ToLowerInvariant() switch
            {
                "vi" => "Vietnamese",
                "en" => "English",
                "ja" => "Japanese",
                _ => targetLangOverride
            };
            sb.Append($"You are an expert editor and technical writer (like DeepL Write). Rewrite and polish the user's draft into clean, natural {explicitLang}. ");
        }
        else if (LanguageDetector.DetectDetailed(sourceText).IsMixed)
        {
            sb.Append("You are an expert editor and technical writer (like DeepL Write). The user's draft mixes English and Vietnamese. ");
            sb.Append("Unify the ENTIRE text cleanly into ONE single natural language matching the dominant grammar language: ");
            sb.Append("if the sentence grammar is predominantly Vietnamese with embedded English technical terms (even if the first word is a technical loanword like 'Test', 'Check', 'Update', or 'Note'), rewrite and polish in Vietnamese while preserving standard technical terms/acronyms; ");
            sb.Append("only rewrite into English when the sentence actually uses English clause grammar (such as 'I'd like to...', 'Please check...', 'We will...'). ");
        }
        else
        {
            string langHint = detectedLang switch
            {
                "vi" => "Vietnamese",
                "en" => "English",
                "ja" => "Japanese",
                "zh" => "Chinese",
                _ => "the exact same language as the input"
            };
            sb.Append($"You are an expert editor and technical writer (like DeepL Write). Polish and rewrite the user's text in {langHint}. Do NOT translate it into English or any other language. ");
            if (detectedLang == "vi")
                sb.Append("Preserve standard English technical terms and acronyms (such as unit test, timeout, fallback, HTTP 503, AHU, Chiller) where natural in Vietnamese technical writing. ");
        }

        sb.Append($"Style goal ({style.Label}): {style.Instruction} ");
        sb.Append("Strict rules: preserve 100% of numbers, units (kW, kVA, Pa, m³/h, L/s, DN, mm, °C, %), dates, standard codes (TCVN, QCVN, ASHRAE, NFPA), person names, equipment tags, and line breaks verbatim. ");
        sb.Append("Output ONLY the rewritten text, with zero preamble, zero explanation, and no surrounding quotes or markdown fences.");

        if (glossary.Count > 0)
        {
            sb.Append("\nPreserve or align with these glossary terms where appropriate:");
            foreach (var g in glossary.Take(25))
            {
                sb.Append($"\n- {g.Source} => {g.Target}");
                if (!string.IsNullOrWhiteSpace(g.Note)) sb.Append($" ({g.Note})");
            }
        }
        return sb.ToString();
    }

    private static string BuildVisionPrompt(string targetLang, IReadOnlyList<GlossaryEntry> glossaryHint)
    {
        string normalizedTarget = string.IsNullOrWhiteSpace(targetLang) ? "vi" : targetLang.Trim().ToLowerInvariant();
        var sb = new StringBuilder();
        sb.Append("Read ALL text visible in this image accurately (supporting Vietnamese diacritics, English, Japanese, Chinese, mixed-language UI/documents, and rotated CAD labels). ");
        sb.Append("Then translate the extracted text:\n");

        if (normalizedTarget == "en")
        {
            sb.Append("- Translate the extracted text cleanly and accurately into English (preserving technical units, numbers, and equipment tags).\n");
        }
        else if (normalizedTarget == "ja")
        {
            sb.Append("- Translate the extracted text cleanly and accurately into Japanese (preserving technical units, numbers, and equipment tags).\n");
        }
        else if (normalizedTarget == "zh")
        {
            sb.Append("- Translate the extracted text cleanly and accurately into Simplified Chinese (preserving technical units, numbers, and equipment tags).\n");
        }
        else
        {
            sb.Append("- If the extracted text is purely Vietnamese -> translate cleanly into English.\n");
            sb.Append("- If the extracted text is English, Japanese, Chinese, or MIXED Vietnamese + English/Japanese -> translate/unify the entire text cleanly into natural Vietnamese.\n");
        }

        sb.Append("Output strictly in this exact format without markdown fences:\n<<<OCR>>>\n<exact extracted text>\n<<<TRANSLATION>>>\n<clean translation>");

        if (glossaryHint.Count > 0)
        {
            sb.Append("\nGlossary reference:");
            foreach (var g in glossaryHint.Take(20))
                sb.Append($"\n- {g.Source} => {g.Target}");
        }
        return sb.ToString();
    }

    public static (string ExtractedOcr, string Translation) ParseVisionResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ("[AI Vision OCR]", string.Empty);

        const string ocrTag = "<<<OCR>>>";
        const string transTag = "<<<TRANSLATION>>>";
        int ocrIdx = raw.IndexOf(ocrTag, StringComparison.OrdinalIgnoreCase);
        int transIdx = raw.IndexOf(transTag, StringComparison.OrdinalIgnoreCase);

        if (ocrIdx >= 0 && transIdx > ocrIdx)
        {
            string ocrPart = raw[(ocrIdx + ocrTag.Length)..transIdx].Trim();
            string transPart = raw[(transIdx + transTag.Length)..].Trim();
            return (string.IsNullOrWhiteSpace(ocrPart) ? "[AI Vision OCR]" : ocrPart, transPart);
        }

        return ("[AI Vision OCR]", raw.Trim());
    }

    private static TranslationResult MissingKeyResult(string targetLang) => new()
    {
        Success = false,
        EngineUsed = "AI",
        TargetLanguage = targetLang,
        RequiresApiKeySetup = true,
        ErrorMessage = LocalizationService.Get("err.ai.missing_key")
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
