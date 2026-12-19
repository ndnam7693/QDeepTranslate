namespace QDeepTranslate.Models;

public sealed class TranslationResult
{
    public bool Success { get; init; }
    public string TranslatedText { get; init; } = string.Empty;
    public string DetectedSourceLanguage { get; init; } = "auto";
    public string TargetLanguage { get; init; } = "vi";
    public string EngineUsed { get; init; } = string.Empty;
    public string? ExtractedSourceText { get; init; }
    public string? ErrorMessage { get; init; }
    public bool RequiresApiKeySetup { get; init; }
    public bool UsedFallback { get; init; }
    public IReadOnlyList<GlossaryEntry> MatchedGlossary { get; init; } = Array.Empty<GlossaryEntry>();
}
