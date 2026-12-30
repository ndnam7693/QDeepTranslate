using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QDeepTranslate.Models;
using QDeepTranslate.Services.Engines;

namespace QDeepTranslate.Services;

public sealed class JapaneseStudyService
{
    private const int MaxCacheEntries = 60;
    private const int MaxKeywords = 6;

    private static readonly Regex JapaneseCharRegex = new(@"[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF\u3400-\u4DBF]", RegexOptions.Compiled);
    private static readonly Regex CandidateTokenRegex = new(@"[\u4E00-\u9FFF\u3400-\u4DBF]+|[\u30A0-\u30FF\u30FC]{2,}", RegexOptions.Compiled);
    private static readonly Regex CodeFenceRegex = new(@"^```(?:json)?\s*|\s*```$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SpaceBeforePunctRegex = new(@"\s+([,.;:!?)\]])", RegexOptions.Compiled);
    private static readonly Regex SpaceAfterOpenParenRegex = new(@"([(\[])\s+", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "こと", "もの", "ため", "よう", "これ", "それ", "あれ", "ここ", "そこ",
        "です", "ます", "ない", "ある", "いる", "する", "なる", "など", "また", "および"
    };

    private static readonly string[] GoogleRomajiEndpoints =
    {
        "https://translate.googleapis.com/translate_a/single?client=gtx&sl=ja&tl={0}&dt=t&dt=rm",
        "https://translate.google.com/translate_a/single?client=at&sl=ja&tl={0}&dt=t&dt=rm"
    };

    private static readonly Dictionary<string, string> KanaDigraphs = new(StringComparer.Ordinal)
    {
        ["きゃ"] = "kya", ["きゅ"] = "kyu", ["きょ"] = "kyo",
        ["ぎゃ"] = "gya", ["ぎゅ"] = "gyu", ["ぎょ"] = "gyo",
        ["しゃ"] = "sha", ["しゅ"] = "shu", ["しょ"] = "sho",
        ["じゃ"] = "ja",  ["じゅ"] = "ju",  ["じょ"] = "jo",
        ["ちゃ"] = "cha", ["ちゅ"] = "chu", ["ちょ"] = "cho",
        ["ぢゃ"] = "ja",  ["ぢゅ"] = "ju",  ["ぢょ"] = "jo",
        ["にゃ"] = "nya", ["にゅ"] = "nyu", ["にょ"] = "nyo",
        ["ひゃ"] = "hya", ["ひゅ"] = "hyu", ["ひょ"] = "hyo",
        ["びゃ"] = "bya", ["びゅ"] = "byu", ["びょ"] = "byo",
        ["ぴゃ"] = "pya", ["ぴゅ"] = "pyu", ["ぴょ"] = "pyo",
        ["みゃ"] = "mya", ["みゅ"] = "myu", ["みょ"] = "myo",
        ["りゃ"] = "rya", ["りゅ"] = "ryu", ["りょ"] = "ryo",
        ["しぇ"] = "she", ["じぇ"] = "je",  ["ちぇ"] = "che",
        ["てぃ"] = "ti",  ["でぃ"] = "di",  ["とぅ"] = "tu",  ["どぅ"] = "du",
        ["ふぁ"] = "fa",  ["ふぃ"] = "fi",  ["ふぇ"] = "fe",  ["ふぉ"] = "fo",
        ["うぃ"] = "wi",  ["うぇ"] = "we",  ["うぉ"] = "wo",
        ["ゔぁ"] = "va",  ["ゔぃ"] = "vi",  ["ゔぇ"] = "ve",  ["ゔぉ"] = "vo",
        ["てゅ"] = "tyu", ["でゅ"] = "dyu", ["つぁ"] = "tsa", ["つぃ"] = "tsi",
        ["つぇ"] = "tse", ["つぉ"] = "tso"
    };

    private static readonly Dictionary<char, string> KanaMonographs = new()
    {
        ['あ'] = "a",  ['い'] = "i",   ['う'] = "u",   ['え'] = "e",  ['お'] = "o",
        ['か'] = "ka", ['き'] = "ki",  ['く'] = "ku",  ['け'] = "ke", ['こ'] = "ko",
        ['が'] = "ga", ['ぎ'] = "gi",  ['ぐ'] = "gu",  ['げ'] = "ge", ['ご'] = "go",
        ['さ'] = "sa", ['し'] = "shi", ['す'] = "su",  ['せ'] = "se", ['そ'] = "so",
        ['ざ'] = "za", ['じ'] = "ji",  ['ず'] = "zu",  ['ぜ'] = "ze", ['ぞ'] = "zo",
        ['た'] = "ta", ['ち'] = "chi", ['つ'] = "tsu", ['て'] = "te", ['と'] = "to",
        ['だ'] = "da", ['ぢ'] = "ji",  ['づ'] = "zu",  ['で'] = "de", ['ど'] = "do",
        ['な'] = "na", ['に'] = "ni",  ['ぬ'] = "nu",  ['ね'] = "ne", ['の'] = "no",
        ['は'] = "ha", ['ひ'] = "hi",  ['ふ'] = "fu",  ['へ'] = "he", ['ほ'] = "ho",
        ['ば'] = "ba", ['び'] = "bi",  ['ぶ'] = "bu",  ['べ'] = "be", ['ぼ'] = "bo",
        ['ぱ'] = "pa", ['ぴ'] = "pi",  ['ぷ'] = "pu",  ['ぺ'] = "pe", ['ぽ'] = "po",
        ['ま'] = "ma", ['み'] = "mi",  ['む'] = "mu",  ['め'] = "me", ['も'] = "mo",
        ['や'] = "ya", ['ゆ'] = "yu",  ['よ'] = "yo",
        ['ら'] = "ra", ['り'] = "ri",  ['る'] = "ru",  ['れ'] = "re", ['ろ'] = "ro",
        ['わ'] = "wa", ['ゐ'] = "wi",  ['ゑ'] = "we",  ['を'] = "o",  ['ん'] = "n",
        ['ぁ'] = "a",  ['ぃ'] = "i",   ['ぅ'] = "u",   ['ぇ'] = "e",  ['ぉ'] = "o",
        ['ゃ'] = "ya", ['ゅ'] = "yu",  ['ょ'] = "yo",  ['ゎ'] = "wa",
        ['ゔ'] = "vu", ['・'] = " "
    };

    private readonly HttpClient _http;
    private readonly SettingsService _settings;
    private readonly AiLlmEngine _aiEngine;
    private readonly BingFreeEngine _bingEngine;

    private readonly Dictionary<string, JapaneseStudyResult> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly object _cacheLock = new();

    public JapaneseStudyService(
        HttpClient httpClient,
        SettingsService settings,
        AiLlmEngine aiEngine,
        BingFreeEngine bingEngine)
    {
        _http = httpClient;
        _settings = settings;
        _aiEngine = aiEngine;
        _bingEngine = bingEngine;
    }

    public static string ResolveMeaningLanguage(string? uiLang, string? primaryTargetLang) => "vi";

    public Task<JapaneseStudyResult> AnalyzeAsync(string japaneseText, CancellationToken ct = default) =>
        AnalyzeAsync(japaneseText, includeRomaji: true, includeKeywords: true, ct);

    public async Task<JapaneseStudyResult> AnalyzeAsync(
        string japaneseText,
        bool includeRomaji,
        bool includeKeywords,
        CancellationToken ct = default)
    {
        string cleanText = (japaneseText ?? string.Empty).Trim();
        if ((!includeRomaji && !includeKeywords) ||
            string.IsNullOrWhiteSpace(cleanText) ||
            !JapaneseCharRegex.IsMatch(cleanText))
        {
            return new JapaneseStudyResult { Success = false };
        }

        string meaningLang = ResolveMeaningLanguage(
            _settings.Current.UiLanguage,
            _settings.Current.PrimaryTargetLanguage);
        bool aiConfigured = _aiEngine.IsConfigured();
        string providerPrefix = aiConfigured ? "AI" : "Free";
        string exactKey = $"{providerPrefix}|{meaningLang}|r{(includeRomaji ? 1 : 0)}k{(includeKeywords ? 1 : 0)}|{cleanText}";

        if (TryGetCached(exactKey, out var cachedExact))
            return cachedExact;

        // Reuse full r1k1 cache entry with zero extra HTTP calls when only one layer is requested
        if (!includeRomaji || !includeKeywords)
        {
            string fullKey = $"{providerPrefix}|{meaningLang}|r1k1|{cleanText}";
            if (TryGetCached(fullKey, out var cachedFull))
                return ProjectResult(cachedFull, includeRomaji, includeKeywords);
        }

        // Path A: Hybrid AI extraction (highest quality, context-aware meanings)
        if (aiConfigured)
        {
            if (includeRomaji && !includeKeywords)
            {
                string? rawRomaji = await _aiEngine.CompleteRawPromptAsync(BuildAiRomajiOnlyPrompt(), cleanText, TimeSpan.FromSeconds(5), ct);
                if (!string.IsNullOrWhiteSpace(rawRomaji))
                {
                    string cleanRomaji = NormalizeStandardHepburnRomaji(CodeFenceRegex.Replace(rawRomaji.Trim(), string.Empty));
                    if (!string.IsNullOrWhiteSpace(cleanRomaji))
                    {
                        var aiRomajiOnly = new JapaneseStudyResult
                        {
                            Success = true,
                            SentenceRomaji = cleanRomaji,
                            Keywords = Array.Empty<JapaneseKeywordItem>(),
                            SourceUsed = "AI"
                        };
                        AddToCache(exactKey, aiRomajiOnly);
                        return aiRomajiOnly;
                    }
                }
            }
            else
            {
                string sysPrompt = BuildAiStudyPrompt(meaningLang);
                string? rawAi = await _aiEngine.CompleteRawPromptAsync(sysPrompt, cleanText, TimeSpan.FromSeconds(6), ct);
                if (!string.IsNullOrWhiteSpace(rawAi))
                {
                    var aiParsed = ParseAiStudyJson(rawAi);
                    if (aiParsed != null &&
                        (!string.IsNullOrWhiteSpace(aiParsed.SentenceRomaji) || aiParsed.Keywords.Count > 0))
                    {
                        string fullKey = $"{providerPrefix}|{meaningLang}|r1k1|{cleanText}";
                        AddToCache(fullKey, aiParsed);
                        var projected = ProjectResult(aiParsed, includeRomaji, includeKeywords);
                        if (exactKey != fullKey)
                            AddToCache(exactKey, projected);
                        return projected;
                    }
                }
            }
        }

        // Path B: Free fallback (Google dt=t&dt=rm -> Bing ttransliteratev3/ttranslatev3 -> local Kana->Romaji)
        var freeResult = await AnalyzeFreeAsync(cleanText, meaningLang, includeRomaji, includeKeywords, ct);
        if (freeResult.Success)
        {
            AddToCache(exactKey, freeResult);
            if (includeRomaji && includeKeywords)
                return freeResult;
            return ProjectResult(freeResult, includeRomaji, includeKeywords);
        }
        return freeResult;
    }

    private static JapaneseStudyResult ProjectResult(
        JapaneseStudyResult source,
        bool includeRomaji,
        bool includeKeywords)
    {
        string romaji = includeRomaji ? source.SentenceRomaji : string.Empty;
        IReadOnlyList<JapaneseKeywordItem> keywords = includeKeywords ? source.Keywords : Array.Empty<JapaneseKeywordItem>();
        bool success = source.Success && (!string.IsNullOrWhiteSpace(romaji) || keywords.Count > 0);
        return new JapaneseStudyResult
        {
            Success = success,
            SentenceRomaji = romaji,
            Keywords = keywords,
            SourceUsed = source.SourceUsed
        };
    }

    private async Task<JapaneseStudyResult> AnalyzeFreeAsync(
        string japaneseText,
        string meaningLang,
        bool includeRomaji,
        bool includeKeywords,
        CancellationToken ct)
    {
        var tokens = includeKeywords ? ExtractFreeCandidateTokens(japaneseText, MaxKeywords) : Array.Empty<string>();
        string payload = tokens.Count > 0
            ? japaneseText + "\n" + string.Join("\n", tokens)
            : japaneseText;

        string? translatedBatch = null;
        string? romajiBatch = null;

        // 1. Google dt=t&dt=rm (returns both sentence/token translations and romaji in one round-trip)
        foreach (var template in GoogleRomajiEndpoints)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(4));

                string baseUrl = string.Format(template, Uri.EscapeDataString(meaningLang));
                using var resp = payload.Length > 900
                    ? await _http.PostAsync(baseUrl, new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("q", payload) }), attemptCts.Token)
                    : await _http.GetAsync($"{baseUrl}&q={Uri.EscapeDataString(payload)}", attemptCts.Token);

                if (!resp.IsSuccessStatusCode)
                    continue;

                string json = await resp.Content.ReadAsStringAsync(attemptCts.Token);
                var (tx, rm) = ParseGoogleBatchRomajiResponse(json);
                if (!string.IsNullOrWhiteSpace(rm))
                {
                    romajiBatch = rm;
                    translatedBatch = tx;
                    break;
                }
                if (string.IsNullOrWhiteSpace(translatedBatch) && !string.IsNullOrWhiteSpace(tx))
                    translatedBatch = tx;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try next endpoint
            }
        }

        // 2. Bing fallback for Romaji if Google failed or omitted source transliteration
        if (string.IsNullOrWhiteSpace(romajiBatch))
            romajiBatch = await _bingEngine.TransliterateJapaneseToRomajiAsync(payload, ct);

        // 3. Fill missing Vietnamese keyword meanings cleanly (Bing batch -> per-token fallback)
        string[] meaningLines = new string[tokens.Count];
        if (tokens.Count > 0)
        {
            var googleLines = SplitNonEmptyLines(translatedBatch);
            if (googleLines.Length >= tokens.Count + 1)
            {
                for (int i = 0; i < tokens.Count; i++)
                    meaningLines[i] = CleanMeaning(googleLines[i + 1]);
            }

            bool hasMissingMeaning = Enumerable.Range(0, tokens.Count)
                .Any(i => !IsValidKeywordMeaning(tokens[i], meaningLines[i]));

            if (hasMissingMeaning && !ct.IsCancellationRequested)
            {
                var bingTx = await _bingEngine.TranslateAsync(new TranslationRequest
                {
                    Text = string.Join("\n", tokens),
                    SourceLanguage = "ja",
                    TargetLanguage = "vi",
                    PreferredEngine = "Bing"
                }, ct);
                var bingLines = bingTx.Success ? SplitNonEmptyLines(bingTx.TranslatedText) : Array.Empty<string>();
                if (bingLines.Length >= tokens.Count)
                {
                    for (int i = 0; i < tokens.Count; i++)
                    {
                        if (!IsValidKeywordMeaning(tokens[i], meaningLines[i]))
                            meaningLines[i] = CleanMeaning(bingLines[i]);
                    }
                }
            }

            for (int i = 0; i < tokens.Count && !ct.IsCancellationRequested; i++)
            {
                if (IsValidKeywordMeaning(tokens[i], meaningLines[i]))
                    continue;

                var singleTx = await _bingEngine.TranslateAsync(new TranslationRequest
                {
                    Text = tokens[i],
                    SourceLanguage = "ja",
                    TargetLanguage = "vi",
                    PreferredEngine = "Bing"
                }, ct);
                if (singleTx.Success)
                    meaningLines[i] = CleanMeaning(singleTx.TranslatedText);
            }
        }

        var romajiLines = SplitNonEmptyLines(romajiBatch);
        string sentenceRomaji = string.Empty;
        if (includeRomaji)
        {
            sentenceRomaji = romajiLines.Length > 0 ? romajiLines[0].Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(sentenceRomaji) && IsKanaOnly(japaneseText))
                sentenceRomaji = ConvertKanaToRomaji(japaneseText);
            sentenceRomaji = NormalizeStandardHepburnRomaji(sentenceRomaji);
        }

        var keywords = new List<JapaneseKeywordItem>();
        if (includeKeywords)
        {
            var tokenRomajis = new string[tokens.Count];
            var missingRomajiIndices = new List<int>();

            for (int i = 0; i < tokens.Count; i++)
            {
                string r = romajiLines.Length > i + 1 ? romajiLines[i + 1].Trim() : string.Empty;
                if (string.IsNullOrWhiteSpace(r) && IsKanaOnly(tokens[i]))
                    r = ConvertKanaToRomaji(tokens[i]);
                tokenRomajis[i] = NormalizeStandardHepburnRomaji(r);
                if (string.IsNullOrWhiteSpace(tokenRomajis[i]))
                    missingRomajiIndices.Add(i);
            }

            if (missingRomajiIndices.Count > 0 && !ct.IsCancellationRequested)
            {
                string missingBatch = string.Join("\n", missingRomajiIndices.Select(idx => tokens[idx]));
                string? extraRomaji = await _bingEngine.TransliterateJapaneseToRomajiAsync(missingBatch, ct);
                var extraLines = SplitNonEmptyLines(extraRomaji);
                for (int k = 0; k < missingRomajiIndices.Count && k < extraLines.Length; k++)
                {
                    int idx = missingRomajiIndices[k];
                    tokenRomajis[idx] = NormalizeStandardHepburnRomaji(extraLines[k]);
                }
            }

            for (int i = 0; i < tokens.Count; i++)
            {
                string term = tokens[i];
                string romaji = tokenRomajis[i];
                string meaning = i < meaningLines.Length ? meaningLines[i] : string.Empty;

                // Hard completeness gate: every keyword MUST have Term + Romaji + Vietnamese meaning
                if (!string.IsNullOrWhiteSpace(romaji) && IsValidKeywordMeaning(term, meaning))
                    keywords.Add(new JapaneseKeywordItem(term, romaji, meaning));
            }
        }

        bool success = !string.IsNullOrWhiteSpace(sentenceRomaji) || keywords.Count > 0;
        return new JapaneseStudyResult
        {
            Success = success,
            SentenceRomaji = sentenceRomaji,
            Keywords = keywords,
            SourceUsed = "Free"
        };
    }

    public static IReadOnlyList<string> ExtractFreeCandidateTokens(string japaneseText, int maxCount = MaxKeywords)
    {
        if (string.IsNullOrWhiteSpace(japaneseText) || maxCount <= 0)
            return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<(string Token, int Index, int Priority)>();

        foreach (Match match in CandidateTokenRegex.Matches(japaneseText))
        {
            string raw = match.Value.Trim('ー', '・');
            if (string.IsNullOrWhiteSpace(raw) || StopWords.Contains(raw))
                continue;
            if (!seen.Add(raw))
                continue;

            bool isKatakana = raw.All(c => (c >= '\u30A0' && c <= '\u30FF') || c == '\u30FC');
            int priority = raw.Length >= 2
                ? (isKatakana ? 2 : 3) // Kanji compounds first, then Katakana loanwords
                : 1;                   // Single Kanji lowest

            candidates.Add((raw, match.Index, priority));
        }

        if (candidates.Count == 0)
        {
            // Allow short Hiragana-only vocabulary words/phrases (e.g., "ありがとう。") to produce Romaji + Vietnamese meaning
            string trimmed = japaneseText.Trim().Trim('。', '！', '？', '!', '?', '、', ',', '.', '「', '」', '『', '』', '"', '\'');
            if (!string.IsNullOrWhiteSpace(trimmed) &&
                trimmed.Length <= 16 &&
                !StopWords.Contains(trimmed) &&
                trimmed.Any(c => c is >= '\u3040' and <= '\u309F'))
            {
                return new[] { trimmed };
            }
            return Array.Empty<string>();
        }

        // Keep a balanced mix of Kanji compounds and Katakana loanwords when both appear in the same sentence
        var kanjiRanked = candidates
            .Where(c => c.Priority == 3)
            .OrderByDescending(c => Math.Min(c.Token.Length, 4))
            .ThenBy(c => c.Index)
            .ToList();
        var katakanaRanked = candidates
            .Where(c => c.Priority == 2)
            .OrderByDescending(c => Math.Min(c.Token.Length, 4))
            .ThenBy(c => c.Index)
            .ToList();
        var singleKanjiRanked = candidates
            .Where(c => c.Priority == 1)
            .OrderBy(c => c.Index)
            .ToList();

        var selected = new List<(string Token, int Index, int Priority)>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        int kanjiQuota = katakanaRanked.Count > 0 ? Math.Max(1, maxCount - Math.Min(2, katakanaRanked.Count)) : maxCount;
        foreach (var item in kanjiRanked.Take(kanjiQuota))
        {
            if (used.Add(item.Token)) selected.Add(item);
        }

        int katakanaQuota = maxCount - selected.Count;
        foreach (var item in katakanaRanked.Take(Math.Min(2, katakanaQuota)))
        {
            if (used.Add(item.Token)) selected.Add(item);
        }

        foreach (var item in kanjiRanked.Concat(katakanaRanked).Concat(singleKanjiRanked))
        {
            if (selected.Count >= maxCount) break;
            if (used.Add(item.Token)) selected.Add(item);
        }

        return selected
            .OrderBy(c => c.Index)
            .Select(c => c.Token)
            .ToList();
    }

    public static JapaneseStudyResult? ParseAiStudyJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            string cleaned = CodeFenceRegex.Replace(rawJson.Trim(), string.Empty).Trim();
            int start = cleaned.IndexOf('{');
            int end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
                return null;

            cleaned = cleaned[start..(end + 1)];
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string sentenceRomaji = NormalizeStandardHepburnRomaji(ReadStringProperty(root, "romaji"));
            var keywords = new List<JapaneseKeywordItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (TryGetPropertyCaseInsensitive(root, "keywords", out var kwArr) && kwArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in kwArr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string term = ReadStringProperty(el, "term").Trim();
                    string romaji = NormalizeStandardHepburnRomaji(ReadStringProperty(el, "romaji"));
                    string meaning = CleanMeaning(ReadStringProperty(el, "meaning"));

                    if (string.IsNullOrWhiteSpace(term) ||
                        string.IsNullOrWhiteSpace(romaji) ||
                        !IsValidKeywordMeaning(term, meaning))
                    {
                        continue;
                    }
                    if (!seen.Add(term))
                        continue;

                    keywords.Add(new JapaneseKeywordItem(term, romaji, meaning));
                    if (keywords.Count >= MaxKeywords)
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(sentenceRomaji) && keywords.Count == 0)
                return null;

            return new JapaneseStudyResult
            {
                Success = true,
                SentenceRomaji = sentenceRomaji,
                Keywords = keywords,
                SourceUsed = "AI"
            };
        }
        catch
        {
            return null;
        }
    }

    public static (string TranslatedText, string SourceRomaji) ParseGoogleBatchRomajiResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (string.Empty, string.Empty);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
                return (string.Empty, string.Empty);

            var txSb = new StringBuilder();
            var rmSb = new StringBuilder();

            foreach (var seg in root[0].EnumerateArray())
            {
                if (seg.ValueKind != JsonValueKind.Array) continue;

                // Translation segments have seg[0] (translated) and seg[1] (source)
                if (seg.GetArrayLength() >= 2 && seg[0].ValueKind == JsonValueKind.String)
                    txSb.Append(seg[0].GetString());

                // Romanization segment has null/empty seg[0] & seg[1] and seg[3] = source transliteration
                if (seg.GetArrayLength() >= 4 && seg[3].ValueKind == JsonValueKind.String)
                {
                    string rm = seg[3].GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(rm))
                    {
                        if (rmSb.Length > 0 && !rmSb[^1].Equals('\n') && !rm.StartsWith('\n'))
                            rmSb.Append('\n');
                        rmSb.Append(rm);
                    }
                }
            }

            return (txSb.ToString().Trim(), rmSb.ToString().Trim());
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    public static string ConvertKanaToRomaji(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string hira = ToHiragana(input);
        var sb = new StringBuilder(hira.Length * 2);
        bool doubleNextConsonant = false;

        for (int i = 0; i < hira.Length; i++)
        {
            char c = hira[i];

            if (c is 'っ')
            {
                doubleNextConsonant = true;
                continue;
            }

            if (c is 'ー')
            {
                if (sb.Length > 0)
                {
                    char last = char.ToLowerInvariant(sb[^1]);
                    if (last is 'a' or 'i' or 'u' or 'e' or 'o')
                        sb.Append(last);
                }
                doubleNextConsonant = false;
                continue;
            }

            string? syllable = null;
            if (i + 1 < hira.Length)
            {
                string pair = hira.Substring(i, 2);
                if (KanaDigraphs.TryGetValue(pair, out var dig))
                {
                    syllable = dig;
                    i++;
                }
            }

            if (syllable == null && KanaMonographs.TryGetValue(c, out var mono))
                syllable = mono;

            if (syllable != null)
            {
                if (doubleNextConsonant && syllable.Length > 0 && IsConsonant(syllable[0]))
                {
                    sb.Append(syllable.StartsWith("ch", StringComparison.Ordinal) ? 't' : syllable[0]);
                }
                sb.Append(syllable);
                doubleNextConsonant = false;
            }
            else
            {
                sb.Append(c);
                doubleNextConsonant = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static string ToHiragana(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            // Katakana ァ..ヶ (U+30A1..U+30F6) -> Hiragana (offset -0x60)
            if (c is >= '\u30A1' and <= '\u30F6')
                sb.Append((char)(c - 0x60));
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsConsonant(char c) =>
        char.IsAsciiLetter(c) && c is not ('a' or 'e' or 'i' or 'o' or 'u');

    private static bool IsKanaOnly(string text)
    {
        bool hasKana = false;
        foreach (char c in text)
        {
            if (c is >= '\u3040' and <= '\u309F' or >= '\u30A0' and <= '\u30FF' or 'ー' or '・')
            {
                hasKana = true;
                continue;
            }
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
                continue;
            return false;
        }
        return hasKana;
    }

    private static string[] SplitNonEmptyLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();

        return text
            .Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToArray();
    }

    private static string CleanMeaning(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim().Trim('.', '。', ',', '、', ';', '；', '"', '\'');
    }

    public static string NormalizeStandardHepburnRomaji(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length + 8);
        foreach (char c in raw.Trim())
        {
            switch (c)
            {
                case 'ā': case 'â': sb.Append("aa"); break;
                case 'ī': case 'î': sb.Append("ii"); break;
                case 'ū': case 'û': sb.Append("uu"); break;
                case 'ē': case 'ê': sb.Append("ee"); break;
                case 'ō': case 'ô': sb.Append("ou"); break;
                case 'Ā': case 'Â': sb.Append("Aa"); break;
                case 'Ī': case 'Î': sb.Append("Ii"); break;
                case 'Ū': case 'Û': sb.Append("Uu"); break;
                case 'Ē': case 'Ê': sb.Append("Ee"); break;
                case 'Ō': case 'Ô': sb.Append("Ou"); break;
                case '。': sb.Append(". "); break;
                case '、': sb.Append(", "); break;
                case '！': sb.Append("! "); break;
                case '？': sb.Append("? "); break;
                case '（': sb.Append(" ("); break;
                case '）': sb.Append(") "); break;
                case '「': case '」': case '『': case '』': sb.Append('"'); break;
                case '　': sb.Append(' '); break;
                case '\r': case '\n': sb.Append(' '); break;
                default: sb.Append(c); break;
            }
        }

        string normalized = MultiSpaceRegex.Replace(sb.ToString(), " ");
        normalized = SpaceBeforePunctRegex.Replace(normalized, "$1");
        normalized = SpaceAfterOpenParenRegex.Replace(normalized, "$1");
        return normalized.Trim();
    }

    private static string BuildAiRomajiOnlyPrompt() =>
        "Convert the user's Japanese sentence into clean Standard Hepburn Romaji (easy-to-read ASCII without macrons: " +
        "use ou/uu/aa/ii/ee instead of ō/ū/ā/ī/ē). Pronounce particles naturally (wa, o, e), put spaces between words, " +
        "and keep technical codes, acronyms, numbers, and units unchanged (e.g., AHU, 7°C, JA). " +
        "Output ONLY the single Romaji line with no explanations, quotes, or markdown.";

    private static bool IsValidKeywordMeaning(string term, string? meaning) =>
        !string.IsNullOrWhiteSpace(meaning) &&
        !string.Equals(meaning.Trim(), term.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string BuildAiStudyPrompt(string meaningLang)
    {
        return
            "You are a concise Japanese language study assistant for Vietnamese learners. " +
            "Given a Japanese sentence, return ONLY valid JSON with no markdown fences or extra text in this exact schema: " +
            "{\"romaji\":\"...\",\"keywords\":[{\"term\":\"...\",\"romaji\":\"...\",\"meaning\":\"...\"}]}. " +
            "Rules: " +
            "1) 'romaji': full sentence in clean Standard Hepburn Romaji (easy-to-read ASCII without macrons: use ou/uu/aa/ii/ee, " +
            "natural particles wa/o/e, spaces between words, preserving technical codes/units like AHU, 7°C, JA). " +
            "2) 'keywords': 3 to 6 most useful study words (Kanji compounds, key verbs/nouns, Katakana loanwords). " +
            "Exclude basic particles/copulas (は, が, を, に, で, と, の, です, ます). " +
            "3) EVERY keyword MUST include BOTH 'romaji' (ASCII Hepburn) AND 'meaning' (concise 1-4 word translation in Vietnamese / Tieng Viet matching the sentence context). Never leave meaning empty or untranslated.";
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ReadStringProperty(JsonElement obj, string name) =>
        TryGetPropertyCaseInsensitive(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private bool TryGetCached(string cacheKey, out JapaneseStudyResult result)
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

    private void AddToCache(string cacheKey, JapaneseStudyResult result)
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
}
