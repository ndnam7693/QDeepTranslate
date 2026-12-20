using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MiniExcelLibs;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services;

public sealed class GlossaryService : IDisposable
{
    private readonly string _baseDir;
    private readonly string _preferredFileName;
    private readonly object _sync = new();

    private sealed record CompiledGlossaryEntry(
        GlossaryEntry Entry,
        bool SourceIsCjk,
        Regex? SourceRegex,
        bool TargetIsCjk,
        Regex? TargetRegex);

    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _debounceTimer;
    private List<CompiledGlossaryEntry> _compiled = new();
    private int _version;

    public string ActiveFilePath { get; private set; }
    public int Count { get { lock (_sync) return _compiled.Count; } }
    public int Version => Volatile.Read(ref _version);

    public event EventHandler<int>? GlossaryReloaded;

    public GlossaryService(string? baseDirectory = null, string preferredFileName = "glossary.xlsx", bool watchForChanges = true)
    {
        _baseDir = AppDataPaths.ResolveUserDataDirectory(baseDirectory);
        _preferredFileName = string.IsNullOrWhiteSpace(preferredFileName) ? "glossary.xlsx" : preferredFileName;
        ActiveFilePath = ResolveOrCreateGlossaryPath();
        Reload();

        if (watchForChanges)
            StartWatcher();
    }

    private string ResolveOrCreateGlossaryPath()
    {
        var preferred = Path.Combine(_baseDir, _preferredFileName);
        if (File.Exists(preferred)) return preferred;

        var xlsxPath = Path.Combine(_baseDir, "glossary.xlsx");
        if (File.Exists(xlsxPath)) return xlsxPath;

        var csvPath = Path.Combine(_baseDir, "glossary.csv");
        if (File.Exists(csvPath)) return csvPath;

        // Auto-create starter MEP glossary.xlsx
        CreateStarterGlossary(xlsxPath);
        return xlsxPath;
    }

    public void Reload()
    {
        var path = ActiveFilePath;
        if (!File.Exists(path))
        {
            var csvFallback = Path.Combine(_baseDir, "glossary.csv");
            if (File.Exists(csvFallback))
                path = csvFallback;
            else
                return;
        }

        ActiveFilePath = path;
        var parsed = LoadEntries(path);
        if (parsed == null)
            return;

        // Sort longest-match-first so multi-word terms take priority
        parsed = parsed
            .Where(e => !string.IsNullOrWhiteSpace(e.Source) && !string.IsNullOrWhiteSpace(e.Target))
            .GroupBy(e => e.Source.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(e => e.Source.Length)
            .ToList();

        var compiled = parsed.Select(CompileEntry).ToList();

        lock (_sync)
        {
            _compiled = compiled;
        }

        Interlocked.Increment(ref _version);
        GlossaryReloaded?.Invoke(this, compiled.Count);
    }

    public IReadOnlyList<GlossaryEntry> GetAllEntries()
    {
        lock (_sync)
            return _compiled.Select(c => c.Entry).ToList();
    }

    public IReadOnlyList<GlossaryEntry> FindMatches(string? sourceText, int maxResults = 25)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return Array.Empty<GlossaryEntry>();

        List<CompiledGlossaryEntry> snapshot;
        lock (_sync)
            snapshot = _compiled;

        if (snapshot.Count == 0) return Array.Empty<GlossaryEntry>();

        var matches = new List<GlossaryEntry>();
        var matchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Forward pass (Source -> Target, e.g. EN/JA -> VI)
        foreach (var item in snapshot)
        {
            if (IsCompiledMatch(sourceText, item.Entry.Source, item.SourceIsCjk, item.SourceRegex))
            {
                matches.Add(item.Entry);
                matchedKeys.Add(item.Entry.Source);
                if (matches.Count >= maxResults)
                    return matches;
            }
        }

        // 2. Reverse pass (Target -> Source, e.g. VI -> EN/JA) sorted by Target length descending
        foreach (var item in snapshot.OrderByDescending(c => c.Entry.Target.Length))
        {
            if (matchedKeys.Contains(item.Entry.Source))
                continue;

            if (!item.TargetIsCjk && item.Entry.Target.Length < 3)
                continue;

            if (IsCompiledMatch(sourceText, item.Entry.Target, item.TargetIsCjk, item.TargetRegex))
            {
                matches.Add(new GlossaryEntry(item.Entry.Target, item.Entry.Source, item.Entry.Note));
                matchedKeys.Add(item.Entry.Source);
                if (matches.Count >= maxResults)
                    break;
            }
        }

        return matches;
    }

