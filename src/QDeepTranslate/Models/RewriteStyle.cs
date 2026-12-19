using QDeepTranslate.Services;

namespace QDeepTranslate.Models;

public sealed record RewriteStyleOption(string Key, string Label, string Instruction);

public static class RewriteStyle
{
    public const string Standard = "Standard";
    public const string FormalEmail = "FormalEmail";
    public const string Technical = "Technical";
    public const string Casual = "Casual";

    public static IReadOnlyList<RewriteStyleOption> All { get; } = new[]
    {
        new RewriteStyleOption(
            Standard,
            "Chuẩn hóa",
            "Fix all grammar, spelling, punctuation, and awkward phrasing so it reads naturally and clearly, without changing the original tone or adding fluff."),
        new RewriteStyleOption(
            FormalEmail,
            "Email CĐT",
            "Rewrite in a polite, clear, executive business tone suitable for emailing a client, consultant, or project owner (CĐT). Keep it respectful, decisive, and concise."),
        new RewriteStyleOption(
            Technical,
            "Kỹ thuật",
            "Rewrite in a crisp, direct, objective engineering style suitable for RFI, design reports, or technical specifications. Eliminate filler words and keep sentences tight."),
        new RewriteStyleOption(
            Casual,
            "Trao đổi",
            "Rewrite in a natural, friendly, conversational tone suitable for internal team chat or quick day-to-day coordination while remaining clear and professional.")
    };

    public static RewriteStyleOption Get(string? key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static string GetLocalizedLabel(string? key) => Get(key).Key switch
    {
        FormalEmail => LocalizationService.Get("popup.style.formal"),
        Technical => LocalizationService.Get("popup.style.technical"),
        Casual => LocalizationService.Get("popup.style.casual"),
        _ => LocalizationService.Get("popup.style.standard")
    };
}
