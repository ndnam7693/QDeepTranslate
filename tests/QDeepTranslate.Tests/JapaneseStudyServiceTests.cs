using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using QDeepTranslate.Models;
using QDeepTranslate.Services;
using QDeepTranslate.Services.Engines;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class JapaneseStudyServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> RequestedUrls { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage HtmlResponse(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };

    private static SettingsService CreateTempSettings(out string dir, string? geminiKey = null, string uiLang = "vi")
    {
        dir = Path.Combine(Path.GetTempPath(), $"QDeepJaStudyTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(dir);
        settings.Current.UiLanguage = uiLang;
        settings.Current.PrimaryTargetLanguage = "vi";
        if (!string.IsNullOrEmpty(geminiKey))
        {
            settings.Current.AiProvider = "Gemini";
            settings.Current.GeminiModel = "gemini-2.0-flash";
            settings.SetApiKeys(settings.Current, null, geminiKey, null);
        }
        settings.Save(settings.Current);
        return settings;
    }

    private static void CleanupDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void ExtractFreeCandidateTokens_PrioritizesKanjiAndKatakana_CapsAtSix()
    {
        var text = "改善したいです。JA 翻訳クラスには、キーワードをフィルタリングし、ローマ字表記を記録して学習できる機能があります。";
        var tokens = JapaneseStudyService.ExtractFreeCandidateTokens(text, maxCount: 6);

        Assert.NotEmpty(tokens);
        Assert.InRange(tokens.Count, 3, 6);
        Assert.Contains("改善", tokens);
        Assert.Contains("翻訳", tokens);
        Assert.Contains("キーワード", tokens);
        Assert.DoesNotContain("です", tokens);
        Assert.Equal(tokens.Count, tokens.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ExtractFreeCandidateTokens_ReturnsEmptyForNonJapanese()
    {
        Assert.Empty(JapaneseStudyService.ExtractFreeCandidateTokens("Hello world AHU 15 Pa"));
    }

    [Theory]
    [InlineData("改善したい", "kaizen")] // non-kana stays as-is
    [InlineData("ひらがな", "hiragana")]
    [InlineData("キーワード", "kiiwaado")]
    [InlineData("チェック", "chekku")]
    [InlineData("フィルタリング", "firutaringu")]
    [InlineData("がっこう", "gakkou")]
    [InlineData("まっちゃ", "matcha")]
    public void ConvertKanaToRomaji_ConvertsHiraganaKatakanaAndSpecialForms(string input, string expectedContains)
    {
        string result = JapaneseStudyService.ConvertKanaToRomaji(input);
        if (input == "改善したい")
            Assert.Contains("改善shitai", result);
        else
            Assert.Equal(expectedContains, result);
    }

    [Fact]
    public void ParseAiStudyJson_ParsesFencedAndDeduplicatesUpToSix()
    {
        string raw = """
            ```json
            {
              "romaji": "Kaizen shitai desu.",
              "keywords": [
                {"term": "改善", "romaji": "kaizen", "meaning": "cải tiến."},
                {"term": "改善", "romaji": "kaizen", "meaning": "duplicate"},
                {"term": "翻訳", "romaji": "honyaku", "meaning": "dịch thuật"},
                {"term": "記録", "romaji": "kiroku", "meaning": "ghi chép"},
                {"term": "機能", "romaji": "kinou", "meaning": "tính năng"},
                {"term": "学習", "romaji": "gakushuu", "meaning": "học tập"},
                {"term": "表記", "romaji": "hyouki", "meaning": "ký hiệu"},
                {"term": "クラス", "romaji": "kurasu", "meaning": "lớp"}
              ]
            }
            ```
            """;

        var parsed = JapaneseStudyService.ParseAiStudyJson(raw);
        Assert.NotNull(parsed);
        Assert.True(parsed!.Success);
        Assert.Equal("AI", parsed.SourceUsed);
        Assert.Equal("Kaizen shitai desu.", parsed.SentenceRomaji);
        Assert.Equal(6, parsed.Keywords.Count);
        Assert.Equal("cải tiến", parsed.Keywords[0].Meaning);
        Assert.Equal("改善 (kaizen) - cải tiến", parsed.Keywords[0].CopyText);
    }

    [Fact]
    public void ParseAiStudyJson_ReturnsNullOnInvalidPayload()
    {
        Assert.Null(JapaneseStudyService.ParseAiStudyJson("not json at all"));
        Assert.Null(JapaneseStudyService.ParseAiStudyJson("{\"romaji\":\"\",\"keywords\":[]}"));
    }

    [Fact]
    public void ParseGoogleAndBingTransliterateResponses_Work()
    {
        string googleJson = """
            [
              [
                ["Cải tiến\n", "改善\n", null, null, 3],
                ["Dịch thuật", "翻訳", null, null, 3],
                [null, null, null, "Kaizen\nHonyaku"]
              ],
              null,
              "ja"
            ]
            """;
        var (tx, rm) = JapaneseStudyService.ParseGoogleBatchRomajiResponse(googleJson);
        Assert.Equal("Cải tiến\nDịch thuật", tx);
        Assert.Equal("Kaizen\nHonyaku", rm);

        string bingTranslitJson = """[{"text":"Kaizen\nHonyaku","script":"Latn"}]""";
        Assert.Equal("Kaizen\nHonyaku", BingFreeEngine.ParseBingTransliterateResponse(bingTranslitJson));
        Assert.Null(BingFreeEngine.ParseBingTransliterateResponse("{\"statusCode\":400}"));
    }

    [Fact]
    public async Task AnalyzeAsync_UsesAiWhenConfigured_AndCachesResult()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: "AIzaFakeKey123");
        try
        {
            int aiCalls = 0;
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.Host.Contains("generativelanguage.googleapis.com"))
                {
                    aiCalls++;
                    return JsonResponse("""
                        {
                          "candidates": [
                            {
                              "content": {
                                "parts": [
                                  {"text": "{\"romaji\":\"Kaizen shitai desu.\",\"keywords\":[{\"term\":\"改善\",\"romaji\":\"kaizen\",\"meaning\":\"cải tiến\"}]}"}
                                ]
                              }
                            }
                          ]
                        }
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var ai = new AiLlmEngine(http, settings);
            var bing = new BingFreeEngine(http);
            var svc = new JapaneseStudyService(http, settings, ai, bing);

            var first = await svc.AnalyzeAsync("改善したいです。");
            var second = await svc.AnalyzeAsync("改善したいです。");

            Assert.True(first.Success);
            Assert.Equal("AI", first.SourceUsed);
            Assert.Equal("Kaizen shitai desu.", first.SentenceRomaji);
            Assert.Single(first.Keywords);
            Assert.Equal("改善", first.Keywords[0].Term);
            Assert.Equal(1, aiCalls);
            Assert.Equal(first.SentenceRomaji, second.SentenceRomaji);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_FallsBackToFreeGoogle_WhenAiFails()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: "AIzaFakeKey123");
        try
        {
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.Host.Contains("generativelanguage.googleapis.com"))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                if (req.RequestUri!.Host.Contains("translate.googleapis.com"))
                {
                    return JsonResponse("""
                        [
                          [
                            ["Cải tiến\n", "改善したいです。\n", null, null, 3],
                            ["cải tiến", "改善", null, null, 3],
                            [null, null, null, "Kaizen shitai desu.\nKaizen"]
                          ],
                          null,
                          "ja"
                        ]
                        """);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new JapaneseStudyService(http, settings, new AiLlmEngine(http, settings), new BingFreeEngine(http));

            var res = await svc.AnalyzeAsync("改善したいです。");
            Assert.True(res.Success);
            Assert.Equal("Free", res.SourceUsed);
            Assert.Equal("Kaizen shitai desu.", res.SentenceRomaji);
            Assert.Single(res.Keywords);
            Assert.Equal("改善", res.Keywords[0].Term);
            Assert.Equal("Kaizen", res.Keywords[0].Romaji);
            Assert.Equal("cải tiến", res.Keywords[0].Meaning);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_FallsBackToBingTransliterate_WhenGoogleRateLimited()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: null);
        try
        {
            var handler = new StubHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("translate.googleapis.com") || url.Contains("translate.google.com"))
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);

                if (url.Contains("www.bing.com/translator"))
                    return HtmlResponse("<html>IG:\"ABCDEF123456\" data-iid=\"translator.5028\" params_AbusePreventionHelper = [12345,\"tok123\"]</html>");

                if (url.Contains("ttransliteratev3"))
                    return JsonResponse("""[{"text":"Kaizen shitai desu.\nKaizen","script":"Latn"}]""");

                if (url.Contains("ttranslatev3"))
                    return JsonResponse("""[{"translations":[{"text":"cải tiến"}]}]""");

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new JapaneseStudyService(http, settings, new AiLlmEngine(http, settings), new BingFreeEngine(http));

            var res = await svc.AnalyzeAsync("改善したいです。");
            Assert.True(res.Success);
            Assert.Equal("Free", res.SourceUsed);
            Assert.Equal("Kaizen shitai desu.", res.SentenceRomaji);
            Assert.Single(res.Keywords);
            Assert.Equal("Kaizen", res.Keywords[0].Romaji);
            Assert.Equal("cải tiến", res.Keywords[0].Meaning);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Theory]
    [InlineData("kinō no gakushū wa AHU 7°C。", "kinou no gakushuu wa AHU 7°C.")]
    [InlineData("Rōmaji hyōki（ test ）！", "Roumaji hyouki (test)!")]
    [InlineData("ā ī ū ē ō â î û ê ô", "aa ii uu ee ou aa ii uu ee ou")]
    [InlineData("  「Tōkyō」、　ōsaka！  ", "\"Toukyou\", ousaka!")]
    public void NormalizeStandardHepburnRomaji_ConvertsMacronsAndJapanesePunctuation(string input, string expected)
    {
        string actual = JapaneseStudyService.NormalizeStandardHepburnRomaji(input);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task AnalyzeAsync_RomajiOnlyFreeMode_SkipsMeaningTranslationCalls()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: null);
        try
        {
            int bingTranslateCalls = 0;
            int translitCalls = 0;
            var handler = new StubHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("translate.googleapis.com") || url.Contains("translate.google.com"))
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);

                if (url.Contains("www.bing.com/translator"))
                    return HtmlResponse("<html>IG:\"ABCDEF123456\" data-iid=\"translator.5028\" params_AbusePreventionHelper = [12345,\"tok123\"]</html>");

                if (url.Contains("ttransliteratev3"))
                {
                    translitCalls++;
                    return JsonResponse("""[{"text":"Kinō no gakushū。","script":"Latn"}]""");
                }

                if (url.Contains("ttranslatev3"))
                {
                    bingTranslateCalls++;
                    return JsonResponse("""[{"translations":[{"text":"should not be called"}]}]""");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new JapaneseStudyService(http, settings, new AiLlmEngine(http, settings), new BingFreeEngine(http));

            var res = await svc.AnalyzeAsync("昨日の学習。", includeRomaji: true, includeKeywords: false);
            Assert.True(res.Success);
            Assert.Equal("Kinou no gakushuu.", res.SentenceRomaji);
            Assert.Empty(res.Keywords);
            Assert.Equal(1, translitCalls);
            Assert.Equal(0, bingTranslateCalls);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_FullCacheEntry_SatisfiesRomajiOnlyAndKeywordsOnlyWithoutExtraHttp()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: "AIzaFakeKey123");
        try
        {
            int aiCalls = 0;
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri!.Host.Contains("generativelanguage.googleapis.com"))
                {
                    aiCalls++;
                    return JsonResponse("""
                        {
                          "candidates": [
                            {
                              "content": {
                                "parts": [
                                  {"text": "{\"romaji\":\"Kinō no gakushū.\",\"keywords\":[{\"term\":\"学習\",\"romaji\":\"gakushū\",\"meaning\":\"học tập\"}]}"}
                                ]
                              }
                            }
                          ]
                        }
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var svc = new JapaneseStudyService(http, settings, new AiLlmEngine(http, settings), new BingFreeEngine(http));

            var full = await svc.AnalyzeAsync("昨日の学習。", includeRomaji: true, includeKeywords: true);
            var romajiOnly = await svc.AnalyzeAsync("昨日の学習。", includeRomaji: true, includeKeywords: false);
            var keywordsOnly = await svc.AnalyzeAsync("昨日の学習。", includeRomaji: false, includeKeywords: true);

            Assert.Equal(1, aiCalls);
            Assert.Equal("Kinou no gakushuu.", full.SentenceRomaji);
            Assert.Single(full.Keywords);
            Assert.Equal("gakushuu", full.Keywords[0].Romaji);

            Assert.Equal("Kinou no gakushuu.", romajiOnly.SentenceRomaji);
            Assert.Empty(romajiOnly.Keywords);

            Assert.Equal(string.Empty, keywordsOnly.SentenceRomaji);
            Assert.Single(keywordsOnly.Keywords);
            Assert.Equal("学習", keywordsOnly.Keywords[0].Term);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public void ResolveMeaningLanguage_AlwaysReturnsVietnamese()
    {
        Assert.Equal("vi", JapaneseStudyService.ResolveMeaningLanguage("vi", "vi"));
        Assert.Equal("vi", JapaneseStudyService.ResolveMeaningLanguage("en", "en"));
        Assert.Equal("vi", JapaneseStudyService.ResolveMeaningLanguage("ja", "en"));
        Assert.Equal("vi", JapaneseStudyService.ResolveMeaningLanguage(null, null));
    }

    [Fact]
    public void ParseAiStudyJson_DropsKeywordsMissingRomajiOrMeaningOrUntranslated()
    {
        string raw = """
            {
              "romaji": "Kaizen shitai desu.",
              "keywords": [
                {"term": "改善", "romaji": "kaizen", "meaning": "cải tiến"},
                {"term": "翻訳", "romaji": "honyaku", "meaning": ""},
                {"term": "記録", "romaji": "", "meaning": "ghi chép"},
                {"term": "機能", "romaji": "kinou", "meaning": "機能"}
              ]
            }
            """;

        var parsed = JapaneseStudyService.ParseAiStudyJson(raw);
        Assert.NotNull(parsed);
        Assert.Single(parsed!.Keywords);
        Assert.Equal("改善", parsed.Keywords[0].Term);
        Assert.Equal("kaizen", parsed.Keywords[0].Romaji);
        Assert.Equal("cải tiến", parsed.Keywords[0].Meaning);
    }

    [Fact]
    public void ExtractFreeCandidateTokens_IncludesShortHiraganaWord()
    {
        var tokens = JapaneseStudyService.ExtractFreeCandidateTokens("ありがとう。");
        Assert.Single(tokens);
        Assert.Equal("ありがとう", tokens[0]);
    }

    [Fact]
    public async Task AnalyzeAsync_FreeMode_FiltersOutIncompleteKeywordMissingMeaning()
    {
        var settings = CreateTempSettings(out var dir, geminiKey: null, uiLang: "en");
        try
        {
            var handler = new StubHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("translate.googleapis.com"))
                {
                    return JsonResponse("""
                        [
                          [
                            ["Cải tiến và dịch thuật\n", "改善翻訳\n", null, null, 3],
                            ["cải tiến\n", "改善\n", null, null, 3],
                            ["翻訳", "翻訳", null, null, 3],
                            [null, null, null, "Kaizen honyaku\nKaizen\nHonyaku"]
                          ],
                          null,
                          "ja"
                        ]
                        """);
                }

                // Bing fallback fails, leaving 翻訳 without Vietnamese meaning
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });

            using var http = new HttpClient(handler);
            var svc = new JapaneseStudyService(http, settings, new AiLlmEngine(http, settings), new BingFreeEngine(http));

            var res = await svc.AnalyzeAsync("改善と翻訳。");
            Assert.True(res.Success);
            Assert.Single(res.Keywords);
            Assert.Equal("改善", res.Keywords[0].Term);
            Assert.Equal("Kaizen", res.Keywords[0].Romaji);
            Assert.Equal("cải tiến", res.Keywords[0].Meaning);
        }
        finally
        {
            CleanupDir(dir);
        }
    }
}