    public bool AddOrUpdateEntry(string source, string target, string note = "")
    {
        string cleanSrc = source.Trim();
        string cleanTgt = target.Trim();
        string cleanNote = note.Trim();
        if (string.IsNullOrWhiteSpace(cleanSrc) || string.IsNullOrWhiteSpace(cleanTgt))
            return false;

        List<GlossaryEntry> updatedEntries;
        List<CompiledGlossaryEntry> compiled;
        lock (_sync)
        {
            updatedEntries = _compiled
                .Select(c => c.Entry)
                .Where(e => !string.Equals(e.Source, cleanSrc, StringComparison.OrdinalIgnoreCase))
                .ToList();
            updatedEntries.Add(new GlossaryEntry(cleanSrc, cleanTgt, cleanNote));
            updatedEntries = updatedEntries.OrderByDescending(e => e.Source.Length).ToList();
            compiled = updatedEntries.Select(CompileEntry).ToList();
        }

        try
        {
            if (ActiveFilePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var lines = new List<string> { "Source,Target,Note" };
                foreach (var e in updatedEntries)
                    lines.Add($"{CsvEscape(e.Source)},{CsvEscape(e.Target)},{CsvEscape(e.Note)}");
                File.WriteAllLines(ActiveFilePath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            else
            {
                var rows = updatedEntries.Select(e => new { e.Source, e.Target, e.Note }).ToList();
                MiniExcel.SaveAs(ActiveFilePath, rows, overwriteFile: true);
            }
        }
        catch
        {
            return false;
        }

        lock (_sync)
        {
            _compiled = compiled;
        }

        Interlocked.Increment(ref _version);
        GlossaryReloaded?.Invoke(this, compiled.Count);
        return true;
    }

    private static string CsvEscape(string s)
    {
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return s;
        return $"\"{s.Replace("\"", "\"\"")}\"";
    }

    private static CompiledGlossaryEntry CompileEntry(GlossaryEntry entry)
    {
        var (srcCjk, srcRx) = BuildMatcher(entry.Source);
        var (tgtCjk, tgtRx) = BuildMatcher(entry.Target);
        return new CompiledGlossaryEntry(entry, srcCjk, srcRx, tgtCjk, tgtRx);
    }

    private static (bool IsCjk, Regex? Pattern) BuildMatcher(string term)
    {
        if (string.IsNullOrWhiteSpace(term))
            return (false, null);

        bool containsCjk = term.Any(c =>
            (c >= '\u3040' && c <= '\u30FF') ||
            (c >= '\u4E00' && c <= '\u9FFF'));

        if (containsCjk)
            return (true, null);

        string escaped = Regex.Escape(term);
        string prefix = char.IsLetterOrDigit(term[0]) ? @"\b" : "";
        string suffix = char.IsLetterOrDigit(term[^1]) ? @"\b" : "";
        var rx = new Regex(
            $"{prefix}{escaped}{suffix}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        return (false, rx);
    }

    private static bool IsCompiledMatch(string text, string term, bool isCjk, Regex? compiledRegex)
    {
        if (string.IsNullOrWhiteSpace(term)) return false;
        if (isCjk)
            return text.Contains(term, StringComparison.OrdinalIgnoreCase);
        return compiledRegex?.IsMatch(text) ?? false;
    }

    private static List<GlossaryEntry>? LoadEntries(string path)
    {
        var results = new List<GlossaryEntry>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool isCsv = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            var rows = isCsv
                ? MiniExcel.Query(fs, useHeaderRow: true, excelType: ExcelType.CSV)
                : MiniExcel.Query(fs, useHeaderRow: true, excelType: ExcelType.XLSX);

            foreach (IDictionary<string, object> row in rows)
            {
                string src = ExtractCol(row, "Source", "Term", "English", "Nguồn", "TuNguon");
                string tgt = ExtractCol(row, "Target", "Translation", "Vietnamese", "Đích", "Dich");
                string note = ExtractCol(row, "Note", "Notes", "Context", "Ghi chú", "GhiChu");

                if (!string.IsNullOrWhiteSpace(src) && !string.IsNullOrWhiteSpace(tgt))
                {
                    results.Add(new GlossaryEntry(src.Trim(), tgt.Trim(), note.Trim()));
                }
            }
            return results;
        }
        catch
        {
            // Keep previous glossary in memory if file is temporarily mid-save
            return null;
        }
    }

