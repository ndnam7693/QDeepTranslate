using System.Reflection;
using System.Text;
using QDeepTranslate.Services;

namespace QDeepTranslate.Models;

public sealed record ChangelogEntry(
    string Version,
    string Date,
    string Summary,
    string[] Highlights);

public static class AppInfo
{
    public const string AppName = "QDeepTranslate";

    public const string Author = "Nguyễn Đình Nam · 0349667693 · MEP Engineer";

    public const string AuthorName = "Nguyễn Đình Nam";
    public const string AuthorRole = "MEP Engineer";
    public const string AuthorPhone = "+84 349 667 693";
    public const string AuthorEmail = "ndnam7693@gmail.com";
    public const string AuthorWebsiteUrl = "https://mepfdesign.vn/lien-he/name-card-nam/";
    public const string AuthorWebsiteDisplay = "mepfdesign.vn/lien-he/name-card-nam";
    public const string GitHubRepoUrl = "https://github.com/ndnam7693/QDeepTranslate";
    public const string GitHubRepoDisplay = "github.com/ndnam7693/QDeepTranslate";
    public const string GitHubReleasesUrl = "https://github.com/ndnam7693/QDeepTranslate/releases";

    public static string OriginNote => LocalizationService.Get("settings.about.origin_note");

    // Sau khi tao Repo tren GitHub, dien dang "ten-tai-khoan/ten-repo" (vi du: "namnh/QDeepTranslate")
    public const string DefaultGitHubRepo = "ndnam7693/QDeepTranslate";

    public static IReadOnlyList<ChangelogEntry> Changelog => LocalizationService.GetChangelog();

    public static string FormatFullChangelog(string? langOverride = null)
    {
        var items = LocalizationService.GetChangelog(langOverride);
        var sb = new StringBuilder();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (i > 0) sb.AppendLine();
            sb.AppendLine($"[{item.Version}] {item.Date} — {item.Summary}");
            foreach (var h in item.Highlights)
                sb.AppendLine($"  • {h}");
        }
        return sb.ToString().TrimEnd();
    }

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "1.0.0";
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }
}
