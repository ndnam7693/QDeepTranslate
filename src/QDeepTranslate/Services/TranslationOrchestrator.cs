using System.Net;
using System.Net.Http;
using QDeepTranslate.Models;
using QDeepTranslate.Services.Engines;

namespace QDeepTranslate.Services;

public sealed class TranslationOrchestrator
{
    private readonly SettingsService _settings;
    private readonly GlossaryService _glossary;
    private readonly Dictionary<string, ITranslationEngine> _engines;
    private readonly AiLlmEngine _aiEngine;
    private readonly JapaneseStudyService _japaneseStudy;

    private readonly Dictionary<string, TranslationResult> _cache = new();
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly object _cacheLock = new();
    private const int MaxCacheEntries = 50;

    public TranslationOrchestrator(SettingsService settings, GlossaryService glossary, HttpClient? httpClient = null)
    {
        _settings = settings;
        _glossary = glossary;
        var http = httpClient ?? CreateHttpClient();

        var google = new GoogleFreeEngine(http);
        var bing = new BingFreeEngine(http);
        _aiEngine = new AiLlmEngine(http, settings);
        _japaneseStudy = new JapaneseStudyService(http, settings, _aiEngine, bing);

        _engines = new Dictionary<string, ITranslationEngine>(StringComparer.OrdinalIgnoreCase)
        {
            ["Google"] = google,
            ["Bing"] = bing,
            ["AI"] = _aiEngine,
            ["Gemini"] = _aiEngine,
            ["OpenAI"] = _aiEngine
        };
    }

    public AiLlmEngine AiEngine => _aiEngine;

    public Task<JapaneseStudyResult> AnalyzeJapaneseStudyAsync(string japaneseText, CancellationToken ct = default) =>
        _japaneseStudy.AnalyzeAsync(japaneseText, ct);

    public Task<JapaneseStudyResult> AnalyzeJapaneseStudyAsync(
        string japaneseText,
        bool includeRomaji,
        bool includeKeywords,
        CancellationToken ct = default) =>
        _japaneseStudy.AnalyzeAsync(japaneseText, includeRomaji, includeKeywords, ct);

    public ITranslationEngine GetEngine(string name) =>
        _engines.TryGetValue(name, out var eng) ? eng : _engines["Google"];