    private static string ExtractCol(IDictionary<string, object> row, params string[] candidates)
    {
        foreach (var kv in row)
        {
            var key = kv.Key?.Trim() ?? string.Empty;
            if (candidates.Any(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase)))
                return kv.Value?.ToString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static void CreateStarterGlossary(string xlsxPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(xlsxPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var starter = new[]
            {
                new { Source = "Air Handling Unit", Target = "Bộ xử lý không khí (AHU)", Note = "HVAC" },
                new { Source = "AHU", Target = "Bộ xử lý không khí (AHU)", Note = "HVAC" },
                new { Source = "Fan Coil Unit", Target = "Dàn lạnh FCU", Note = "HVAC" },
                new { Source = "Chiller", Target = "Máy làm lạnh nước (Chiller)", Note = "HVAC" },
                new { Source = "Cooling Tower", Target = "Tháp giải nhiệt", Note = "HVAC" },
                new { Source = "Variable Air Volume", Target = "Hộp điều chỉnh lưu lượng gió (VAV)", Note = "HVAC" },
                new { Source = "Fire Damper", Target = "Van chặn lửa (FD)", Note = "HVAC / PCCC" },
                new { Source = "Smoke Exhaust", Target = "Hệ thống hút khói", Note = "PCCC" },
                new { Source = "Sprinkler", Target = "Đầu phun chữa cháy tự động", Note = "PCCC" },
                new { Source = "Fire Alarm", Target = "Hệ thống báo cháy", Note = "PCCC" },
                new { Source = "Cleanroom", Target = "Phòng sạch", Note = "Cleanroom" },
                new { Source = "HEPA Filter", Target = "Phin lọc HEPA", Note = "Cleanroom" },
                new { Source = "Airlock", Target = "Buồng đệm khí", Note = "Cleanroom" },
                new { Source = "Pressure Differential", Target = "Chênh lệch áp suất", Note = "Cleanroom" },
                new { Source = "Building Management System", Target = "Hệ thống quản lý tòa nhà (BMS)", Note = "ELV / Controls" },
                new { Source = "Switchgear", Target = "Tủ đóng cắt trung/hạ thế", Note = "Electrical" },
                new { Source = "給気", Target = "Cấp khí tươi (SA)", Note = "HVAC (JP)" },
                new { Source = "排気", Target = "Thải khí / Hút thải (EA)", Note = "HVAC (JP)" },
                new { Source = "空調機", Target = "Máy điều hòa không khí", Note = "HVAC (JP)" },
                new { Source = "消火栓", Target = "Họng nước chữa cháy", Note = "PCCC (JP)" }
            };

            MiniExcel.SaveAs(xlsxPath, starter, overwriteFile: true);
        }
        catch
        {
            // Fallback silently if directory is read-only
        }
    }

    private void StartWatcher()
    {
        try
        {
            if (!Directory.Exists(_baseDir)) return;
            _watcher = new FileSystemWatcher(_baseDir)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
        }
        catch
        {
            // Ignore watcher init issues
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        var ext = Path.GetExtension(e.FullPath);
        if (!ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            return;

        if (Path.GetFileName(e.FullPath).StartsWith("~$", StringComparison.Ordinal))
            return;

        _debounceTimer?.Dispose();
        _debounceTimer = new System.Threading.Timer(_ => Reload(), null, 300, Timeout.Infinite);
    }

    public void Dispose()
    {
        _debounceTimer?.Dispose();
        _watcher?.Dispose();
    }
}
