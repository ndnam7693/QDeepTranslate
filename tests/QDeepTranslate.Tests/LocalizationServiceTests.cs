using System.Text.RegularExpressions;
using QDeepTranslate.Services;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class LocalizationServiceTests
{
    private static readonly Regex PlaceholderRegex = new(@"\{\d+(?::[^}]+)?\}", RegexOptions.Compiled);
    private static readonly Regex VietnameseDiacriticsRegex = new(
        "[àáảãạăằắẳẵặâầấẩẫậèéẻẽẹêềếểễệìíỉĩịòóỏõọôồốổỗộơờớởỡợùúủũụưừứửữựỳýỷỹỵđÀÁẢÃẠĂẰẮẲẴẶÂẦẤẨẪẬÈÉẺẼẸÊỀẾỂỄỆÌÍỈĨỊÒÓỎÕỌÔỒỐỔỖỘƠỜỚỞỠỢÙÚỦŨỤƯỪỨỬỮỰỲÝỶỸỴĐ]",
        RegexOptions.Compiled);

    [Fact]
    public void AllLocalePacks_HaveIdenticalKeysAndNonEmptyValues()
    {
        var vi = LocalizationService.GetAllStrings("vi");
        var en = LocalizationService.GetAllStrings("en");
        var ja = LocalizationService.GetAllStrings("ja");

        Assert.NotEmpty(vi);
        Assert.Equal(vi.Keys.OrderBy(k => k), en.Keys.OrderBy(k => k));
        Assert.Equal(vi.Keys.OrderBy(k => k), ja.Keys.OrderBy(k => k));

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var pack = LocalizationService.GetAllStrings(lang);
            foreach (var kv in pack)
            {
                Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Empty translation for [{lang}] {kv.Key}");
            }
        }
    }

    [Fact]
    public void AllLocalePacks_HaveMatchingFormatPlaceholders()
    {
        var vi = LocalizationService.GetAllStrings("vi");

        foreach (var lang in new[] { "en", "ja" })
        {
            var target = LocalizationService.GetAllStrings(lang);
            foreach (var kv in vi)
            {
                var expected = PlaceholderRegex.Matches(kv.Value).Select(m => m.Value).OrderBy(v => v).ToArray();
                var actual = PlaceholderRegex.Matches(target[kv.Key]).Select(m => m.Value).OrderBy(v => v).ToArray();
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void AllLocalePacks_HaveMatchingChangelogStructureAndNoEmptyItems()
    {
        var viLog = LocalizationService.GetChangelog("vi");
        Assert.NotEmpty(viLog);

        foreach (var lang in new[] { "en", "ja" })
        {
            var other = LocalizationService.GetChangelog(lang);
            Assert.Equal(viLog.Count, other.Count);

            for (int i = 0; i < viLog.Count; i++)
            {
                Assert.Equal(viLog[i].Version, other[i].Version);
                Assert.Equal(viLog[i].Date, other[i].Date);
                Assert.False(string.IsNullOrWhiteSpace(other[i].Summary));
                Assert.Equal(viLog[i].Highlights.Length, other[i].Highlights.Length);
                Assert.All(other[i].Highlights, h => Assert.False(string.IsNullOrWhiteSpace(h)));
            }
        }
    }

    [Fact]
    public void TraySecondLayerLabel_ContainsNoHardcodedLanguageCode()
    {
        string[] forbiddenTokens = { "(JA)", "(VI)", "(EN)", "(ZH)", "JA", "日本語", "Vietnamese", "English" };

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            string label = LocalizationService.Get("tray.second_layer", lang);
            foreach (var token in forbiddenTokens)
            {
                Assert.DoesNotContain(token, label, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void EscapeWinFormsMnemonic_EscapesSingleAmpersandWithoutDoubleEscaping()
    {
        Assert.Equal("Thông tin && Cập nhật...", LocalizationService.EscapeWinFormsMnemonic("Thông tin & Cập nhật..."));
        Assert.Equal("About && Updates...", LocalizationService.EscapeWinFormsMnemonic("About & Updates..."));
        Assert.Equal("A && B", LocalizationService.EscapeWinFormsMnemonic("A && B"));
        Assert.Equal(string.Empty, LocalizationService.EscapeWinFormsMnemonic(null));
    }

    [Fact]
    public void EnglishAndJapanesePacks_ContainNoVietnameseDiacritics()
    {
        foreach (var lang in new[] { "en", "ja" })
        {
            var strings = LocalizationService.GetAllStrings(lang);
            foreach (var kv in strings)
            {
                Assert.False(
                    VietnameseDiacriticsRegex.IsMatch(kv.Value),
                    $"Unexpected Vietnamese diacritics in [{lang}] {kv.Key}: {kv.Value}");
            }

            var changelog = LocalizationService.GetChangelog(lang);
            foreach (var entry in changelog)
            {
                Assert.False(
                    VietnameseDiacriticsRegex.IsMatch(entry.Summary),
                    $"Unexpected Vietnamese diacritics in [{lang}] changelog summary {entry.Version}: {entry.Summary}");
                foreach (var h in entry.Highlights)
                {
                    Assert.False(
                        VietnameseDiacriticsRegex.IsMatch(h),
                        $"Unexpected Vietnamese diacritics in [{lang}] changelog highlight {entry.Version}: {h}");
                }
            }
        }
    }

    [Fact]
    public void NormalizeLanguageCode_FallsBackToVietnameseForInvalidValues()
    {
        Assert.Equal("vi", LocalizationService.NormalizeLanguageCode(null));
        Assert.Equal("vi", LocalizationService.NormalizeLanguageCode(""));
        Assert.Equal("vi", LocalizationService.NormalizeLanguageCode("fr"));
        Assert.Equal("vi", LocalizationService.NormalizeLanguageCode("vi-VN"));
        Assert.Equal("en", LocalizationService.NormalizeLanguageCode("EN"));
        Assert.Equal("en", LocalizationService.NormalizeLanguageCode("en-US"));
        Assert.Equal("ja", LocalizationService.NormalizeLanguageCode("ja"));
        Assert.Equal("ja", LocalizationService.NormalizeLanguageCode("ja-JP"));
    }
}
