using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using QDeepTranslate.Models;
using Wpf = System.Windows;

namespace QDeepTranslate.Services;

public static class LocalizationService
{
    private sealed class LocalePackDto
    {
        [JsonPropertyName("strings")]
        public Dictionary<string, string> Strings { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("changelog")]
        public List<ChangelogDto> Changelog { get; set; } = new();
    }

    private sealed class ChangelogDto
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("date")]
        public string Date { get; set; } = string.Empty;

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("highlights")]
        public List<string> Highlights { get; set; } = new();
    }

    private sealed record LoadedPack(
        IReadOnlyDictionary<string, string> Strings,
        IReadOnlyList<ChangelogEntry> Changelog);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly object Sync = new();
    private static readonly Dictionary<string, LoadedPack> Packs = LoadEmbeddedPacks();

    public static IReadOnlyList<string> SupportedLanguages { get; } = new[] { "vi", "en", "ja" };

    public static string CurrentLanguage { get; private set; } = "vi";

    public static event EventHandler<string>? LanguageChanged;

    public static string NormalizeLanguageCode(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "vi";
        string clean = lang.Trim().ToLowerInvariant();
        if (clean == "vi" || clean.StartsWith("vi-")) return "vi";
        if (clean == "en" || clean.StartsWith("en-")) return "en";
        if (clean == "ja" || clean.StartsWith("ja-")) return "ja";
        return "vi";
    }

    public static void ApplyLanguage(string? langCode)
    {
        string normalized = NormalizeLanguageCode(langCode);
        LoadedPack activePack;

        lock (Sync)
        {
            CurrentLanguage = normalized;
            activePack = Packs.TryGetValue(normalized, out var p)
                ? p
                : Packs["vi"];
        }

        var viPack = Packs["vi"];
        var app = Wpf.Application.Current;
        if (app != null)
        {
            void UpdateResources()
            {
                foreach (var kv in viPack.Strings)
                {
                    string val = activePack.Strings.TryGetValue(kv.Key, out var localized) &&
                                 !string.IsNullOrEmpty(localized)
                        ? localized
                        : kv.Value;
                    app.Resources[$"Loc.{kv.Key}"] = val;
                }
            }

            if (app.Dispatcher.CheckAccess())
                UpdateResources();
            else
                app.Dispatcher.Invoke(UpdateResources);
        }

        LanguageChanged?.Invoke(null, normalized);
    }

    public static string Get(string key, string? langOverride = null)
    {
        string lang = langOverride != null ? NormalizeLanguageCode(langOverride) : CurrentLanguage;

        if (Packs.TryGetValue(lang, out var pack) &&
            pack.Strings.TryGetValue(key, out var val) &&
            !string.IsNullOrEmpty(val))
        {
            return val;
        }

        if (lang != "vi" &&
            Packs.TryGetValue("vi", out var viPack) &&
            viPack.Strings.TryGetValue(key, out var viVal))
        {
            return viVal;
        }

        return key;
    }

    public static string Format(string key, params object[] args)
    {
        string template = Get(key);
        if (args.Length == 0) return template;
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public static IReadOnlyList<ChangelogEntry> GetChangelog(string? langOverride = null)
    {
        string lang = langOverride != null ? NormalizeLanguageCode(langOverride) : CurrentLanguage;
        if (Packs.TryGetValue(lang, out var pack) && pack.Changelog.Count > 0)
            return pack.Changelog;
        return Packs["vi"].Changelog;
    }

    public static IReadOnlyDictionary<string, string> GetAllStrings(string lang)
    {
        string normalized = NormalizeLanguageCode(lang);
        return Packs.TryGetValue(normalized, out var pack)
            ? pack.Strings
            : Packs["vi"].Strings;
    }

    public static string EscapeWinFormsMnemonic(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        const string marker = "\u0001";
        return text
            .Replace("&&", marker, StringComparison.Ordinal)
            .Replace("&", "&&", StringComparison.Ordinal)
            .Replace(marker, "&&", StringComparison.Ordinal);
    }

    private static Dictionary<string, LoadedPack> LoadEmbeddedPacks()
    {
        var result = new Dictionary<string, LoadedPack>(StringComparer.OrdinalIgnoreCase);
        var asm = Assembly.GetExecutingAssembly();
        var resourceNames = asm.GetManifestResourceNames();

        foreach (string lang in new[] { "vi", "en", "ja" })
        {
            string suffix = $".Locales.{lang}.json";
            string? resName = resourceNames.FirstOrDefault(n =>
                n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

            if (resName == null)
            {
                result[lang] = new LoadedPack(new Dictionary<string, string>(), Array.Empty<ChangelogEntry>());
                continue;
            }

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null)
            {
                result[lang] = new LoadedPack(new Dictionary<string, string>(), Array.Empty<ChangelogEntry>());
                continue;
            }

            using var reader = new StreamReader(stream);
            string json = reader.ReadToEnd();
            var dto = JsonSerializer.Deserialize<LocalePackDto>(json, JsonOptions) ?? new LocalePackDto();
            var changelog = dto.Changelog
                .Select(c => new ChangelogEntry(c.Version, c.Date, c.Summary, c.Highlights.ToArray()))
                .ToArray();

            result[lang] = new LoadedPack(dto.Strings, changelog);
        }

        return result;
    }
}
