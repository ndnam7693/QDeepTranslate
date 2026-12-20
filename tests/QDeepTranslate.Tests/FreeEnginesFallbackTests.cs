using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using QDeepTranslate.Models;
using QDeepTranslate.Services;
using QDeepTranslate.Services.Engines;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class FreeEnginesFallbackTests
{
    [Fact]
    public async Task GoogleFreeEngine_FailsOverToClients5Endpoint_AndCoolsDown429Endpoint()
    {
        var requestedHosts = new List<string>();
        var handler = new MockHttpHandler((req, _) =>
        {
            string host = req.RequestUri!.Host;
            requestedHosts.Add(host);

            if (host == "translate.googleapis.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));

            if (host == "clients5.google.com")
                return Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, """[["Kiểm tra","en"]]"""));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        using var http = new HttpClient(handler);
        var engine = new GoogleFreeEngine(http, TimeSpan.FromMinutes(1));
        var reqDto = new TranslationRequest { Text = "Checking", SourceLanguage = "auto", TargetLanguage = "vi" };

        var first = await engine.TranslateAsync(reqDto);
        Assert.True(first.Success);
        Assert.Equal("Kiểm tra", first.TranslatedText);
        Assert.Equal("en", first.DetectedSourceLanguage);
        Assert.Equal(new[] { "translate.googleapis.com", "clients5.google.com" }, requestedHosts);

        requestedHosts.Clear();
        var second = await engine.TranslateAsync(reqDto);
        Assert.True(second.Success);
        Assert.Equal("Kiểm tra", second.TranslatedText);
        // Primary endpoint is in cooldown and must be skipped on the subsequent call
        Assert.Equal(new[] { "clients5.google.com" }, requestedHosts);
    }

    [Fact]
    public void GoogleFreeEngine_ParsesDictChromeExplicitSourceAndAutoShapes()
    {
        var (explicitText, explicitLang) = GoogleFreeEngine.ParseDictChromeResponse("""["テスト結果"]""", "en");
        Assert.Equal("テスト結果", explicitText);
        Assert.Equal("en", explicitLang);

        var (autoText, autoLang) = GoogleFreeEngine.ParseDictChromeResponse("""[["Dòng 1\nDòng 2","en"]]""", "auto");
        Assert.Equal("Dòng 1\nDòng 2", autoText);
        Assert.Equal("en", autoLang);
    }

    [Fact]
    public async Task BingFreeEngine_ExtractsSessionAndTranslatesViaTTranslateV3()
    {
        string? capturedForm = null;
        string? capturedReferer = null;
        string? capturedPathAndQuery = null;

        var handler = new MockHttpHandler(async (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsoluteUri == "https://www.bing.com/translator")
            {
                const string html = """
                    <html><body>
                    <div id="rich_tta" data-iid="translator.5023"></div>
                    <script>IG:"A4F26DF4";var params_AbusePreventionHelper = [1797745509,"tokSecret123",3600000];</script>
                    </body></html>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(html, Encoding.UTF8, "text/html")
                };
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("ttranslatev3", StringComparison.Ordinal))
            {
                capturedPathAndQuery = req.RequestUri.PathAndQuery;
                capturedReferer = req.Headers.TryGetValues("Referer", out var refs) ? string.Join(",", refs) : null;
                capturedForm = req.Content != null ? await req.Content.ReadAsStringAsync() : null;

                return MockHttpHandler.Json(HttpStatusCode.OK, """
                    [{"translations":[{"text":"Đang kiểm tra","to":"vi"}],"detectedLanguage":{"language":"en"}}]
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var engine = new BingFreeEngine(http);
        var res = await engine.TranslateAsync(new TranslationRequest
        {
            Text = "Checking",
            SourceLanguage = "auto",
            TargetLanguage = "vi"
        });

        Assert.True(res.Success);
        Assert.Equal("Đang kiểm tra", res.TranslatedText);
        Assert.Equal("en", res.DetectedSourceLanguage);
        Assert.Contains("IG=A4F26DF4", capturedPathAndQuery);
        Assert.Contains("IID=translator.5023.1", capturedPathAndQuery);
        Assert.Equal("https://www.bing.com/translator", capturedReferer);
        Assert.Contains("token=tokSecret123", capturedForm);
        Assert.Contains("key=1797745509", capturedForm);
    }

    [Fact]
    public async Task BingFreeEngine_RejectsMyMemoryQuotaWarning()
    {
        var handler = new MockHttpHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "www.bing.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            if (req.RequestUri.Host == "api.mymemory.translated.net")
            {
                return Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, """
                    {
                      "responseStatus": 429,
                      "responseData": {
                        "translatedText": "MYMEMORY WARNING: YOU USED ALL AVAILABLE FREE TRANSLATIONS FOR TODAY."
                      }
                    }
                    """));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var engine = new BingFreeEngine(http);
        var res = await engine.TranslateAsync(new TranslationRequest
        {
            Text = "Checking pipe_tags",
            SourceLanguage = "en",
            TargetLanguage = "vi"
        });

        Assert.False(res.Success);
    }

    [Fact]
    public async Task TranslationOrchestrator_FallsBackGoogleToBing_AndGoogleBingToAi()
    {
        string tempDirA = Path.Combine(Path.GetTempPath(), $"QDeepOrchA_{Guid.NewGuid():N}");
        string tempDirB = Path.Combine(Path.GetTempPath(), $"QDeepOrchB_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            // Case A: Google 429 on all endpoints -> Bing succeeds
            var settingsA = new SettingsService(tempDirA);
            using var glossaryA = new GlossaryService(tempDirA, "glossary.xlsx", watchForChanges: false);
            var handlerA = new MockHttpHandler((req, _) =>
            {
                string host = req.RequestUri!.Host;
                if (host is "translate.googleapis.com" or "clients5.google.com" or "translate.google.com")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));

                if (req.Method == HttpMethod.Get && host == "www.bing.com")
                {
                    const string html = """<script>IG:"IG1";var params_AbusePreventionHelper=[99,"T1",3600];</script>""";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(html, Encoding.UTF8, "text/html")
                    });
                }

                if (req.Method == HttpMethod.Post && host == "www.bing.com")
                {
                    return Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, """
                        [{"translations":[{"text":"Bản dịch Bing","to":"vi"}],"detectedLanguage":{"language":"en"}}]
                        """));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            });

            using var httpA = new HttpClient(handlerA);
            var orchA = new TranslationOrchestrator(settingsA, glossaryA, httpA);
            var resA = await orchA.TranslateAsync("Checking pipe_tags", explicitEngine: "Google", explicitTargetLang: "vi");

            Assert.True(resA.Success);
            Assert.Equal("Bản dịch Bing", resA.TranslatedText);
            Assert.Equal("Bing (Fallback)", resA.EngineUsed);
            Assert.True(resA.UsedFallback);

            // Case B: Google 429 + Bing 500 + configured AI succeeds -> AI (Fallback)
            var settingsB = new SettingsService(tempDirB);
            settingsB.SetApiKeys(settingsB.Current, null, "test-gemini-key", null);
            settingsB.Current.GeminiModel = "gemini-flash-lite-latest";
            using var glossaryB = new GlossaryService(tempDirB, "glossary.xlsx", watchForChanges: false);

            var handlerB = new MockHttpHandler((req, _) =>
            {
                string host = req.RequestUri!.Host;
                if (host is "translate.googleapis.com" or "clients5.google.com" or "translate.google.com")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));

                if (host is "www.bing.com" or "api.mymemory.translated.net")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

                if (host == "generativelanguage.googleapis.com")
                {
                    return Task.FromResult(MockHttpHandler.Json(HttpStatusCode.OK, """
                        { "candidates": [{ "content": { "parts": [{ "text": "Bản dịch AI dự phòng" }] } }] }
                        """));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var httpB = new HttpClient(handlerB);
            var orchB = new TranslationOrchestrator(settingsB, glossaryB, httpB);
            var resB = await orchB.TranslateAsync("Checking pipe_tags", explicitEngine: "Google", explicitTargetLang: "vi");

            Assert.True(resB.Success);
            Assert.Equal("Bản dịch AI dự phòng", resB.TranslatedText);
            Assert.Equal("AI (Fallback)", resB.EngineUsed);
            Assert.True(resB.UsedFallback);
        }
        finally
        {
            try { Directory.Delete(tempDirA, recursive: true); } catch { }
            try { Directory.Delete(tempDirB, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BingFreeEngine_ChunksLongTextOver900Chars_AndTranslatesAllChunks()
    {
        string paragraph = "Verify Air Handling Unit (AHU) capacity, Chiller supply temperature 7°C, and Pressure Differential 15 Pa before handover.";
        string longText = string.Join("\n", Enumerable.Repeat(paragraph, 12));
        Assert.True(longText.Length > 1000);

        var chunks = BingFreeEngine.SplitIntoChunks(longText, 900);
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.True(c.Length <= 900));
        Assert.Equal(longText, string.Concat(chunks));

        int postCount = 0;
        var handler = new MockHttpHandler(async (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsoluteUri == "https://www.bing.com/translator")
            {
                const string html = """<script>IG:"IGLONG";var params_AbusePreventionHelper=[55,"TOK",3600];</script>""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(html, Encoding.UTF8, "text/html")
                };
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("ttranslatev3", StringComparison.Ordinal))
            {
                int idx = Interlocked.Increment(ref postCount);
                await req.Content!.ReadAsStringAsync();
                return MockHttpHandler.Json(HttpStatusCode.OK,
                    "[{\"translations\":[{\"text\":\"Đoạn " + idx + "\",\"to\":\"vi\"}],\"detectedLanguage\":{\"language\":\"en\"}}]");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var engine = new BingFreeEngine(http);
        var res = await engine.TranslateAsync(new TranslationRequest
        {
            Text = longText,
            SourceLanguage = "auto",
            TargetLanguage = "vi"
        });

        Assert.True(res.Success);
        Assert.Equal(2, postCount);
        Assert.Equal("Đoạn 1 Đoạn 2", res.TranslatedText);
        Assert.Equal("en", res.DetectedSourceLanguage);
    }

    [Fact]
    public void BingFreeEngine_DoesNotLoopSessionRefreshOnStatus400()
    {
        var (ok, shouldRefresh, text, lang) = BingFreeEngine.ParseBingV3Response(
            """{"statusCode":400,"errorMessage":""}""",
            "en");

        Assert.False(ok);
        Assert.False(shouldRefresh);
        Assert.Equal(string.Empty, text);
        Assert.Equal("en", lang);
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public MockHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
