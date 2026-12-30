namespace QDeepTranslate.Models;

public sealed class AppSettings
{
    // Primary trigger: Ctrl+C+C by default
    public bool EnableDoubleCtrlC { get; set; } = true;
    public string DoubleTapHotkey { get; set; } = "Ctrl+C+C";
    public int DoubleCtrlCThresholdMs { get; set; } = 450;

    // Customizable standard hotkeys
    public string TranslateHotkey { get; set; } = "Ctrl+Q";
    public string ReplaceHotkey { get; set; } = "Ctrl+Shift+Q";
    public string OcrHotkey { get; set; } = "Alt+Q";
    public string RewriteHotkey { get; set; } = "Alt+W";

    // Write / Rewrite defaults
    public string DefaultRewriteStyle { get; set; } = "Standard";
    public bool ShowRewriteDiffByDefault { get; set; } = false;

    // Mouse selection icon
    public bool EnableMouseSelectionIcon { get; set; } = true;
    public int MouseIconAutoHideMs { get; set; } = 2500;
    public List<string> ExcludedProcesses { get; set; } = new() { "mstsc", "Taskmgr", "acad", "Revit", "Roamer", "EXCEL" };

    // Language routing (auto-flip: non-VI -> VI, VI -> EN)
    public string PrimaryTargetLanguage { get; set; } = "vi";
    public string SecondaryTargetLanguage { get; set; } = "en";
    public bool EnableSecondTranslationLayer { get; set; } = false;
    public string SecondLayerTargetLanguage { get; set; } = "ja";
    public bool EnableJapaneseRomajiLayer { get; set; } = false;
    public bool EnableJapaneseStudyMode { get; set; } = false;

    // Translation engines
    public string ActiveEngine { get; set; } = "Google"; // Google, Bing, DeepL, Gemini, OpenAI
    public string DeepLApiKeyEnc { get; set; } = string.Empty;
    public string GeminiApiKeyEnc { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "auto";
    public string OpenAIApiKeyEnc { get; set; } = string.Empty;
    public string OpenAIBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OpenAIModel { get; set; } = "gpt-4o-mini";
    public string AiProvider { get; set; } = "Gemini"; // Gemini | OpenAI (used when popup selects "AI")

    // OCR
    public string DefaultOcrMode { get; set; } = "Windows"; // Windows | AiVision
    public string WindowsOcrLanguage { get; set; } = "auto"; // auto | en-US | ja

    // UI & Glossary
    public string UiLanguage { get; set; } = "vi"; // vi | en | ja
    public string Theme { get; set; } = "Light"; // Light | Dark
    public bool ShowSourcePreview { get; set; } = true;
    public bool EnableWheelZoomOnPopup { get; set; } = false;
    public double PopupFontSize { get; set; } = 13.5;
    public double PopupWidth { get; set; } = 460;
    public string CloseButtonAction { get; set; } = "HideToTray"; // HideToTray | ExitApp
    public string GlossaryFileName { get; set; } = "glossary.xlsx";

    // Updates (GitHub Releases)
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateGitHubRepo { get; set; } = string.Empty;
}
