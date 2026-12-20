using System.IO;
using MiniExcelLibs;
using QDeepTranslate.Services;
using Xunit;

namespace QDeepTranslate.Tests;

public sealed class GlossaryServiceTests : IDisposable
{
    private readonly string _tempDir;

    public GlossaryServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"QDeepGlossaryTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AutoCreatesStarterGlossary_WhenMissing()
    {
        using var svc = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);
        Assert.True(File.Exists(Path.Combine(_tempDir, "glossary.xlsx")));
        Assert.True(svc.Count >= 20);
    }

    [Fact]
    public void ReadsXlsxEvenWhileOpenedByAnotherProcessWithReadWriteShare()
    {
        var xlsxPath = Path.Combine(_tempDir, "glossary.xlsx");
        MiniExcel.SaveAs(xlsxPath, new[]
        {
            new { Source = "Air Handling Unit", Target = "Bộ xử lý không khí", Note = "HVAC" },
            new { Source = "AHU", Target = "Tổ xử lý không khí", Note = "Short" },
            new { Source = "給気", Target = "Cấp khí tươi", Note = "JP" }
        });

        // Simulate Excel holding the file open
        using var excelLock = new FileStream(xlsxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var svc = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);

        Assert.Equal(3, svc.Count);
        var matches = svc.FindMatches("Check the Air Handling Unit and 給気 fan.");
        Assert.Contains(matches, m => m.Source == "Air Handling Unit");
        Assert.Contains(matches, m => m.Source == "給気");
    }

    [Fact]
    public void EnforcesWordBoundaryForLatinTerms_AndLongestMatchFirst()
    {
        var csvPath = Path.Combine(_tempDir, "glossary.csv");
        File.WriteAllText(csvPath, "Source,Target,Note\nAHU,Bộ AHU,HVAC\nAir Handling Unit,Bộ xử lý không khí,HVAC\n");

        using var svc = new GlossaryService(_tempDir, "glossary.csv", watchForChanges: false);

        var noPartialMatch = svc.FindMatches("Check BAHU and AHU123");
        Assert.Empty(noPartialMatch);

        var multiMatch = svc.FindMatches("Inspect Air Handling Unit and AHU");
        Assert.Equal(2, multiMatch.Count);
        Assert.Equal("Air Handling Unit", multiMatch[0].Source);
    }

    [Fact]
    public void MatchesBidirectionallyFromVietnameseToEnglish_AndAddsPersistedTerm()
    {
        var xlsxPath = Path.Combine(_tempDir, "glossary.xlsx");
        MiniExcel.SaveAs(xlsxPath, new[]
        {
            new { Source = "Smoke Exhaust", Target = "Hệ thống hút khói", Note = "PCCC" },
            new { Source = "Cleanroom", Target = "Phòng sạch", Note = "Cleanroom" }
        });

        using var svc = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);

        var revMatches = svc.FindMatches("Kiểm tra Hệ thống hút khói của Phòng sạch tầng 2.");
        Assert.Contains(revMatches, m => m.Source == "Hệ thống hút khói" && m.Target == "Smoke Exhaust");
        Assert.Contains(revMatches, m => m.Source == "Phòng sạch" && m.Target == "Cleanroom");

        bool added = svc.AddOrUpdateEntry("VRF", "Điều hòa trung tâm VRF", "HVAC");
        Assert.True(added);

        using var reloaded = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);
        var forwardAfterAdd = reloaded.FindMatches("Verify VRF outdoor unit.");
        Assert.Contains(forwardAfterAdd, m => m.Source == "VRF" && m.Target == "Điều hòa trung tâm VRF");
    }

    [Fact]
    public void Reload_PreservesInMemoryTerms_WhenFileIsTemporarilyLocked()
    {
        var xlsxPath = Path.Combine(_tempDir, "glossary.xlsx");
        MiniExcel.SaveAs(xlsxPath, new[]
        {
            new { Source = "Chiller", Target = "Máy làm lạnh nước", Note = "HVAC" },
            new { Source = "AHU", Target = "Bộ xử lý không khí", Note = "HVAC" }
        });

        using var svc = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);
        Assert.Equal(2, svc.Count);

        using (var exclusiveLock = new FileStream(xlsxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            svc.Reload();
            Assert.Equal(2, svc.Count);
            Assert.NotEmpty(svc.FindMatches("Check Chiller pressure"));
        }
    }

    [Fact]
    public void AddOrUpdateEntry_DoesNotMutateInMemoryGlossary_WhenFileWriteFails()
    {
        var xlsxPath = Path.Combine(_tempDir, "glossary.xlsx");
        MiniExcel.SaveAs(xlsxPath, new[]
        {
            new { Source = "AHU", Target = "Bộ xử lý không khí", Note = "HVAC" }
        });

        using var svc = new GlossaryService(_tempDir, "glossary.xlsx", watchForChanges: false);

        using var exclusiveLock = new FileStream(xlsxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        bool ok = svc.AddOrUpdateEntry("VRF", "Điều hòa trung tâm VRF", "HVAC");

        Assert.False(ok);
        Assert.Equal(1, svc.Count);
        Assert.Empty(svc.FindMatches("Verify VRF outdoor unit."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