    public async Task<TranslationResult> TranslateAsync(
        string sourceText,
        string? explicitEngine = null,
        string? explicitTargetLang = null,
        string sourceLang = "auto",
        CancellationToken ct = default,
        Action<string>? onStatus = null)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            return new TranslationResult
            {
                Success = true,
                TranslatedText = string.Empty,
                EngineUsed = explicitEngine ?? _settings.Current.ActiveEngine
            };
        }

        string engineName = string.IsNullOrWhiteSpace(explicitEngine)
            ? _settings.Current.ActiveEngine
            : explicitEngine;

        string targetLang = string.IsNullOrWhiteSpace(explicitTargetLang)
            ? LanguageDetector.ResolveTargetLanguage(
                sourceText,
                _settings.Current.PrimaryTargetLanguage,
                _settings.Current.SecondaryTargetLanguage)
            : explicitTargetLang;

        var glossaryMatches = _glossary.FindMatches(sourceText);
        string cacheKey = $"{engineName}|{GetModelCacheSuffix(engineName)}|{sourceLang}|{targetLang}|v{_glossary.Version}|{sourceText}";

        if (TryGetCached(cacheKey, out var cached))
            return cached;

        var request = new TranslationRequest
        {
            Text = sourceText,
            SourceLanguage = sourceLang,
            TargetLanguage = targetLang,
            PreferredEngine = engineName,
            GlossaryMatches = glossaryMatches
        };

        var engine = GetEngine(engineName);
        var result = engine is AiLlmEngine ai
            ? await ai.TranslateAsync(request, onStatus, ct)
            : await engine.TranslateAsync(request, ct);

        // Automatic multi-tier fallback: Google <-> Bing, then configured AI engine
        if (!result.Success &&
            (string.Equals(engineName, "Google", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(engineName, "Bing", StringComparison.OrdinalIgnoreCase)))
        {
            string secondaryName = string.Equals(engineName, "Google", StringComparison.OrdinalIgnoreCase) ? "Bing" : "Google";
            var fallback = await _engines[secondaryName].TranslateAsync(request, ct);
            if (fallback.Success)
            {
                result = WithFallbackLabel(fallback, $"{secondaryName} (Fallback)", glossaryMatches);
            }
            else if (_aiEngine.IsConfigured() && !ct.IsCancellationRequested)
            {
                var aiFallback = await _aiEngine.TranslateAsync(request, onStatus, ct);
                if (aiFallback.Success)
                    result = WithFallbackLabel(aiFallback, "AI (Fallback)", glossaryMatches);
            }
        }

        if (result.Success)
        {
            AddToCache(cacheKey, result);
        }

        return result;
    }

    public async Task<TranslationResult> RewriteAsync(
        string sourceText,
        string? styleKey = null,
        string? targetLangOverride = null,
        CancellationToken ct = default,
        Action<string>? onStatus = null)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
            return new TranslationResult { Success = true, EngineUsed = "Write" };

        string style = string.IsNullOrWhiteSpace(styleKey)
            ? _settings.Current.DefaultRewriteStyle
            : styleKey;

        string langKey = string.IsNullOrWhiteSpace(targetLangOverride) ? "auto" : targetLangOverride.Trim().ToLowerInvariant();
        var glossaryMatches = _glossary.FindMatches(sourceText);
        string cacheKey = $"write|{GetModelCacheSuffix("AI")}|{style}|{langKey}|v{_glossary.Version}|{sourceText}";

        if (TryGetCached(cacheKey, out var cached))
            return cached;

        var result = await _aiEngine.RewriteAsync(sourceText, style, glossaryMatches, targetLangOverride, ct, onStatus);
        if (result.Success)
            AddToCache(cacheKey, result);

        return result;
    }

    private string GetModelCacheSuffix(string engineName)
    {
        if (!string.Equals(engineName, "AI", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(engineName, "Gemini", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(engineName, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return "-";
        }

        string provider = string.Equals(engineName, "Gemini", StringComparison.OrdinalIgnoreCase) ? "Gemini"
            : string.Equals(engineName, "OpenAI", StringComparison.OrdinalIgnoreCase) ? "OpenAI"
            : _settings.Current.AiProvider;

        string model = string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase)
            ? _settings.Current.OpenAIModel
            : _settings.Current.GeminiModel;

        return $"{provider}:{model}";
    }

    private bool TryGetCached(string cacheKey, out TranslationResult result)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out result!))
            {
                _cacheOrder.Remove(cacheKey);
                _cacheOrder.AddLast(cacheKey);
                return true;
            }
        }
        return false;
    }

    private void AddToCache(string cacheKey, TranslationResult result)
    {
        lock (_cacheLock)
        {
            if (_cache.ContainsKey(cacheKey))
            {
                _cache[cacheKey] = result;
                _cacheOrder.Remove(cacheKey);
                _cacheOrder.AddLast(cacheKey);
                return;
            }

            _cache[cacheKey] = result;
            _cacheOrder.AddLast(cacheKey);
            while (_cacheOrder.Count > MaxCacheEntries && _cacheOrder.First != null)
            {
                _cache.Remove(_cacheOrder.First.Value);
                _cacheOrder.RemoveFirst();
            }
        }
    }

    public async Task<TranslationResult> TranslateImageWithAiAsync(
        byte[] pngBytes,
        string? explicitTargetLang = null,
        CancellationToken ct = default)
    {
        string targetLang = string.IsNullOrWhiteSpace(explicitTargetLang)
            ? _settings.Current.PrimaryTargetLanguage
            : explicitTargetLang;

        var hintGlossary = _glossary.GetAllEntries().Take(20).ToList();
        return await _aiEngine.TranslateImageAsync(pngBytes, targetLang, hintGlossary, ct);
    }

    private static TranslationResult WithFallbackLabel(
        TranslationResult source,
        string engineLabel,
        IReadOnlyList<GlossaryEntry> glossaryMatches) => new()
    {
        Success = true,
        TranslatedText = source.TranslatedText,
        DetectedSourceLanguage = source.DetectedSourceLanguage,
        TargetLanguage = source.TargetLanguage,
        EngineUsed = engineLabel,
        UsedFallback = true,
        MatchedGlossary = glossaryMatches
    };

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }
}
