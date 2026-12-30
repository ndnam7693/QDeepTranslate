namespace QDeepTranslate.Models;

public sealed record JapaneseKeywordItem(string Term, string Romaji, string Meaning)
{
    public bool HasMeaning => !string.IsNullOrWhiteSpace(Meaning);

    public string CopyText => HasMeaning
        ? $"{Term} ({Romaji}) - {Meaning}"
        : $"{Term} ({Romaji})";
}

public sealed class JapaneseStudyResult
{
    public bool Success { get; init; }
    public string SentenceRomaji { get; init; } = string.Empty;
    public IReadOnlyList<JapaneseKeywordItem> Keywords { get; init; } = Array.Empty<JapaneseKeywordItem>();
    public string SourceUsed { get; init; } = string.Empty;
}
