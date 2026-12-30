using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using QDeepTranslate.Models;
using QDeepTranslate.Services;
using QDeepTranslate.Services.Ocr;

namespace QDeepTranslate.UI;

public partial class SettingsWindow : Window
{
    private const string StartupRunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "QDeepTranslate";

    private readonly SettingsService _settings;
    private readonly GlossaryService _glossary;
    private readonly WindowsOcrService _ocrService;
    private readonly string _originalUiLanguage;
    private UpdateCheckResult? _lastUpdateResult;
    private bool _suppressThemePreview;
    private bool _suppressLangRoutingPreview;
    private bool _suppressLanguagePreview;
    private bool _saved;
    private bool _hasDynamicUpdateMessage;
    private bool _hasCustomQuickAddHint;

    public event EventHandler? ExitForUpdateRequested;

    public SettingsWindow(SettingsService settings, GlossaryService glossary, WindowsOcrService ocrService)
    {
        InitializeComponent();
        _settings = settings;
        _glossary = glossary;
        _ocrService = ocrService;
        _originalUiLanguage = LocalizationService.NormalizeLanguageCode(settings.Current.UiLanguage);
        LocalizationService.LanguageChanged += OnLanguageChanged;
        LoadToUi();
    }

    protected override void OnClosed(EventArgs e)
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        if (!_saved)
            LocalizationService.ApplyLanguage(_originalUiLanguage);
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, string lang)
    {
        if (Dispatcher.CheckAccess())
            RefreshLocalizedDynamicUi();
        else
            Dispatcher.BeginInvoke(RefreshLocalizedDynamicUi);
    }

    public void SelectApiTab() => MainTabControl.SelectedIndex = 1;

    public void SelectAboutTab() => MainTabControl.SelectedIndex = 4;

    public void SelectTab(int index) =>
        MainTabControl.SelectedIndex = Math.Clamp(index, 0, MainTabControl.Items.Count - 1);

    public void SetQcDemoStatus(string geminiStatus)
    {
        TxtGeminiStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
        TxtGeminiStatus.Text = geminiStatus;
    }

    public void SetQcDemoUpdateState()
    {
        _hasDynamicUpdateMessage = true;
        TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
        TxtUpdateStatus.Text = LocalizationService.Format("qc.demo.update_available", AppInfo.CurrentVersion);
        BtnInstallUpdate.Visibility = Visibility.Visible;
    }

    private void LoadToUi()
    {
        var s = _settings.Current;

        ChkEnableDoubleTap.IsChecked = s.EnableDoubleCtrlC;
        TxtDoubleTapHotkey.Text = s.DoubleTapHotkey;
        TxtDoubleTapThreshold.Text = s.DoubleCtrlCThresholdMs.ToString();
        TxtTranslateHotkey.Text = s.TranslateHotkey;
        TxtReplaceHotkey.Text = s.ReplaceHotkey;
        TxtOcrHotkey.Text = s.OcrHotkey;
        TxtRewriteHotkey.Text = s.RewriteHotkey;
        ChkMouseSelectionIcon.IsChecked = s.EnableMouseSelectionIcon;
        TxtAutoHideMs.Text = s.MouseIconAutoHideMs.ToString();

        SelectComboByTag(CmbActiveEngine, s.ActiveEngine);
        SelectComboByTag(CmbAiProvider, s.AiProvider);

        PwdGemini.Password = _settings.GetGeminiApiKey();
        TxtGeminiModel.Text = s.GeminiModel;
        PwdOpenAi.Password = _settings.GetOpenAIApiKey();
        TxtOpenAiBaseUrl.Text = s.OpenAIBaseUrl;
        TxtOpenAiModel.Text = s.OpenAIModel;

        SelectComboByTag(CmbOcrMode, s.DefaultOcrMode switch
        {
            "AiVision" => "AiVision",
            _ => s.WindowsOcrLanguage switch
            {
                "en-US" => "WinEn",
                "ja" => "WinJa",
                _ => "WinAuto"
            }
        });

        _suppressLanguagePreview = true;
        SelectComboByTag(CmbUiLanguage, LocalizationService.NormalizeLanguageCode(s.UiLanguage));
        _suppressLanguagePreview = false;

        _suppressThemePreview = true;
        SelectComboByTag(CmbTheme, s.Theme);
        _suppressThemePreview = false;
        ApplyTheme(s.Theme);

        _suppressLangRoutingPreview = true;
        SelectComboByTag(CmbPrimaryLang, s.PrimaryTargetLanguage);
        SelectComboByTag(CmbSecondaryLang, s.SecondaryTargetLanguage);
        SelectComboByTag(CmbCloseAction, s.CloseButtonAction);
        ChkEnableSecondLayer.IsChecked = s.EnableSecondTranslationLayer;
        SelectComboByTag(CmbSecondLayerLang, s.SecondLayerTargetLanguage);
        CmbSecondLayerLang.IsEnabled = s.EnableSecondTranslationLayer;
        _suppressLangRoutingPreview = false;
        TxtFontSize.Text = s.PopupFontSize.ToString("0.#", CultureInfo.InvariantCulture);
        ChkEnableJapaneseRomaji.IsChecked = s.EnableJapaneseRomajiLayer;
        ChkEnableJapaneseStudy.IsChecked = s.EnableJapaneseStudyMode;
        ChkShowSourcePreview.IsChecked = s.ShowSourcePreview;
        ChkEnableWheelZoom.IsChecked = s.EnableWheelZoomOnPopup;
        ChkRunAtStartup.IsChecked = IsStartupEnabled();
        TxtExcludedProcesses.Text = string.Join(", ", s.ExcludedProcesses);

        TxtAboutTitle.Text = AppInfo.AppName;
        TxtAboutVersion.Text = $"v{AppInfo.CurrentVersion}";
        TxtAuthorName.Text = AppInfo.AuthorName;
        TxtAuthorRole.Text = AppInfo.AuthorRole;
        TxtAuthorPhone.Text = AppInfo.AuthorPhone;
        BtnOpenEmail.Content = AppInfo.AuthorEmail;
        BtnOpenEmail.ToolTip = $"mailto:{AppInfo.AuthorEmail}";
        BtnOpenWebsite.Content = AppInfo.AuthorWebsiteDisplay;
        BtnOpenWebsite.ToolTip = AppInfo.AuthorWebsiteUrl;
        BtnOpenGitHub.Content = AppInfo.GitHubRepoDisplay;
        BtnOpenGitHub.ToolTip = AppInfo.GitHubRepoUrl;
        QrBorder.ToolTip = AppInfo.AuthorWebsiteUrl;
        ChkAutoCheckUpdates.IsChecked = s.AutoCheckUpdates;

        RefreshLocalizedDynamicUi();
    }

    private void RefreshLocalizedDynamicUi()
    {
        Title = LocalizationService.Format("settings.window_title", AppInfo.AppName, AppInfo.CurrentVersion);

        CbiEngineGoogle.Content = LocalizationService.Get("settings.api.engine_google");
        CbiEngineBing.Content = LocalizationService.Get("settings.api.engine_bing");
        CbiEngineAi.Content = LocalizationService.Get("settings.api.engine_ai");
        RefreshComboSelection(CmbActiveEngine);

        CbiProviderGemini.Content = LocalizationService.Get("settings.api.provider_gemini");
        CbiProviderOpenAi.Content = LocalizationService.Get("settings.api.provider_openai");
        RefreshComboSelection(CmbAiProvider);

        CbiOcrWinAuto.Content = LocalizationService.Get("settings.ocr.win_auto");
        CbiOcrWinEn.Content = LocalizationService.Get("settings.ocr.win_en");
        CbiOcrWinJa.Content = LocalizationService.Get("settings.ocr.win_ja");
        CbiOcrAiVision.Content = LocalizationService.Get("settings.ocr.ai_vision");
        RefreshComboSelection(CmbOcrMode);

        CbiThemeLight.Content = LocalizationService.Get("settings.appearance.theme_light");
        CbiThemeDark.Content = LocalizationService.Get("settings.appearance.theme_dark");
        _suppressThemePreview = true;
        RefreshComboSelection(CmbTheme);
        _suppressThemePreview = false;

        CbiCloseHide.Content = LocalizationService.Get("settings.appearance.close_hide");
        CbiCloseExit.Content = LocalizationService.Get("settings.appearance.close_exit");
        RefreshComboSelection(CmbCloseAction);

        var langs = _ocrService.GetAvailableLanguages();
        TxtAvailableOcrLangs.Text = langs.Count > 0 ? string.Join(", ", langs) : LocalizationService.Get("settings.ocr.none_installed");

        RefreshGlossaryInfo();
        if (!_hasCustomQuickAddHint)
            TxtQuickAddHint.Text = LocalizationService.Get("settings.glossary.quick_add_hint");

        UpdateLangRoutingPreview();

        TxtAboutOrigin.Text = AppInfo.OriginNote;

        if (!_hasDynamicUpdateMessage)
        {
            TxtUpdateStatus.Text = LocalizationService.Format("settings.about.update_idle_compact", AppInfo.CurrentVersion);
        }
    }

    private static void RefreshComboSelection(System.Windows.Controls.ComboBox cmb)
    {
        var sel = cmb.SelectedItem;
        if (sel == null) return;
        cmb.SelectedItem = null;
        cmb.SelectedItem = sel;
    }

    private void RefreshGlossaryInfo()
    {
        TxtGlossaryPath.Text = LocalizationService.Format("settings.glossary.file_fmt", _glossary.ActiveFilePath);
        TxtGlossaryCount.Text = LocalizationService.Format("settings.glossary.count_fmt", _glossary.Count);
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cmb, string tag)
    {
        foreach (ComboBoxItem item in cmb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = item;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        if (key == Key.Back || key == Key.Delete || key == Key.Tab)
            return;

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None) return; // Keep manual typing or require modifier

        e.Handled = true;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");

        int vk = KeyInterop.VirtualKeyFromKey(key);
        string keyName = HotkeySpec.FormatKeyName(vk);
        parts.Add(keyName);

        if (ReferenceEquals(tb, TxtDoubleTapHotkey))
            parts.Add(keyName);

        tb.Text = string.Join("+", parts);
    }

    private void BtnOpenGlossary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_glossary.ActiveFilePath))
            {
                Process.Start(new ProcessStartInfo(_glossary.ActiveFilePath) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(LocalizationService.Format("settings.glossary.open_failed", ex.Message), AppInfo.AppName);
        }
    }

    private void ChkEnableSecondLayer_Changed(object sender, RoutedEventArgs e)
    {
        if (CmbSecondLayerLang != null)
            CmbSecondLayerLang.IsEnabled = ChkEnableSecondLayer.IsChecked == true;
        UpdateLangRoutingPreview();
    }

    private void LangRoutingControl_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressLangRoutingPreview)
            UpdateLangRoutingPreview();
    }

    private void UpdateLangRoutingPreview()
    {
        if (TxtSecondaryLangLabel == null || TxtLangRoutingPreview == null)
            return;

        string p = (CmbPrimaryLang.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "vi";
        string s = (CmbSecondaryLang.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "en";
        string l2 = (CmbSecondLayerLang.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ja";
        bool l2On = ChkEnableSecondLayer.IsChecked == true;

        string pUp = p.ToUpperInvariant();
        string sUp = s.ToUpperInvariant();
        TxtSecondaryLangLabel.Text = LocalizationService.Format("settings.routing.when_source_fmt", pUp);

        if (!l2On)
        {
            TxtLangRoutingPreview.Text = LocalizationService.Format("settings.routing.preview_single_fmt", pUp, sUp);
            return;
        }

        string enL1 = LanguageDetector.ResolveTargetLanguage("Hello", p, s);
        string enL2 = LanguageDetector.ResolveSecondTargetLanguage("Hello", enL1, l2);
        string viL1 = LanguageDetector.ResolveTargetLanguage("Tiếng Việt", p, s);
        string viL2 = LanguageDetector.ResolveSecondTargetLanguage("Tiếng Việt", viL1, l2);
        string jaL1 = LanguageDetector.ResolveTargetLanguage("こんにちは", p, s);
        string jaL2 = LanguageDetector.ResolveSecondTargetLanguage("こんにちは", jaL1, l2);

        TxtLangRoutingPreview.Text = LocalizationService.Format(
            "settings.routing.preview_dual_fmt",
            enL1.ToUpperInvariant(),
            enL2.ToUpperInvariant(),
            viL1.ToUpperInvariant(),
            viL2.ToUpperInvariant(),
            jaL1.ToUpperInvariant(),
            jaL2.ToUpperInvariant());
    }

    private void CmbUiLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguagePreview) return;
        if (CmbUiLanguage.SelectedItem is ComboBoxItem item && item.Tag is string lang)
            LocalizationService.ApplyLanguage(lang);
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThemePreview) return;
        if (CmbTheme.SelectedItem is ComboBoxItem item && item.Tag is string theme)
            ApplyTheme(theme);
    }

    public void ApplyTheme(string? theme)
    {
        bool dark = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);
        if (dark)
        {
            Resources["WinBg"] = BrushFromRgb(15, 23, 42);
            Resources["CardBg"] = BrushFromRgb(30, 41, 59);
            Resources["SubCardBg"] = BrushFromRgb(15, 23, 42);
            Resources["BorderClr"] = BrushFromRgb(71, 85, 105);
            Resources["SubBorderClr"] = BrushFromRgb(51, 65, 85);
            Resources["TextPrimary"] = BrushFromRgb(241, 245, 249);
            Resources["TextMuted"] = BrushFromRgb(148, 163, 184);
            Resources["InputBg"] = BrushFromRgb(15, 23, 42);
            Resources["BtnBg"] = BrushFromRgb(51, 65, 85);
            Resources["BtnFg"] = BrushFromRgb(241, 245, 249);
            Resources["LinkFg"] = BrushFromRgb(96, 165, 250);
        }
        else
        {
            Resources["WinBg"] = BrushFromRgb(248, 250, 252);
            Resources["CardBg"] = System.Windows.Media.Brushes.White;
            Resources["SubCardBg"] = BrushFromRgb(248, 250, 252);
            Resources["BorderClr"] = BrushFromRgb(203, 213, 225);
            Resources["SubBorderClr"] = BrushFromRgb(226, 232, 240);
            Resources["TextPrimary"] = BrushFromRgb(15, 23, 42);
            Resources["TextMuted"] = BrushFromRgb(71, 85, 105);
            Resources["InputBg"] = System.Windows.Media.Brushes.White;
            Resources["BtnBg"] = BrushFromRgb(241, 245, 249);
            Resources["BtnFg"] = BrushFromRgb(15, 23, 42);
            Resources["LinkFg"] = BrushFromRgb(37, 99, 235);
        }
    }

    private static SolidColorBrush BrushFromRgb(byte r, byte g, byte b) =>
        new(System.Windows.Media.Color.FromRgb(r, g, b));

    private void BtnAddGlossaryTerm_Click(object sender, RoutedEventArgs e)
    {
        string src = TxtNewTermSource.Text.Trim();
        string tgt = TxtNewTermTarget.Text.Trim();
        string note = TxtNewTermNote.Text.Trim();

        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(tgt))
        {
            _hasCustomQuickAddHint = true;
            TxtQuickAddHint.Foreground = BrushFromRgb(220, 38, 38);
            TxtQuickAddHint.Text = LocalizationService.Get("settings.glossary.quick_add_missing");
            return;
        }

        if (_glossary.AddOrUpdateEntry(src, tgt, note))
        {
            _hasCustomQuickAddHint = true;
            RefreshGlossaryInfo();
            TxtNewTermSource.Clear();
            TxtNewTermTarget.Clear();
            TxtNewTermNote.Clear();
            TxtQuickAddHint.Foreground = BrushFromRgb(22, 163, 74);
            TxtQuickAddHint.Text = LocalizationService.Format("settings.glossary.quick_add_saved", src, tgt);
        }
        else
        {
            _hasCustomQuickAddHint = true;
            TxtQuickAddHint.Foreground = BrushFromRgb(220, 38, 38);
            TxtQuickAddHint.Text = LocalizationService.Get("settings.glossary.quick_add_failed");
        }
    }

    private void BtnReloadGlossary_Click(object sender, RoutedEventArgs e)
    {
        _glossary.Reload();
        RefreshGlossaryInfo();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnGetGeminiKey_Click(object sender, RoutedEventArgs e) =>
        OpenUrl("https://aistudio.google.com/app/apikey");

    private async void BtnTestGemini_Click(object sender, RoutedEventArgs e) =>
        await RunTestAsync(BtnTestGemini, TxtGeminiStatus, async () =>
        {
            var res = await ConnectionTester.TestGeminiAsync(PwdGemini.Password, TxtGeminiModel.Text);
            if (res.Success && !string.IsNullOrWhiteSpace(res.ResolvedModel))
                TxtGeminiModel.Text = res.ResolvedModel;
            return res;
        });

    private async void BtnTestOpenAi_Click(object sender, RoutedEventArgs e) =>
        await RunTestAsync(BtnTestOpenAi, TxtOpenAiStatus, () =>
            ConnectionTester.TestOpenAiAsync(PwdOpenAi.Password, TxtOpenAiBaseUrl.Text));

    private static async Task RunTestAsync(
        System.Windows.Controls.Button btn,
        TextBlock statusLabel,
        Func<Task<ConnectionTestResult>> testAction)
    {
        btn.IsEnabled = false;
        statusLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
        statusLabel.Text = LocalizationService.Get("settings.api.testing");
        try
        {
            var res = await testAction();
            statusLabel.Foreground = res.Success
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38));
            statusLabel.Text = res.Message;
            statusLabel.ToolTip = res.Message;
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(LocalizationService.Format("settings.about.browser_open_failed", ex.Message), AppInfo.AppName);
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var s = _settings.Current;

        if (!HotkeySpec.TryParse(TxtDoubleTapHotkey.Text, out _))
        {
            System.Windows.MessageBox.Show(LocalizationService.Get("settings.val.double_tap"), AppInfo.AppName);
            return;
        }
        if (!HotkeySpec.TryParse(TxtTranslateHotkey.Text, out _) ||
            !HotkeySpec.TryParse(TxtReplaceHotkey.Text, out _) ||
            !HotkeySpec.TryParse(TxtOcrHotkey.Text, out _) ||
            !HotkeySpec.TryParse(TxtRewriteHotkey.Text, out _))
        {
            System.Windows.MessageBox.Show(LocalizationService.Get("settings.val.hotkeys"), AppInfo.AppName);
            return;
        }

        if (!int.TryParse(TxtDoubleTapThreshold.Text.Trim(), out int thr) || thr < 150 || thr > 1200)
        {
            System.Windows.MessageBox.Show(LocalizationService.Get("settings.val.threshold"), AppInfo.AppName);
            return;
        }
        if (!int.TryParse(TxtAutoHideMs.Text.Trim(), out int hideMs) || hideMs < 800 || hideMs > 10000)
        {
            System.Windows.MessageBox.Show(LocalizationService.Get("settings.val.autohide"), AppInfo.AppName);
            return;
        }
        if (!TryParsePopupFontSize(TxtFontSize.Text, out double fs))
        {
            System.Windows.MessageBox.Show(LocalizationService.Get("settings.val.fontsize"), AppInfo.AppName);
            return;
        }

        s.EnableDoubleCtrlC = ChkEnableDoubleTap.IsChecked == true;
        s.DoubleTapHotkey = TxtDoubleTapHotkey.Text.Trim();
        s.DoubleCtrlCThresholdMs = thr;

        s.TranslateHotkey = TxtTranslateHotkey.Text.Trim();
        s.ReplaceHotkey = TxtReplaceHotkey.Text.Trim();
        s.OcrHotkey = TxtOcrHotkey.Text.Trim();
        s.RewriteHotkey = TxtRewriteHotkey.Text.Trim();

        s.EnableMouseSelectionIcon = ChkMouseSelectionIcon.IsChecked == true;
        s.MouseIconAutoHideMs = hideMs;

        if (CmbActiveEngine.SelectedItem is ComboBoxItem engItem)
            s.ActiveEngine = engItem.Tag?.ToString() ?? "Google";
        if (CmbAiProvider.SelectedItem is ComboBoxItem aiItem)
            s.AiProvider = aiItem.Tag?.ToString() ?? "Gemini";

        _settings.SetApiKeys(s, null, PwdGemini.Password, PwdOpenAi.Password);
        s.GeminiModel = string.IsNullOrWhiteSpace(TxtGeminiModel.Text) ? "auto" : TxtGeminiModel.Text.Trim();
        s.OpenAIBaseUrl = string.IsNullOrWhiteSpace(TxtOpenAiBaseUrl.Text) ? "https://api.openai.com/v1" : TxtOpenAiBaseUrl.Text.Trim();
        s.OpenAIModel = string.IsNullOrWhiteSpace(TxtOpenAiModel.Text) ? "gpt-4o-mini" : TxtOpenAiModel.Text.Trim();

        if (CmbOcrMode.SelectedItem is ComboBoxItem ocrItem)
        {
            string tag = ocrItem.Tag?.ToString() ?? "WinAuto";
            if (tag == "AiVision")
            {
                s.DefaultOcrMode = "AiVision";
            }
            else
            {
                s.DefaultOcrMode = "Windows";
                s.WindowsOcrLanguage = tag switch
                {
                    "WinEn" => "en-US",
                    "WinJa" => "ja",
                    _ => "auto"
                };
            }
        }

        if (CmbUiLanguage.SelectedItem is ComboBoxItem uiLangItem)
            s.UiLanguage = LocalizationService.NormalizeLanguageCode(uiLangItem.Tag?.ToString());
        if (CmbTheme.SelectedItem is ComboBoxItem themeItem)
            s.Theme = themeItem.Tag?.ToString() ?? "Light";
        if (CmbPrimaryLang.SelectedItem is ComboBoxItem primItem)
            s.PrimaryTargetLanguage = primItem.Tag?.ToString() ?? "vi";
        if (CmbSecondaryLang.SelectedItem is ComboBoxItem secItem)
            s.SecondaryTargetLanguage = secItem.Tag?.ToString() ?? "en";
        if (CmbCloseAction.SelectedItem is ComboBoxItem closeItem)
            s.CloseButtonAction = closeItem.Tag?.ToString() ?? "HideToTray";
        s.EnableSecondTranslationLayer = ChkEnableSecondLayer.IsChecked == true;
        if (CmbSecondLayerLang.SelectedItem is ComboBoxItem layer2Item)
            s.SecondLayerTargetLanguage = layer2Item.Tag?.ToString() ?? "ja";
        s.PopupFontSize = Math.Round(fs, 1);
        s.EnableJapaneseRomajiLayer = ChkEnableJapaneseRomaji.IsChecked == true;
        s.EnableJapaneseStudyMode = ChkEnableJapaneseStudy.IsChecked == true;
        s.ShowSourcePreview = ChkShowSourcePreview.IsChecked == true;
        s.EnableWheelZoomOnPopup = ChkEnableWheelZoom.IsChecked == true;
        s.AutoCheckUpdates = ChkAutoCheckUpdates.IsChecked == true;

        s.ExcludedProcesses = TxtExcludedProcesses.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _saved = true;
        LocalizationService.ApplyLanguage(s.UiLanguage);
        _settings.Save(s);
        SetStartupEnabled(ChkRunAtStartup.IsChecked == true);
        Close();
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        _hasDynamicUpdateMessage = true;
        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.Visibility = Visibility.Collapsed;
        TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
        TxtUpdateStatus.Text = LocalizationService.Get("settings.about.update_checking");

        try
        {
            var res = await UpdateService.CheckForUpdatesAsync(_settings.Current.UpdateGitHubRepo);
            _lastUpdateResult = res;

            if (!res.Success)
            {
                TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(217, 119, 6));
                TxtUpdateStatus.Text = res.Message;
                return;
            }

            if (res.HasUpdate)
            {
                TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
                string sizeInfo = res.AssetSizeBytes > 0 ? $" ({res.AssetSizeBytes / (1024.0 * 1024.0):0.1} MB)" : "";
                TxtUpdateStatus.Text = res.Message + sizeInfo;
                BtnInstallUpdate.Visibility = !string.IsNullOrWhiteSpace(res.DownloadUrl) ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
                TxtUpdateStatus.Text = res.Message;
            }
        }
        finally
        {
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private async void BtnInstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        var dlUrl = _lastUpdateResult?.DownloadUrl;
        if (string.IsNullOrWhiteSpace(dlUrl)) return;

        _hasDynamicUpdateMessage = true;
        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.IsEnabled = false;
        PbUpdateProgress.Visibility = Visibility.Visible;
        PbUpdateProgress.Value = 0;
        TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235));
        TxtUpdateStatus.Text = LocalizationService.Get("settings.about.update_downloading");

        var progress = new Progress<int>(pct =>
        {
            PbUpdateProgress.Value = pct;
            TxtUpdateStatus.Text = LocalizationService.Format("settings.about.update_downloading_pct", pct);
        });

        var (ok, msg) = await UpdateService.DownloadAndInstallUpdateAsync(
            dlUrl,
            progress,
            shutdownApp: () => ExitForUpdateRequested?.Invoke(this, EventArgs.Empty));

        if (!ok)
        {
            PbUpdateProgress.Visibility = Visibility.Collapsed;
            BtnCheckUpdate.IsEnabled = true;
            BtnInstallUpdate.IsEnabled = true;
            TxtUpdateStatus.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38));
            TxtUpdateStatus.Text = msg;
        }
    }

    private void BtnOpenChangelog_Click(object sender, RoutedEventArgs e) =>
        OpenUrl(_lastUpdateResult?.ReleasePageUrl ?? AppInfo.GitHubReleasesUrl);

    private void BtnOpenEmail_Click(object sender, RoutedEventArgs e) =>
        OpenUrl($"mailto:{AppInfo.AuthorEmail}");

    private void BtnOpenWebsite_Click(object sender, RoutedEventArgs e) =>
        OpenUrl(AppInfo.AuthorWebsiteUrl);

    private void BtnOpenGitHub_Click(object sender, RoutedEventArgs e) =>
        OpenUrl(AppInfo.GitHubRepoUrl);

    private void QrCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        OpenUrl(AppInfo.AuthorWebsiteUrl);

    public static bool TryParsePopupFontSize(string? raw, out double fontSize)
    {
        fontSize = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string normalized = raw.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out fontSize) &&
               !double.IsNaN(fontSize) &&
               !double.IsInfinity(fontSize) &&
               fontSize >= 11.0 &&
               fontSize <= 26.0;
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, false);
            return key?.GetValue(StartupValueName) != null;
        }
        catch { return false; }
    }

    private static void SetStartupEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, true);
            if (key == null) return;
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    key.SetValue(StartupValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
