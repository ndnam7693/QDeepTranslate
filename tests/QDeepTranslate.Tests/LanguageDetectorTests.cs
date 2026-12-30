using QDeepTranslate.Models;
using QDeepTranslate.Services;
using QDeepTranslate.Services.Engines;
using QDeepTranslate.Services.Ocr;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class LanguageDetectorTests
{
    [Theory]
    [InlineData("Hệ thống điều hòa không khí trung tâm", "vi", "en")]
    [InlineData("Kiểm tra áp suất phòng sạch AHU tầng 2", "vi", "en")]
    [InlineData("Cleanroom pressure differential is 15 Pa", "en", "vi")]
    [InlineData("空調機の給気風量を確認してください", "ja", "vi")]
    [InlineData("中央空调系统风量平衡", "zh", "vi")]
    [InlineData("12345 - 67890", "auto", "vi")]
    public void DetectsAndResolvesTargetLanguageCorrectly(string input, string expectedDetected, string expectedTarget)
    {
        var detected = LanguageDetector.Detect(input);
        var target = LanguageDetector.ResolveTargetLanguage(input, "vi", "en");

        Assert.Equal(expectedDetected, detected);
        Assert.Equal(expectedTarget, target);
    }

    [Fact]
    public void KeepsTargetVietnameseForMixedVietnameseAndEnglishText()
    {
        var mixed1 = "Bước tiếp theo: Bạn mở Popup. 300 DPI Visual UX QC Gallery of QDeepTranslate v1.0 screens (Light/Dark Popup, Write Diff, Floating Icon, and all 4 Settings tabs) with self-audit fixes applied.";
        var profile1 = LanguageDetector.DetectDetailed(mixed1);
        Assert.True(profile1.IsMixed);
        Assert.Equal("vi", LanguageDetector.ResolveTargetLanguage(mixed1, "vi", "en"));

        var mixed2 = "I'd like to send you gửi bạn báo cáo và chi tiết lịch họp";
        var profile2 = LanguageDetector.DetectDetailed(mixed2);
        Assert.True(profile2.IsMixed);
        Assert.Equal("vi", LanguageDetector.ResolveTargetLanguage(mixed2, "vi", "en"));
    }

    [Fact]
    public void DetectsGarbledVietnameseFromEnUsOcr()
    {
        Assert.True(WindowsOcrService.LooksLikeGarbledVietnamese(
            "Budc tiép theo: Ben md Popup ( Ctrl+C+C hoöc ALt+W ), kéo thü góc dudi-phải dé xem chCr"));
        Assert.False(WindowsOcrService.LooksLikeGarbledVietnamese(
            "Cleanroom pressure differential is 15 Pa"));
    }

    [Fact]
    public void ParsesStructuredVisionOcrResponse()
    {
        var raw = "<<<OCR>>>\nBước tiếp theo: Open Popup\n<<<TRANSLATION>>>\nBước tiếp theo: Mở Popup";
        var (ocr, trans) = AiLlmEngine.ParseVisionResponse(raw);
        Assert.Equal("Bước tiếp theo: Open Popup", ocr);
        Assert.Equal("Bước tiếp theo: Mở Popup", trans);
    }

    [Theory]
    [InlineData("Verify Chiller supply temperature 7°C", "vi", "ja", "ja")]
    [InlineData("Kiểm tra áp suất phòng sạch AHU tầng 2", "en", "ja", "ja")]
    [InlineData("空調機の給気風量を確認してください", "vi", "ja", "en")]
    [InlineData("中央空调系统风量平衡", "vi", "ja", "ja")]
    [InlineData("Bước tiếp theo: Bạn mở Popup. 300 DPI Visual UX QC Gallery with self-audit fixes applied.", "vi", "ja", "ja")]
    [InlineData("I'd like to send you gửi bạn báo cáo và chi tiết lịch họp", "vi", "ja", "ja")]
    [InlineData("Chiller 7°C 空調機の給気風量を確認してください", "vi", "ja", "en")]
    [InlineData("Kiểm tra AHU 空調機の給気風量を確認してください", "vi", "ja", "en")]
    [InlineData("Verify Chiller capacity", "vi", "zh", "zh")]
    [InlineData("中央空调系统风量平衡", "vi", "zh", "ja")]
    [InlineData("12345 - 67890", "vi", "ja", "ja")]
    public void ResolvesSecondTargetLanguageSmartlyWithoutCollision(
        string input,
        string layer1Target,
        string configuredSecond,
        string expectedSecondTarget)
    {
        var resolved = LanguageDetector.ResolveSecondTargetLanguage(input, layer1Target, configuredSecond);
        Assert.Equal(expectedSecondTarget, resolved);
    }

    [Theory]
    [InlineData("Test hồi quy tự động: Chưa có unit test khóa trần timeout & fallback HTTP 503.")]
    [InlineData("Check bản vẽ AHU và Chiller tầng 2 giúp mình nhé.")]
    public void TreatsVietnameseWithEnglishTechnicalLoanwordsAsVietnameseNotMixed(string input)
    {
        var profile = LanguageDetector.DetectDetailed(input);
        Assert.Equal("vi", profile.DominantLanguage);
        Assert.False(profile.IsMixed);
    }

    [Fact]
    public void ExposesAuthorDetailsOriginCreditAndFullChangelog()
    {
        Assert.Contains("Nguyễn Đình Nam", AppInfo.Author);
        Assert.Contains("0349667693", AppInfo.Author);
        Assert.Contains("MEP Engineer", AppInfo.Author);
        Assert.Contains("QTranslate", AppInfo.OriginNote);
        Assert.Equal("ndnam7693@gmail.com", AppInfo.AuthorEmail);
        Assert.Equal("https://mepfdesign.vn/lien-he/name-card-nam/", AppInfo.AuthorWebsiteUrl);
        Assert.Equal("https://github.com/ndnam7693/QDeepTranslate", AppInfo.GitHubRepoUrl);
        Assert.Equal("https://github.com/ndnam7693/QDeepTranslate/releases", AppInfo.GitHubReleasesUrl);

        string changelog = AppInfo.FormatFullChangelog();
        Assert.Contains("v1.0.6", changelog);
        Assert.Contains("v1.0.5", changelog);
        Assert.Contains("v1.0.4", changelog);
        Assert.Contains("v1.0.3", changelog);
        Assert.Contains("v1.0.2", changelog);
        Assert.Contains("v1.0.1", changelog);
        Assert.Contains("v1.0.0", changelog);
    }
}
