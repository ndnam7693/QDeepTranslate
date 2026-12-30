using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QDeepTranslate.Models;
using QDeepTranslate.Native;
using QDeepTranslate.Services;

namespace QDeepTranslate.UI;

public partial class TranslationPopupWindow : Window
{
    private readonly TranslationOrchestrator _orchestrator;
    private readonly SettingsService _settings;
    private readonly ClipboardCaptureService _clipboard;

    private string _currentSourceText = string.Empty;
    private string _currentEngine = "Google";
    private string _currentTargetLang = "vi";
    private string _currentLayer2TargetLang = "ja";
    private bool _isWriteMode;
    private string _currentWriteStyle = RewriteStyle.Standard;
    private string _currentWriteTargetLang = "auto";
    private string _lastCleanResultText = string.Empty;
    private bool _lastResultSuccess;
    private string _lastCleanLayer2Text = string.Empty;
    private bool _lastLayer2Success;
    private bool _isPinned;
    private bool _suppressComboEvent;
    private bool _manuallyResizedHeight;
    private bool _manuallyResizedWidth;
    private bool _manuallyResizedSplitter;
    private bool _userDraggedWindow;
    private bool _manualTargetLangOverride;
    private bool _manualLayer2LangOverride;
    private bool _showCleanWriteText;
    private bool _isTemporaryWheelZoomed;
    private double _sessionFontSize = ResponsiveTypography.DefaultBaseFontSize;
    private PhysicalPoint _anchorPoint;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _activeLayer2Cts;
    private CancellationTokenSource? _activeSourceStudyCts;
    private CancellationTokenSource? _activeLayer1StudyCts;
    private CancellationTokenSource? _activeLayer2StudyCts;
    private readonly Dictionary<System.Windows.Controls.Button, int> _copyFeedbackSeq = new();
    private int _sourceRequestVersion;
    private int _layer1RequestVersion;
    private int _layer2RequestVersion;

    private bool IsSecondLayerActive => !_isWriteMode && _settings.Current.EnableSecondTranslationLayer;

    private bool IsAnyJapaneseAssistEnabled =>
        !_isWriteMode &&
        (_settings.Current.EnableJapaneseRomajiLayer || _settings.Current.EnableJapaneseStudyMode);

    private bool ShouldRunJapaneseAssistForTarget(string targetLang) =>
        IsAnyJapaneseAssistEnabled &&
        string.Equals(targetLang, "ja", StringComparison.OrdinalIgnoreCase);

    private bool ShouldRunJapaneseAssistForSource(string sourceText) =>
        IsAnyJapaneseAssistEnabled &&
        SourcePreviewBorder.Visibility == Visibility.Visible &&
        !string.IsNullOrWhiteSpace(sourceText) &&
        string.Equals(LanguageDetector.Detect(sourceText), "ja", StringComparison.OrdinalIgnoreCase);

    public event EventHandler? OpenApiSettingsRequested;
    public event EventHandler? ExitAppRequested;
    public event EventHandler? PopupHidden;

    public TranslationPopupWindow(
        TranslationOrchestrator orchestrator,
        SettingsService settings,
        ClipboardCaptureService clipboard)
    {
        InitializeComponent();
        _orchestrator = orchestrator;
        _settings = settings;
        _clipboard = clipboard;
        LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, string lang)
    {
        void Refresh()
        {
            ApplyCloseButtonTooltip();
            UpdateModeUi();
        }

        if (Dispatcher.CheckAccess())
            Refresh();
        else
            Dispatcher.BeginInvoke(Refresh);
    }

    private void ApplyCloseButtonTooltip()
    {
        bool exitOnClose = string.Equals(_settings.Current.CloseButtonAction, "ExitApp", StringComparison.OrdinalIgnoreCase);
        BtnClose.ToolTip = exitOnClose
            ? LocalizationService.Get("popup.btn.close_exit_tooltip")
            : LocalizationService.Get("popup.btn.close_hide_tooltip");
    }

    public async Task ShowAndTranslateAsync(
        string sourceText,
        PhysicalPoint anchorPoint,
        string? explicitEngine = null,
        bool focusInput = false)
    {
        _isWriteMode = false;
        _userDraggedWindow = false;
        _manualTargetLangOverride = false;
        _manualLayer2LangOverride = false;
        _anchorPoint = anchorPoint;
        _currentSourceText = sourceText ?? string.Empty;
        _currentEngine = string.IsNullOrWhiteSpace(explicitEngine)
            ? _settings.Current.ActiveEngine
            : explicitEngine;
        if (string.Equals(_currentEngine, "DeepL", StringComparison.OrdinalIgnoreCase))
            _currentEngine = "Google";

        ResetPopupDimensionsForNewContent();

        _currentTargetLang = string.IsNullOrWhiteSpace(_currentSourceText)
            ? _settings.Current.PrimaryTargetLanguage
            : LanguageDetector.ResolveTargetLanguage(
                _currentSourceText,
                _settings.Current.PrimaryTargetLanguage,
                _settings.Current.SecondaryTargetLanguage);
        _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
            _currentSourceText,
            _currentTargetLang,
            _settings.Current.SecondLayerTargetLanguage);

        ApplyThemeAndFonts();
        SetTargetLangCombo(_currentTargetLang);
        SetLayer2TargetLangCombo(_currentLayer2TargetLang);
        UpdateModeUi();
        SetSecondLayerVisibility(IsSecondLayerActive);

        TxtSourcePreview.Text = _currentSourceText;
        SetSourcePanelVisibility(_settings.Current.ShowSourcePreview || focusInput);

        ClearAllJapaneseAssistPanels();
        GlossaryStripBorder.Visibility = Visibility.Collapsed;

        ShowAtAnchor();

        if (focusInput && string.IsNullOrWhiteSpace(_currentSourceText))
        {
            _lastCleanResultText = string.Empty;
            _lastResultSuccess = false;
            _lastCleanLayer2Text = string.Empty;
            _lastLayer2Success = false;
            TxtResult.Text = LocalizationService.Get("popup.placeholder.translate");
            TxtResultLayer2.Text = string.Empty;
            RenderResultBody();
            TxtSourcePreview.Focus();
            return;
        }

        await ExecuteTranslationAsync();

        if (focusInput)
        {
            TxtSourcePreview.Focus();
            TxtSourcePreview.SelectAll();
        }
    }

    public async Task ShowAndRewriteAsync(
        string sourceText,
        PhysicalPoint anchorPoint,
        bool focusInput = false)
    {
        _isWriteMode = true;
        _userDraggedWindow = false;
        _manualTargetLangOverride = false;
        _manualLayer2LangOverride = false;
        _showCleanWriteText = false;
        _activeLayer2Cts?.Cancel();
        _currentEngine = "Write";
        _currentWriteTargetLang = "auto";
        _currentWriteStyle = string.IsNullOrWhiteSpace(_settings.Current.DefaultRewriteStyle)
            ? RewriteStyle.Standard
            : _settings.Current.DefaultRewriteStyle;
        _anchorPoint = anchorPoint;
        _currentSourceText = sourceText ?? string.Empty;

        ResetPopupDimensionsForNewContent();

        ApplyThemeAndFonts();
        SetWriteLangCombo(_currentWriteTargetLang);
        UpdateModeUi();
        SetSecondLayerVisibility(false);

        TxtSourcePreview.Text = _currentSourceText;
        SetSourcePanelVisibility(_settings.Current.ShowSourcePreview || focusInput);
        ClearAllJapaneseAssistPanels();
        GlossaryStripBorder.Visibility = Visibility.Collapsed;

        ShowAtAnchor();

        if (focusInput && string.IsNullOrWhiteSpace(_currentSourceText))
        {
            _lastCleanResultText = string.Empty;
            _lastResultSuccess = false;
            TxtResult.Text = LocalizationService.Get("popup.placeholder.rewrite");
            RenderResultBody();
            TxtSourcePreview.Focus();
            return;
        }

        await ExecuteRewriteAsync();

        if (focusInput)
        {
            TxtSourcePreview.Focus();
            TxtSourcePreview.SelectAll();
        }
    }

    public void ShowPrecomputedResult(
        string sourceText,
        TranslationResult result,
        PhysicalPoint anchorPoint)
    {
        _isWriteMode = false;
        _userDraggedWindow = false;
        _manualTargetLangOverride = false;
        _manualLayer2LangOverride = false;
        _anchorPoint = anchorPoint;
        _currentSourceText = sourceText;
        _currentEngine = NormalizeEngineTag(result.EngineUsed);
        _currentTargetLang = string.IsNullOrWhiteSpace(result.TargetLanguage)
            ? _settings.Current.PrimaryTargetLanguage
            : result.TargetLanguage;

        bool canTriggerLayer2 = IsSecondLayerActive &&
                                result.Success &&
                                !string.IsNullOrWhiteSpace(sourceText) &&
                                sourceText != "[OCR]" &&
                                sourceText != "[AI Vision OCR]";

        if (canTriggerLayer2)
        {
            _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
                sourceText,
                _currentTargetLang,
                _settings.Current.SecondLayerTargetLanguage);
        }

        ResetPopupDimensionsForNewContent();

        ApplyThemeAndFonts();
        SetTargetLangCombo(_currentTargetLang);
        if (canTriggerLayer2)
            SetLayer2TargetLangCombo(_currentLayer2TargetLang);
        UpdateModeUi();
        SetSecondLayerVisibility(canTriggerLayer2);

        TxtSourcePreview.Text = sourceText;
        SetSourcePanelVisibility(_settings.Current.ShowSourcePreview);
        ClearAllJapaneseAssistPanels();

        ApplyResult(result);
        ShowAtAnchor();

        if (ShouldRunJapaneseAssistForSource(sourceText) && sourceText != "[OCR]" && sourceText != "[AI Vision OCR]")
            _ = ExecuteJapaneseStudyAsync(0, sourceText, ++_sourceRequestVersion);

        if (canTriggerLayer2)
            _ = ExecuteLayer2TranslationAsync();
    }

    public void ShowLoadingState(
        string sourceLabel,
        string loadingMessage,
        PhysicalPoint anchorPoint,
        string engineTag = "AI")
    {
        _isWriteMode = false;
        _userDraggedWindow = false;
        _activeLayer2Cts?.Cancel();
        _anchorPoint = anchorPoint;
        _currentSourceText = sourceLabel;
        _currentEngine = engineTag;
        _lastCleanResultText = string.Empty;
        _lastResultSuccess = false;
        _lastCleanLayer2Text = string.Empty;
        _lastLayer2Success = false;

        ResetPopupDimensionsForNewContent();
        ApplyThemeAndFonts();
        SetTargetLangCombo(_currentTargetLang);
        UpdateModeUi();
        SetSecondLayerVisibility(false);

        TxtSourcePreview.Text = sourceLabel;
        SetSourcePanelVisibility(_settings.Current.ShowSourcePreview);
        ClearAllJapaneseAssistPanels();
        GlossaryStripBorder.Visibility = Visibility.Collapsed;
        BtnOpenApiSettings.Visibility = Visibility.Collapsed;

        TxtLoading.Text = loadingMessage;
        TxtLoading.Visibility = Visibility.Visible;
        TxtResult.Visibility = Visibility.Collapsed;
        DiffScrollViewer.Visibility = Visibility.Collapsed;

        ShowAtAnchor();
    }

    public void LoadQcDemoState(
        bool isWriteMode,
        bool showDiff,
        string sourceText,
        TranslationResult result,
        string writeStyle = RewriteStyle.FormalEmail,
        double? overrideWidth = null,
        TranslationResult? secondLayerResult = null,
        bool forceSecondLayerVisible = false,
        JapaneseStudyResult? sourceJaStudy = null,
        JapaneseStudyResult? layer1JaStudy = null,
        JapaneseStudyResult? layer2JaStudy = null,
        bool showRomaji = true,
        bool showKeywords = true)
    {
        _isWriteMode = isWriteMode;
        _currentSourceText = sourceText;
        _currentWriteStyle = writeStyle;
        _currentEngine = isWriteMode ? "Write" : (string.IsNullOrWhiteSpace(result.EngineUsed) ? "Google" : result.EngineUsed);
        _currentTargetLang = string.IsNullOrWhiteSpace(result.TargetLanguage) ? "vi" : result.TargetLanguage;

        ResetPopupDimensionsForNewContent();
        if (overrideWidth.HasValue)
        {
            _manuallyResizedWidth = true;
            Width = overrideWidth.Value;
        }

        ApplyThemeAndFonts();
        SetTargetLangCombo(_currentTargetLang);
        UpdateModeUi();

        if (!isWriteMode && forceSecondLayerVisible && secondLayerResult != null)
        {
            _currentLayer2TargetLang = string.IsNullOrWhiteSpace(secondLayerResult.TargetLanguage)
                ? "ja"
                : secondLayerResult.TargetLanguage;
            SetLayer2TargetLangCombo(_currentLayer2TargetLang);
            SetSecondLayerVisibility(true);
            ApplyLayer2Result(secondLayerResult, skipAutoStudy: true);
        }
        else
        {
            SetSecondLayerVisibility(false);
        }

        TxtSourcePreview.Text = sourceText;
        SetSourcePanelVisibility(true);
        ApplyResult(result, skipAutoStudy: true);

        if (sourceJaStudy != null)
            ApplyJapaneseStudyResult(0, sourceJaStudy, showRomaji, showKeywords);
        if (layer1JaStudy != null)
            ApplyJapaneseStudyResult(1, layer1JaStudy, showRomaji, showKeywords);
        if (layer2JaStudy != null)
            ApplyJapaneseStudyResult(2, layer2JaStudy, showRomaji, showKeywords);

        if (sourceJaStudy != null)
            UpdateSourceRowMaxHeight();
    }

    private void SetSourcePanelVisibility(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        SourcePreviewBorder.Visibility = vis;
        SourceResultSplitter.Visibility = vis;
        SourceRow.MinHeight = visible ? 32 : 0;
        if (!visible)
        {
            SourceRow.Height = GridLength.Auto;
            SourceRow.MaxHeight = double.PositiveInfinity;
        }
    }

    private void SetSecondLayerVisibility(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        Layer1SubHeader.Visibility = vis;
        Layer2Splitter.Visibility = vis;
        Layer2Panel.Visibility = vis;

        if (visible)
        {
            Layer2ResultRow.MinHeight = 56;
            Layer2ResultRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            ClearJapaneseStudyPanel(2);
            Layer2ResultRow.MinHeight = 0;
            Layer2ResultRow.Height = GridLength.Auto;
        }

        LanguageControlsPanel.Visibility = (!_isWriteMode && !visible)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ResetPopupDimensionsForNewContent()
    {
        _manuallyResizedHeight = false;
        _manuallyResizedWidth = false;
        _manuallyResizedSplitter = false;
        _isTemporaryWheelZoomed = false;
        _sessionFontSize = _settings.Current.PopupFontSize;
        SizeToContent = SizeToContent.Height;
        Height = double.NaN;
        SourceRow.Height = GridLength.Auto;
        ResultRow.Height = new GridLength(1, GridUnitType.Star);
        Width = Math.Clamp(_settings.Current.PopupWidth, 350, 900);
        ApplyAutoBoundsForCurrentContent(sourceLength: _currentSourceText.Length, resultLength: 0);
        ApplyResponsiveTypography();
    }

    private void ApplyAutoBoundsForCurrentContent(int sourceLength, int resultLength)
    {
        var mon = MonitorDpiHelper.GetMonitorAtPhysicalPoint(_anchorPoint.X, _anchorPoint.Y);
        double workW = mon.WorkArea.Width / mon.DpiScale;
        double workH = mon.WorkArea.Height / mon.DpiScale;

        MaxWidth = Math.Max(480, workW * 0.88);
        if (!_manuallyResizedHeight)
            MaxHeight = Math.Max(320, workH * 0.78);

        if (!_manuallyResizedSplitter && SourcePreviewBorder.Visibility == Visibility.Visible)
        {
            SourceRow.Height = GridLength.Auto;
            SourceRow.MaxHeight = SourceJaAssistPanel.Visibility == Visibility.Visible
                ? Math.Max(220, workH * 0.45)
                : Math.Max(140, workH * 0.36);
        }

        if (!_manuallyResizedWidth)
        {
            double autoW = ResponsiveTypography.ComputeAutoPopupWidth(
                _settings.Current.PopupWidth,
                sourceLength,
                resultLength,
                workW);
            Width = Math.Clamp(autoW, MinWidth, MaxWidth);
        }

        ApplyResponsiveTypography();
    }

    private void ShowAtAnchor()
    {
        int combinedResultLen = _lastCleanResultText.Length + (IsSecondLayerActive ? _lastCleanLayer2Text.Length : 0);
        ApplyAutoBoundsForCurrentContent(_currentSourceText.Length, combinedResultLen);

        if (!IsVisible)
        {
            Left = -32000;
            Top = -32000;
            Show();
        }

        UpdateLayout();
        MonitorDpiHelper.PositionWindowAtPhysicalPoint(
            this,
            _anchorPoint.X,
            _anchorPoint.Y,
            estimatedWidthDip: Width,
            estimatedHeightDip: ActualHeight > 20 ? ActualHeight : 220,
            offsetX: 12,
            offsetY: 16,
            noActivate: false);

        Activate();
    }

    private void UpdateSourceRowMaxHeight()
    {
        if (_manuallyResizedSplitter || SourcePreviewBorder.Visibility != Visibility.Visible)
            return;

        var mon = MonitorDpiHelper.GetMonitorAtPhysicalPoint(_anchorPoint.X, _anchorPoint.Y);
        double workH = mon.WorkArea.Height / mon.DpiScale;
        SourceRow.Height = GridLength.Auto;
        SourceRow.MaxHeight = SourceJaAssistPanel.Visibility == Visibility.Visible
            ? Math.Max(220, workH * 0.45)
            : Math.Max(140, workH * 0.36);
    }

    private async Task ExecuteTranslationAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentSourceText))
            return;

        int sourceVer = ++_sourceRequestVersion;
        Task sourceStudyTask = ShouldRunJapaneseAssistForSource(_currentSourceText)
            ? ExecuteJapaneseStudyAsync(0, _currentSourceText, sourceVer)
            : Task.CompletedTask;

        if (!ShouldRunJapaneseAssistForSource(_currentSourceText))
            ClearJapaneseStudyPanel(0);

        if (IsSecondLayerActive)
        {
            SetSecondLayerVisibility(true);
            await Task.WhenAll(ExecuteLayer1TranslationAsync(), ExecuteLayer2TranslationAsync());
        }
        else
        {
            _activeLayer2Cts?.Cancel();
            SetSecondLayerVisibility(false);
            await ExecuteLayer1TranslationAsync();
        }

        _ = sourceStudyTask;
    }

    private async Task ExecuteLayer1TranslationAsync()
    {
        int reqVer = ++_layer1RequestVersion;
        _activeCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        var ct = cts.Token;

        TxtLoading.Text = LocalizationService.Get("popup.loading.translating");
        TxtLoading.Visibility = Visibility.Visible;
        TxtResult.Visibility = Visibility.Collapsed;
        DiffScrollViewer.Visibility = Visibility.Collapsed;
        BtnOpenApiSettings.Visibility = Visibility.Collapsed;
        GlossaryStripBorder.Visibility = Visibility.Collapsed;
        ClearJapaneseStudyPanel(1);

        try
        {
            var res = await _orchestrator.TranslateAsync(
                _currentSourceText,
                explicitEngine: _currentEngine,
                explicitTargetLang: _currentTargetLang,
                ct: ct,
                onStatus: msg => Dispatcher.BeginInvoke(() =>
                {
                    if (reqVer == _layer1RequestVersion && TxtLoading.Visibility == Visibility.Visible)
                        TxtLoading.Text = msg;
                }));

            if (!ct.IsCancellationRequested && reqVer == _layer1RequestVersion)
            {
                ApplyResult(res);
                RepositionAfterContentUpdate();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer translation call
        }
        catch (Exception ex)
        {
            if (reqVer == _layer1RequestVersion)
            {
                ApplyResult(new TranslationResult
                {
                    Success = false,
                    EngineUsed = _currentEngine,
                    TargetLanguage = _currentTargetLang,
                    ErrorMessage = LocalizationService.Format("popup.error.process", ex.Message)
                });
                RepositionAfterContentUpdate();
            }
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
                _activeCts = null;
        }
    }

    private async Task ExecuteLayer2TranslationAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentSourceText) || !IsSecondLayerActive)
            return;

        int reqVer = ++_layer2RequestVersion;
        _activeLayer2Cts?.Cancel();
        using var cts = new CancellationTokenSource();
        _activeLayer2Cts = cts;
        var ct = cts.Token;

        TxtLoadingLayer2.Text = LocalizationService.Get("popup.loading.layer2");
        TxtLoadingLayer2.Visibility = Visibility.Visible;
        TxtResultLayer2.Visibility = Visibility.Collapsed;
        ClearJapaneseStudyPanel(2);

        try
        {
            var res = await _orchestrator.TranslateAsync(
                _currentSourceText,
                explicitEngine: _currentEngine,
                explicitTargetLang: _currentLayer2TargetLang,
                ct: ct,
                onStatus: msg => Dispatcher.BeginInvoke(() =>
                {
                    if (reqVer == _layer2RequestVersion && TxtLoadingLayer2.Visibility == Visibility.Visible)
                        TxtLoadingLayer2.Text = msg;
                }));

            if (!ct.IsCancellationRequested && reqVer == _layer2RequestVersion)
            {
                ApplyLayer2Result(res);
                RepositionAfterContentUpdate();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer Layer 2 translation call
        }
        catch (Exception ex)
        {
            if (reqVer == _layer2RequestVersion)
            {
                ApplyLayer2Result(new TranslationResult
                {
                    Success = false,
                    EngineUsed = _currentEngine,
                    TargetLanguage = _currentLayer2TargetLang,
                    ErrorMessage = LocalizationService.Format("popup.error.layer2_process", ex.Message)
                });
                RepositionAfterContentUpdate();
            }
        }
        finally
        {
            if (ReferenceEquals(_activeLayer2Cts, cts))
                _activeLayer2Cts = null;
        }
    }

    private async Task ExecuteRewriteAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentSourceText))
            return;

        int reqVer = ++_layer1RequestVersion;
        _activeCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        var ct = cts.Token;

        TxtLoading.Text = LocalizationService.Get("popup.loading.rewriting");
        TxtLoading.Visibility = Visibility.Visible;
        TxtResult.Visibility = Visibility.Collapsed;
        DiffScrollViewer.Visibility = Visibility.Collapsed;
        BtnOpenApiSettings.Visibility = Visibility.Collapsed;
        GlossaryStripBorder.Visibility = Visibility.Collapsed;
        ClearAllJapaneseAssistPanels();

        try
        {
            var res = await _orchestrator.RewriteAsync(
                _currentSourceText,
                styleKey: _currentWriteStyle,
                targetLangOverride: _currentWriteTargetLang,
                ct: ct,
                onStatus: msg => Dispatcher.BeginInvoke(() =>
                {
                    if (reqVer == _layer1RequestVersion && TxtLoading.Visibility == Visibility.Visible)
                        TxtLoading.Text = msg;
                }));

            if (!ct.IsCancellationRequested && reqVer == _layer1RequestVersion)
            {
                ApplyResult(res);
                RepositionAfterContentUpdate();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer rewrite call
        }
        catch (Exception ex)
        {
            if (reqVer == _layer1RequestVersion)
            {
                ApplyResult(new TranslationResult
                {
                    Success = false,
                    EngineUsed = "Write",
                    TargetLanguage = _currentWriteTargetLang,
                    ErrorMessage = LocalizationService.Format("popup.error.rewrite", ex.Message)
                });
                RepositionAfterContentUpdate();
            }
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
                _activeCts = null;
        }
    }

    private void RepositionAfterContentUpdate()
    {
        UpdateLayout();
        if (_userDraggedWindow) return;
        MonitorDpiHelper.PositionWindowAtPhysicalPoint(
            this,
            _anchorPoint.X,
            _anchorPoint.Y,
            estimatedWidthDip: Width,
            estimatedHeightDip: ActualHeight,
            offsetX: 12,
            offsetY: 16,
            noActivate: true);
    }

    private void ApplyResult(TranslationResult res, bool skipAutoStudy = false)
    {
        TxtLoading.Visibility = Visibility.Collapsed;
        _lastResultSuccess = res.Success;

        if (res.Success)
        {
            _lastCleanResultText = res.TranslatedText;
            TxtResult.Text = res.TranslatedText;
            TxtSourceLangBadge.Text = string.IsNullOrWhiteSpace(res.DetectedSourceLanguage)
                ? "Auto"
                : res.DetectedSourceLanguage.ToUpperInvariant();
        }
        else
        {
            _lastCleanResultText = string.Empty;
            TxtResult.Text = $"⚠ {res.ErrorMessage ?? LocalizationService.Get("popup.error.generic")}";
        }

        BtnOpenApiSettings.Visibility = !res.Success && res.RequiresApiKeySetup
            ? Visibility.Visible
            : Visibility.Collapsed;

        RenderResultBody();
        int combinedResultLen = _lastCleanResultText.Length +
                                (Layer2Panel.Visibility == Visibility.Visible ? _lastCleanLayer2Text.Length : 0);
        ApplyAutoBoundsForCurrentContent(_currentSourceText.Length, combinedResultLen);

        if (res.MatchedGlossary.Count > 0)
        {
            GlossaryItemsControl.ItemsSource = res.MatchedGlossary;
            GlossaryStripBorder.Visibility = Visibility.Visible;
        }
        else
        {
            GlossaryItemsControl.ItemsSource = null;
            GlossaryStripBorder.Visibility = Visibility.Collapsed;
        }

        if (!skipAutoStudy)
        {
            if (res.Success && ShouldRunJapaneseAssistForTarget(res.TargetLanguage) && !string.IsNullOrWhiteSpace(res.TranslatedText))
                _ = ExecuteJapaneseStudyAsync(1, res.TranslatedText, _layer1RequestVersion);
            else
                ClearJapaneseStudyPanel(1);
        }
    }

    private void ApplyLayer2Result(TranslationResult res, bool skipAutoStudy = false)
    {
        TxtLoadingLayer2.Visibility = Visibility.Collapsed;
        TxtResultLayer2.Visibility = Visibility.Visible;
        _lastLayer2Success = res.Success;

        if (res.Success)
        {
            _lastCleanLayer2Text = res.TranslatedText;
            TxtResultLayer2.Text = res.TranslatedText;
        }
        else
        {
            _lastCleanLayer2Text = string.Empty;
            TxtResultLayer2.Text = $"⚠ {res.ErrorMessage ?? LocalizationService.Get("popup.error.layer2_generic")}";
        }

        int combinedResultLen = _lastCleanResultText.Length + _lastCleanLayer2Text.Length;
        ApplyAutoBoundsForCurrentContent(_currentSourceText.Length, combinedResultLen);

        if (!skipAutoStudy)
        {
            if (res.Success && ShouldRunJapaneseAssistForTarget(res.TargetLanguage) && !string.IsNullOrWhiteSpace(res.TranslatedText))
                _ = ExecuteJapaneseStudyAsync(2, res.TranslatedText, _layer2RequestVersion);
            else
                ClearJapaneseStudyPanel(2);
        }
    }

    private void ClearAllJapaneseAssistPanels()
    {
        ClearJapaneseStudyPanel(0);
        ClearJapaneseStudyPanel(1);
        ClearJapaneseStudyPanel(2);
    }

    private (StackPanel Panel, TextBlock Status, Border RomajiBorder, System.Windows.Controls.TextBox RomajiBox, Border KeywordsBorder, ItemsControl KeywordsControl) GetJapaneseAssistSlotControls(int slot) =>
        slot switch
        {
            0 => (SourceJaAssistPanel, TxtSourceJaStudyStatus, SourceJaRomajiBorder, TxtSourceJaRomaji, SourceJaKeywordsBorder, SourceJaKeywordsControl),
            1 => (Layer1JaAssistPanel, TxtLayer1JaStudyStatus, Layer1JaRomajiBorder, TxtLayer1JaRomaji, Layer1JaKeywordsBorder, Layer1JaKeywordsControl),
            _ => (Layer2JaAssistPanel, TxtLayer2JaStudyStatus, Layer2JaRomajiBorder, TxtLayer2JaRomaji, Layer2JaKeywordsBorder, Layer2JaKeywordsControl)
        };

    private int GetSlotRequestVersion(int slot) => slot switch
    {
        0 => _sourceRequestVersion,
        1 => _layer1RequestVersion,
        _ => _layer2RequestVersion
    };

    private CancellationTokenSource? GetSlotStudyCts(int slot) => slot switch
    {
        0 => _activeSourceStudyCts,
        1 => _activeLayer1StudyCts,
        _ => _activeLayer2StudyCts
    };

    private void SetSlotStudyCts(int slot, CancellationTokenSource? cts)
    {
        if (slot == 0) _activeSourceStudyCts = cts;
        else if (slot == 1) _activeLayer1StudyCts = cts;
        else _activeLayer2StudyCts = cts;
    }

    private void ClearJapaneseStudyPanel(int slot)
    {
        GetSlotStudyCts(slot)?.Cancel();
        SetSlotStudyCts(slot, null);

        var (panel, status, romajiBorder, romajiBox, keywordsBorder, keywordsControl) = GetJapaneseAssistSlotControls(slot);
        panel.Visibility = Visibility.Collapsed;
        status.Visibility = Visibility.Collapsed;
        romajiBox.Text = string.Empty;
        romajiBorder.Visibility = Visibility.Collapsed;
        keywordsControl.ItemsSource = null;
        keywordsBorder.Visibility = Visibility.Collapsed;

        if (slot == 0)
            UpdateSourceRowMaxHeight();
    }

    private void ApplyJapaneseStudyResult(int slot, JapaneseStudyResult study, bool showRomaji, bool showKeywords)
    {
        bool displayRomaji = showRomaji && !string.IsNullOrWhiteSpace(study.SentenceRomaji);
        bool displayKeywords = showKeywords && study.Keywords.Count > 0;
        if (!study.Success || (!displayRomaji && !displayKeywords))
        {
            ClearJapaneseStudyPanel(slot);
            return;
        }

        var (panel, status, romajiBorder, romajiBox, keywordsBorder, keywordsControl) = GetJapaneseAssistSlotControls(slot);
        status.Visibility = Visibility.Collapsed;

        romajiBox.Text = displayRomaji ? study.SentenceRomaji : string.Empty;
        romajiBorder.Visibility = displayRomaji ? Visibility.Visible : Visibility.Collapsed;

        keywordsControl.ItemsSource = displayKeywords ? study.Keywords : null;
        keywordsBorder.Visibility = displayKeywords ? Visibility.Visible : Visibility.Collapsed;

        panel.Visibility = Visibility.Visible;
        if (slot == 0)
            UpdateSourceRowMaxHeight();
    }

    private async Task ExecuteJapaneseStudyAsync(int slot, string japaneseText, int expectedReqVersion)
    {
        bool needRomaji = _settings.Current.EnableJapaneseRomajiLayer;
        bool needKeywords = _settings.Current.EnableJapaneseStudyMode;
        if (_isWriteMode || (!needRomaji && !needKeywords))
        {
            ClearJapaneseStudyPanel(slot);
            return;
        }

        GetSlotStudyCts(slot)?.Cancel();
        using var cts = new CancellationTokenSource();
        SetSlotStudyCts(slot, cts);

        var (panel, status, romajiBorder, romajiBox, keywordsBorder, keywordsControl) = GetJapaneseAssistSlotControls(slot);
        status.Text = LocalizationService.Get(needKeywords ? "popup.ja_study.loading" : "popup.ja_romaji.loading");
        status.Visibility = Visibility.Visible;
        romajiBox.Text = string.Empty;
        romajiBorder.Visibility = Visibility.Collapsed;
        keywordsControl.ItemsSource = null;
        keywordsBorder.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        if (slot == 0)
            UpdateSourceRowMaxHeight();

        try
        {
            var study = await _orchestrator.AnalyzeJapaneseStudyAsync(japaneseText, needRomaji, needKeywords, cts.Token);
            if (cts.Token.IsCancellationRequested) return;
            if (GetSlotRequestVersion(slot) != expectedReqVersion) return;

            bool currentRomaji = _settings.Current.EnableJapaneseRomajiLayer;
            bool currentKeywords = _settings.Current.EnableJapaneseStudyMode;
            if (_isWriteMode || (!currentRomaji && !currentKeywords))
            {
                ClearJapaneseStudyPanel(slot);
                return;
            }

            ApplyJapaneseStudyResult(slot, study, currentRomaji, currentKeywords);
            RepositionAfterContentUpdate();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer translation request
        }
        catch
        {
            if (!cts.Token.IsCancellationRequested && GetSlotRequestVersion(slot) == expectedReqVersion)
                ClearJapaneseStudyPanel(slot);
        }
        finally
        {
            if (ReferenceEquals(GetSlotStudyCts(slot), cts))
                SetSlotStudyCts(slot, null);
        }
    }

    private async void BtnCopySourceRomaji_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopySourceRomaji, TxtSourceJaRomaji.Text, "⧉");

    private async void BtnCopyLayer1Romaji_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopyLayer1Romaji, TxtLayer1JaRomaji.Text, "⧉");

    private async void BtnCopyLayer2Romaji_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopyLayer2Romaji, TxtLayer2JaRomaji.Text, "⧉");

    private async void JaKeywordChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not JapaneseKeywordItem item)
            return;

        await _clipboard.SetClipboardTextAsync(item.CopyText);
        int seq = _copyFeedbackSeq.TryGetValue(btn, out int prev) ? prev + 1 : 1;
        _copyFeedbackSeq[btn] = seq;

        var originalContent = btn.Content;
        double originalMinWidth = btn.MinWidth;
        if (btn.ActualWidth > 0)
            btn.MinWidth = btn.ActualWidth;
        btn.Content = new TextBlock
        {
            Text = $"✓ {LocalizationService.Get("popup.ja_study.copied")}",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = Resources["JaKeywordRomajiFg"] as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue
        };

        await Task.Delay(900);
        if (_copyFeedbackSeq.TryGetValue(btn, out int latest) && latest == seq)
        {
            btn.Content = originalContent;
            btn.MinWidth = originalMinWidth;
        }
    }

    private void RenderResultBody()
    {
        if (_isWriteMode && _lastResultSuccess && !string.IsNullOrEmpty(_lastCleanResultText) && !_showCleanWriteText)
        {
            TxtResult.Visibility = Visibility.Collapsed;
            DiffScrollViewer.Visibility = Visibility.Visible;
            PopulateDiffInlines();
        }
        else
        {
            DiffScrollViewer.Visibility = Visibility.Collapsed;
            TxtResult.Visibility = Visibility.Visible;
        }
    }

    private void PopulateDiffInlines()
    {
        TxtDiffResult.Inlines.Clear();
        bool dark = string.Equals(_settings.Current.Theme, "Dark", StringComparison.OrdinalIgnoreCase);

        var removedBg = dark ? BrushFromRgb(127, 29, 29) : BrushFromRgb(254, 226, 226);
        var removedFg = dark ? BrushFromRgb(252, 165, 165) : BrushFromRgb(185, 28, 28);
        var addedBg = dark ? BrushFromRgb(20, 83, 45) : BrushFromRgb(220, 252, 231);
        var addedFg = dark ? BrushFromRgb(134, 239, 172) : BrushFromRgb(21, 128, 61);
        var normalFg = dark ? BrushFromRgb(241, 245, 249) : BrushFromRgb(15, 23, 42);

        var segments = TextDiffService.ComputeDiff(_currentSourceText, _lastCleanResultText);
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (i > 0 &&
                ((segments[i - 1].Kind == DiffKind.Removed && seg.Kind == DiffKind.Added) ||
                 (segments[i - 1].Kind == DiffKind.Added && seg.Kind == DiffKind.Removed)))
            {
                TxtDiffResult.Inlines.Add(new Run(" "));
            }

            var run = new Run(seg.Text);
            switch (seg.Kind)
            {
                case DiffKind.Removed:
                    run.Background = removedBg;
                    run.Foreground = removedFg;
                    run.TextDecorations = TextDecorations.Strikethrough;
                    break;
                case DiffKind.Added:
                    run.Background = addedBg;
                    run.Foreground = addedFg;
                    run.FontWeight = FontWeights.SemiBold;
                    break;
                default:
                    run.Foreground = normalFg;
                    break;
            }
            TxtDiffResult.Inlines.Add(run);
        }
    }

    private void ApplyResponsiveTypography()
    {
        double baseFont = _isTemporaryWheelZoomed ? _sessionFontSize : _settings.Current.PopupFontSize;
        bool scaleWithWidth = !_isTemporaryWheelZoomed && (_manuallyResizedWidth || Width < ResponsiveTypography.DefaultPopupWidth);
        var m = ResponsiveTypography.Compute(baseFont, Width, scaleWithWidth);
        TxtResult.FontSize = m.ResultFontSize;
        TxtResultLayer2.FontSize = m.ResultFontSize;
        TxtDiffResult.FontSize = m.ResultFontSize;
        TxtDiffResult.LineHeight = m.DiffLineHeight;
        TxtSourcePreview.FontSize = m.SourceFontSize;
        double romajiFont = Math.Clamp(Math.Round(m.ResultFontSize - 3.0, 1), 9.5, 14.5);
        TxtSourceJaRomaji.FontSize = Math.Clamp(Math.Round(m.SourceFontSize - 2.0, 1), 9.5, 13.5);
        TxtLayer1JaRomaji.FontSize = romajiFont;
        TxtLayer2JaRomaji.FontSize = romajiFont;
    }

    private void ApplyThemeAndFonts()
    {
        bool dark = string.Equals(_settings.Current.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        ApplyResponsiveTypography();

        if (dark)
        {
            RootCard.Background = BrushFromRgb(30, 41, 59);
            RootCard.BorderBrush = BrushFromRgb(71, 85, 105);
            HeaderBorder.Background = BrushFromRgb(15, 23, 42);
            HeaderBorder.BorderBrush = BrushFromRgb(51, 65, 85);
            RewriteBarBorder.Background = BrushFromRgb(15, 23, 42);
            RewriteBarBorder.BorderBrush = BrushFromRgb(51, 65, 85);
            SourceResultSplitter.BorderBrush = BrushFromRgb(51, 65, 85);
            SourceResultSplitter.Foreground = BrushFromRgb(71, 85, 105);
            Layer2Splitter.BorderBrush = BrushFromRgb(51, 65, 85);
            Layer2Splitter.Foreground = BrushFromRgb(71, 85, 105);
            GlossaryStripBorder.Background = BrushFromRgb(15, 23, 42);
            GlossaryStripBorder.BorderBrush = BrushFromRgb(51, 65, 85);

            var fg = BrushFromRgb(241, 245, 249);
            var mutedFg = BrushFromRgb(148, 163, 184);
            TxtResult.Foreground = fg;
            TxtResult.CaretBrush = fg;
            TxtResultLayer2.Foreground = fg;
            TxtResultLayer2.CaretBrush = fg;
            TxtDiffResult.Foreground = fg;
            TxtLoading.Foreground = mutedFg;
            TxtLoadingLayer2.Foreground = mutedFg;
            TxtLayer1Prefix.Foreground = mutedFg;
            TxtLayer2Prefix.Foreground = mutedFg;
            TxtGlossaryHeader.Foreground = mutedFg;
            TxtSourcePreview.Foreground = BrushFromRgb(203, 213, 225);
            TxtSourcePreview.CaretBrush = fg;
            TxtSourceLangBadge.Foreground = fg;
            Resources["GlossaryChipBg"] = BrushFromRgb(51, 65, 85);
            Resources["GlossaryChipFg"] = fg;
            Resources["JaStudyPanelBg"] = BrushFromRgb(15, 23, 42);
            Resources["JaStudyPanelBorder"] = BrushFromRgb(51, 65, 85);
            Resources["JaStudyRomajiFg"] = BrushFromRgb(148, 163, 184);
            Resources["JaKeywordChipBg"] = BrushFromRgb(42, 24, 32);
            Resources["JaKeywordChipBorder"] = BrushFromRgb(185, 28, 28);
            Resources["JaKeywordTermFg"] = fg;
            Resources["JaKeywordRomajiFg"] = BrushFromRgb(248, 113, 113);
            Resources["JaKeywordMeaningFg"] = BrushFromRgb(203, 213, 225);
            Resources["JaRomajiCardBg"] = BrushFromRgb(42, 21, 27);
            Resources["JaRomajiCardBorder"] = BrushFromRgb(153, 27, 27);
            Resources["JaRomajiTextFg"] = BrushFromRgb(248, 113, 113);
            Resources["JaRomajiBadgeBg"] = BrushFromRgb(127, 29, 29);
            Resources["JaRomajiBadgeFg"] = BrushFromRgb(254, 202, 202);
            TxtSourceJaRomaji.CaretBrush = fg;
            TxtLayer1JaRomaji.CaretBrush = fg;
            TxtLayer2JaRomaji.CaretBrush = fg;
            BtnCopySourceRomaji.Foreground = fg;
            BtnCopyLayer1Romaji.Foreground = fg;
            BtnCopyLayer2Romaji.Foreground = fg;
            CmbTargetLang.Background = BrushFromRgb(30, 41, 59);
            CmbTargetLang.BorderBrush = BrushFromRgb(71, 85, 105);
            CmbTargetLang.Foreground = fg;
            CmbLayer1TargetLang.Background = BrushFromRgb(30, 41, 59);
            CmbLayer1TargetLang.BorderBrush = BrushFromRgb(71, 85, 105);
            CmbLayer1TargetLang.Foreground = fg;
            CmbLayer2TargetLang.Background = BrushFromRgb(30, 41, 59);
            CmbLayer2TargetLang.BorderBrush = BrushFromRgb(71, 85, 105);
            CmbLayer2TargetLang.Foreground = fg;
            CmbWriteLang.Background = BrushFromRgb(30, 41, 59);
            CmbWriteLang.BorderBrush = BrushFromRgb(71, 85, 105);
            CmbWriteLang.Foreground = fg;
            BtnPin.Foreground = fg;
            BtnCopy.Foreground = fg;
            BtnReplace.Foreground = fg;
            BtnCopyLayer1.Foreground = fg;
            BtnReplaceLayer1.Foreground = fg;
            BtnCopyBoth.Foreground = fg;
            BtnCopyLayer2.Foreground = fg;
            BtnReplaceLayer2.Foreground = fg;
            BtnMinimize.Foreground = fg;
            BtnClose.Foreground = fg;
            BtnSwapLang.Foreground = fg;
        }
        else
        {
            RootCard.Background = System.Windows.Media.Brushes.White;
            RootCard.BorderBrush = BrushFromRgb(203, 213, 225);
            HeaderBorder.Background = BrushFromRgb(248, 250, 252);
            HeaderBorder.BorderBrush = BrushFromRgb(226, 232, 240);
            RewriteBarBorder.Background = BrushFromRgb(241, 245, 249);
            RewriteBarBorder.BorderBrush = BrushFromRgb(226, 232, 240);
            SourceResultSplitter.BorderBrush = BrushFromRgb(226, 232, 240);
            SourceResultSplitter.Foreground = BrushFromRgb(203, 213, 225);
            Layer2Splitter.BorderBrush = BrushFromRgb(226, 232, 240);
            Layer2Splitter.Foreground = BrushFromRgb(203, 213, 225);
            GlossaryStripBorder.Background = BrushFromRgb(241, 245, 249);
            GlossaryStripBorder.BorderBrush = BrushFromRgb(226, 232, 240);

            var fg = BrushFromRgb(15, 23, 42);
            var mutedFg = BrushFromRgb(71, 85, 105);
            TxtResult.Foreground = fg;
            TxtResult.CaretBrush = fg;
            TxtResultLayer2.Foreground = fg;
            TxtResultLayer2.CaretBrush = fg;
            TxtDiffResult.Foreground = fg;
            TxtLoading.Foreground = BrushFromRgb(100, 116, 139);
            TxtLoadingLayer2.Foreground = BrushFromRgb(100, 116, 139);
            TxtLayer1Prefix.Foreground = mutedFg;
            TxtLayer2Prefix.Foreground = mutedFg;
            TxtGlossaryHeader.Foreground = mutedFg;
            TxtSourcePreview.Foreground = mutedFg;
            TxtSourcePreview.CaretBrush = fg;
            TxtSourceLangBadge.Foreground = fg;
            Resources["GlossaryChipBg"] = BrushFromRgb(226, 232, 240);
            Resources["GlossaryChipFg"] = BrushFromRgb(30, 41, 59);
            Resources["JaStudyPanelBg"] = BrushFromRgb(248, 250, 252);
            Resources["JaStudyPanelBorder"] = BrushFromRgb(226, 232, 240);
            Resources["JaStudyRomajiFg"] = BrushFromRgb(71, 85, 105);
            Resources["JaKeywordChipBg"] = BrushFromRgb(255, 245, 245);
            Resources["JaKeywordChipBorder"] = BrushFromRgb(254, 202, 202);
            Resources["JaKeywordTermFg"] = BrushFromRgb(15, 23, 42);
            Resources["JaKeywordRomajiFg"] = BrushFromRgb(220, 38, 38);
            Resources["JaKeywordMeaningFg"] = BrushFromRgb(71, 85, 105);
            Resources["JaRomajiCardBg"] = BrushFromRgb(254, 242, 242);
            Resources["JaRomajiCardBorder"] = BrushFromRgb(254, 202, 202);
            Resources["JaRomajiTextFg"] = BrushFromRgb(220, 38, 38);
            Resources["JaRomajiBadgeBg"] = BrushFromRgb(254, 226, 226);
            Resources["JaRomajiBadgeFg"] = BrushFromRgb(185, 28, 28);
            TxtSourceJaRomaji.CaretBrush = fg;
            TxtLayer1JaRomaji.CaretBrush = fg;
            TxtLayer2JaRomaji.CaretBrush = fg;
            BtnCopySourceRomaji.Foreground = fg;
            BtnCopyLayer1Romaji.Foreground = fg;
            BtnCopyLayer2Romaji.Foreground = fg;
            CmbTargetLang.Background = BrushFromRgb(241, 245, 249);
            CmbTargetLang.BorderBrush = BrushFromRgb(203, 213, 225);
            CmbTargetLang.Foreground = fg;
            CmbLayer1TargetLang.Background = BrushFromRgb(241, 245, 249);
            CmbLayer1TargetLang.BorderBrush = BrushFromRgb(203, 213, 225);
            CmbLayer1TargetLang.Foreground = fg;
            CmbLayer2TargetLang.Background = BrushFromRgb(241, 245, 249);
            CmbLayer2TargetLang.BorderBrush = BrushFromRgb(203, 213, 225);
            CmbLayer2TargetLang.Foreground = fg;
            CmbWriteLang.Background = System.Windows.Media.Brushes.White;
            CmbWriteLang.BorderBrush = BrushFromRgb(203, 213, 225);
            CmbWriteLang.Foreground = fg;
            BtnPin.Foreground = fg;
            BtnCopy.Foreground = fg;
            BtnReplace.Foreground = fg;
            BtnCopyLayer1.Foreground = fg;
            BtnReplaceLayer1.Foreground = fg;
            BtnCopyBoth.Foreground = fg;
            BtnCopyLayer2.Foreground = fg;
            BtnReplaceLayer2.Foreground = fg;
            BtnMinimize.Foreground = fg;
            BtnClose.Foreground = fg;
            BtnSwapLang.Foreground = fg;
        }

        ApplyCloseButtonTooltip();
    }

    public void RefreshFromSettings()
    {
        if (!IsVisible) return;

        ApplyThemeAndFonts();
        SetSourcePanelVisibility(_settings.Current.ShowSourcePreview);
        UpdateModeUi();

        if (!_isWriteMode)
        {
            bool layer2Active = IsSecondLayerActive;
            SetSecondLayerVisibility(layer2Active);
            if (layer2Active && !string.IsNullOrWhiteSpace(_currentSourceText) && string.IsNullOrWhiteSpace(_lastCleanLayer2Text))
                _ = ExecuteLayer2TranslationAsync();

            if (!IsAnyJapaneseAssistEnabled)
            {
                ClearAllJapaneseAssistPanels();
            }
            else
            {
                bool showR = _settings.Current.EnableJapaneseRomajiLayer;
                bool showK = _settings.Current.EnableJapaneseStudyMode;

                void SyncSlot(int slot, string text, bool eligible)
                {
                    if (!eligible || string.IsNullOrWhiteSpace(text))
                    {
                        ClearJapaneseStudyPanel(slot);
                        return;
                    }
                    var (_, _, romajiBorder, romajiBox, keywordsBorder, keywordsControl) = GetJapaneseAssistSlotControls(slot);
                    bool needRefetch = (showR && string.IsNullOrWhiteSpace(romajiBox.Text)) ||
                                       (showK && keywordsControl.ItemsSource == null);
                    if (needRefetch)
                    {
                        _ = ExecuteJapaneseStudyAsync(slot, text, GetSlotRequestVersion(slot));
                    }
                    else
                    {
                        romajiBorder.Visibility = showR && !string.IsNullOrWhiteSpace(romajiBox.Text) ? Visibility.Visible : Visibility.Collapsed;
                        keywordsBorder.Visibility = showK && keywordsControl.ItemsSource != null ? Visibility.Visible : Visibility.Collapsed;
                        var (panel, _, _, _, _, _) = GetJapaneseAssistSlotControls(slot);
                        panel.Visibility = romajiBorder.Visibility == Visibility.Visible || keywordsBorder.Visibility == Visibility.Visible
                            ? Visibility.Visible
                            : Visibility.Collapsed;
                        if (slot == 0) UpdateSourceRowMaxHeight();
                    }
                }

                SyncSlot(0, _currentSourceText, ShouldRunJapaneseAssistForSource(_currentSourceText));
                SyncSlot(1, _lastCleanResultText, _lastResultSuccess && ShouldRunJapaneseAssistForTarget(_currentTargetLang));
                SyncSlot(2, _lastCleanLayer2Text, layer2Active && _lastLayer2Success && ShouldRunJapaneseAssistForTarget(_currentLayer2TargetLang));
            }
        }
        else
        {
            ClearAllJapaneseAssistPanels();
        }
    }

    private void UpdateModeUi()
    {
        bool dark = string.Equals(_settings.Current.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        var activeBg = BrushFromRgb(37, 99, 235);
        var writeActiveBg = BrushFromRgb(5, 150, 105);
        var activeFg = System.Windows.Media.Brushes.White;
        var idleBg = System.Windows.Media.Brushes.Transparent;
        var idleFg = dark ? BrushFromRgb(203, 213, 225) : BrushFromRgb(71, 85, 105);

        var buttons = new[] { BtnGoogle, BtnBing, BtnAI, BtnWrite };
        foreach (var btn in buttons)
        {
            var tag = btn.Tag?.ToString() ?? "";
            bool isActive = _isWriteMode
                ? tag == "Write"
                : !_isWriteMode && _currentEngine.StartsWith(tag, StringComparison.OrdinalIgnoreCase);

            btn.Background = isActive ? (tag == "Write" ? writeActiveBg : activeBg) : idleBg;
            btn.Foreground = isActive ? activeFg : idleFg;
        }

        RewriteBarBorder.Visibility = _isWriteMode ? Visibility.Visible : Visibility.Collapsed;
        LanguageControlsPanel.Visibility = (!_isWriteMode && !IsSecondLayerActive)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_isWriteMode)
        {
            var styleButtons = new[] { BtnStyleStandard, BtnStyleFormal, BtnStyleTechnical, BtnStyleCasual };
            foreach (var btn in styleButtons)
            {
                bool active = string.Equals(btn.Tag?.ToString(), _currentWriteStyle, StringComparison.OrdinalIgnoreCase);
                btn.Background = active ? writeActiveBg : idleBg;
                btn.Foreground = active ? activeFg : idleFg;
            }

            BtnToggleCleanView.Content = _showCleanWriteText
                ? LocalizationService.Get("popup.write.diff")
                : LocalizationService.Get("popup.write.clean");
            BtnToggleCleanView.Background = _showCleanWriteText
                ? (dark ? BrushFromRgb(51, 65, 85) : BrushFromRgb(226, 232, 240))
                : idleBg;
            BtnToggleCleanView.Foreground = _showCleanWriteText
                ? (dark ? BrushFromRgb(241, 245, 249) : BrushFromRgb(15, 23, 42))
                : idleFg;
        }
    }

    private void SetTargetLangCombo(string langCode)
    {
        SelectComboItemByTag(CmbTargetLang, langCode);
        SelectComboItemByTag(CmbLayer1TargetLang, langCode);
    }

    private void SetLayer2TargetLangCombo(string langCode) => SelectComboItemByTag(CmbLayer2TargetLang, langCode);

    private void SetWriteLangCombo(string langCode) => SelectComboItemByTag(CmbWriteLang, langCode);

    private void SelectComboItemByTag(System.Windows.Controls.ComboBox combo, string langCode)
    {
        _suppressComboEvent = true;
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), langCode, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                break;
            }
        }
        _suppressComboEvent = false;
    }

    private static string NormalizeEngineTag(string engineUsed)
    {
        if (string.IsNullOrWhiteSpace(engineUsed)) return "Google";
        if (engineUsed.StartsWith("Bing", StringComparison.OrdinalIgnoreCase)) return "Bing";
        if (engineUsed.StartsWith("AI", StringComparison.OrdinalIgnoreCase) ||
            engineUsed.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) ||
            engineUsed.StartsWith("OpenAI", StringComparison.OrdinalIgnoreCase))
            return "AI";
        return "Google";
    }

    private static SolidColorBrush BrushFromRgb(byte r, byte g, byte b) =>
        new(System.Windows.Media.Color.FromRgb(r, g, b));

    private void BtnToggleCleanView_Click(object sender, RoutedEventArgs e)
    {
        _showCleanWriteText = !_showCleanWriteText;
        UpdateModeUi();
        RenderResultBody();
    }

    private async void EngineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string engine)
            await SwitchEngineAsync(engine);
    }

    private async Task SwitchEngineAsync(string engine)
    {
        if (engine == "Write")
        {
            _isWriteMode = true;
            _showCleanWriteText = false;
            _activeLayer2Cts?.Cancel();
            _currentEngine = "Write";
            _currentWriteTargetLang = "auto";
            SetWriteLangCombo(_currentWriteTargetLang);
            UpdateModeUi();
            SetSecondLayerVisibility(false);
            await ExecuteRewriteAsync();
        }
        else
        {
            _isWriteMode = false;
            _currentEngine = engine;
            if (!string.IsNullOrWhiteSpace(_currentSourceText))
            {
                if (!_manualTargetLangOverride)
                {
                    _currentTargetLang = LanguageDetector.ResolveTargetLanguage(
                        _currentSourceText,
                        _settings.Current.PrimaryTargetLanguage,
                        _settings.Current.SecondaryTargetLanguage);
                    SetTargetLangCombo(_currentTargetLang);
                }
                if (!_manualLayer2LangOverride)
                {
                    _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
                        _currentSourceText,
                        _currentTargetLang,
                        _settings.Current.SecondLayerTargetLanguage);
                    SetLayer2TargetLangCombo(_currentLayer2TargetLang);
                }
            }
            UpdateModeUi();
            SetSecondLayerVisibility(IsSecondLayerActive);
            RenderResultBody();
            await ExecuteTranslationAsync();
        }
    }

    private async void WriteStyleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string styleKey)
        {
            _currentWriteStyle = styleKey;
            UpdateModeUi();
            await ExecuteRewriteAsync();
        }
    }

    private async void CmbWriteLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvent) return;
        if (CmbWriteLang.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            _currentWriteTargetLang = lang;
            if (_isWriteMode && !string.IsNullOrWhiteSpace(_currentSourceText))
                await ExecuteRewriteAsync();
        }
    }

    private async void CmbTargetLang_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await HandleLayer1TargetChangedAsync(CmbTargetLang);

    private async void CmbLayer1TargetLang_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await HandleLayer1TargetChangedAsync(CmbLayer1TargetLang);

    private async Task HandleLayer1TargetChangedAsync(System.Windows.Controls.ComboBox combo)
    {
        if (_suppressComboEvent) return;
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            _manualTargetLangOverride = true;
            _currentTargetLang = lang;
            SetTargetLangCombo(_currentTargetLang);
            if (!_manualLayer2LangOverride)
            {
                _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
                    _currentSourceText,
                    _currentTargetLang,
                    _settings.Current.SecondLayerTargetLanguage);
                SetLayer2TargetLangCombo(_currentLayer2TargetLang);
            }
            await ExecuteTranslationAsync();
        }
    }

    private async void CmbLayer2TargetLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvent) return;
        if (CmbLayer2TargetLang.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            _manualLayer2LangOverride = true;
            _currentLayer2TargetLang = lang;
            if (IsSecondLayerActive && !string.IsNullOrWhiteSpace(_currentSourceText))
                await ExecuteLayer2TranslationAsync();
        }
    }

    private async void BtnSwapLang_Click(object sender, RoutedEventArgs e)
    {
        _manualTargetLangOverride = true;
        _currentTargetLang = string.Equals(_currentTargetLang, _settings.Current.PrimaryTargetLanguage, StringComparison.OrdinalIgnoreCase)
            ? _settings.Current.SecondaryTargetLanguage
            : _settings.Current.PrimaryTargetLanguage;
        SetTargetLangCombo(_currentTargetLang);
        if (!_manualLayer2LangOverride)
        {
            _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
                _currentSourceText,
                _currentTargetLang,
                _settings.Current.SecondLayerTargetLanguage);
            SetLayer2TargetLangCombo(_currentLayer2TargetLang);
        }
        await ExecuteTranslationAsync();
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        BtnPin.Opacity = _isPinned ? 1.0 : 0.45;
        BtnPin.Background = _isPinned ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 37, 99, 235)) : System.Windows.Media.Brushes.Transparent;
    }

    private string GetLayer1CopyableText() =>
        _lastResultSuccess && !string.IsNullOrWhiteSpace(_lastCleanResultText)
            ? _lastCleanResultText
            : TxtResult.Text;

    private string GetLayer2CopyableText() =>
        _lastLayer2Success && !string.IsNullOrWhiteSpace(_lastCleanLayer2Text)
            ? _lastCleanLayer2Text
            : TxtResultLayer2.Text;

    private async Task CopyTextWithFeedbackAsync(System.Windows.Controls.Button btn, string text, string restoreGlyph)
    {
        if (string.IsNullOrWhiteSpace(text) || text.StartsWith("⚠"))
            return;

        await _clipboard.SetClipboardTextAsync(text);
        int seq = _copyFeedbackSeq.TryGetValue(btn, out int prev) ? prev + 1 : 1;
        _copyFeedbackSeq[btn] = seq;
        btn.Content = "✓";
        await Task.Delay(900);
        if (_copyFeedbackSeq.TryGetValue(btn, out int latest) && latest == seq)
            btn.Content = restoreGlyph;
    }

    private async Task ReplaceWithTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.StartsWith("⚠")) return;

        Hide();
        await Task.Delay(80);
        await _clipboard.ReplaceSelectionAsync(text);
    }

    private async void BtnCopy_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopy, GetLayer1CopyableText(), "⧉");

    private async void BtnCopyLayer1_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopyLayer1, GetLayer1CopyableText(), "⧉");

    private async void BtnCopyLayer2_Click(object sender, RoutedEventArgs e) =>
        await CopyTextWithFeedbackAsync(BtnCopyLayer2, GetLayer2CopyableText(), "⧉");

    private async void BtnCopyBoth_Click(object sender, RoutedEventArgs e)
    {
        string t1 = GetLayer1CopyableText();
        string t2 = GetLayer2CopyableText();
        bool ok1 = !string.IsNullOrWhiteSpace(t1) && !t1.StartsWith("⚠");
        bool ok2 = !string.IsNullOrWhiteSpace(t2) && !t2.StartsWith("⚠");

        string combined = (ok1, ok2) switch
        {
            (true, true) => $"{t1}{Environment.NewLine}{Environment.NewLine}{t2}",
            (true, false) => t1,
            (false, true) => t2,
            _ => string.Empty
        };

        await CopyTextWithFeedbackAsync(BtnCopyBoth, combined, "⧉2");
    }

    private async void BtnReplace_Click(object sender, RoutedEventArgs e) =>
        await ReplaceWithTextAsync(GetLayer1CopyableText());

    private async void BtnReplaceLayer1_Click(object sender, RoutedEventArgs e) =>
        await ReplaceWithTextAsync(GetLayer1CopyableText());

    private async void BtnReplaceLayer2_Click(object sender, RoutedEventArgs e) =>
        await ReplaceWithTextAsync(GetLayer2CopyableText());

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => HidePopup();

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        HidePopup();
        if (string.Equals(_settings.Current.CloseButtonAction, "ExitApp", StringComparison.OrdinalIgnoreCase))
            ExitAppRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnOpenApiSettings_Click(object sender, RoutedEventArgs e)
    {
        HidePopup();
        OpenApiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void HeaderBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _settings.Current.PopupWidth = ResponsiveTypography.DefaultPopupWidth;
            _settings.Current.PopupFontSize = ResponsiveTypography.DefaultBaseFontSize;
            _settings.Save(_settings.Current);
            ResetPopupDimensionsForNewContent();
            RepositionAfterContentUpdate();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _userDraggedWindow = true;
            DragMove();
        }
    }

    private void EnsureManualResizeMode()
    {
        var mon = MonitorDpiHelper.GetMonitorAtPhysicalPoint(_anchorPoint.X, _anchorPoint.Y);
        MaxWidth = Math.Max(480, (mon.WorkArea.Width / mon.DpiScale) * 0.90);
        MaxHeight = Math.Max(320, (mon.WorkArea.Height / mon.DpiScale) * 0.90);

        if (!_manuallyResizedHeight || SizeToContent != SizeToContent.Manual)
        {
            Height = Math.Max(MinHeight, ActualHeight);
            SizeToContent = SizeToContent.Manual;
            _manuallyResizedHeight = true;
        }
    }

    private void SourceResultSplitter_DragStarted(object sender, DragStartedEventArgs e)
    {
        EnsureManualResizeMode();
        _manuallyResizedSplitter = true;
        SourceRow.MaxHeight = double.PositiveInfinity;
        double curSourceH = Math.Max(SourceRow.MinHeight, SourcePreviewBorder.ActualHeight);
        SourceRow.Height = new GridLength(curSourceH, GridUnitType.Pixel);
    }

    private void Layer2Splitter_DragStarted(object sender, DragStartedEventArgs e)
    {
        EnsureManualResizeMode();
        _manuallyResizedSplitter = true;
        if (SourcePreviewBorder.Visibility == Visibility.Visible)
        {
            SourceRow.MaxHeight = double.PositiveInfinity;
            double curSourceH = Math.Max(SourceRow.MinHeight, SourcePreviewBorder.ActualHeight);
            SourceRow.Height = new GridLength(curSourceH, GridUnitType.Pixel);
        }
        double curLayer1H = Math.Max(ResultRow.MinHeight, ResultPanel.ActualHeight);
        ResultRow.Height = new GridLength(curLayer1H, GridUnitType.Pixel);
    }

    private void SourceResultSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        // Keep user-adjusted split height for the current popup without altering saved PopupWidth
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _manuallyResizedWidth = true;
        double nextW = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Width = nextW;
        ApplyResponsiveTypography();
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        EnsureManualResizeMode();
        double nextH = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
        Height = nextH;
    }

    private void ResizeCorner_DragDelta(object sender, DragDeltaEventArgs e)
    {
        EnsureManualResizeMode();
        _manuallyResizedWidth = true;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
        ApplyResponsiveTypography();
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_manuallyResizedWidth)
        {
            _settings.Current.PopupWidth = Math.Round(Width);
            _settings.Save(_settings.Current);
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            AdjustBaseFontSize(e.Delta > 0 ? 1.0 : -1.0);
            return;
        }

        if (!_settings.Current.EnableWheelZoomOnPopup || Keyboard.Modifiers != ModifierKeys.None)
            return;

        var origin = e.OriginalSource as DependencyObject;
        if (IsDescendantOf(origin, HeaderBorder))
        {
            e.Handled = true;
            ApplyTemporaryWheelZoom(e.Delta);
            return;
        }

        if (IsDescendantOf(origin, ResultPanel))
        {
            var sv = DiffScrollViewer.Visibility == Visibility.Visible
                ? DiffScrollViewer
                : FindVisualChild<ScrollViewer>(TxtResult);
            if (sv == null || sv.ScrollableHeight <= 0.5)
            {
                e.Handled = true;
                ApplyTemporaryWheelZoom(e.Delta);
            }
            return;
        }

        if (Layer2Panel.Visibility == Visibility.Visible && IsDescendantOf(origin, Layer2Panel))
        {
            var sv = FindVisualChild<ScrollViewer>(TxtResultLayer2);
            if (sv == null || sv.ScrollableHeight <= 0.5)
            {
                e.Handled = true;
                ApplyTemporaryWheelZoom(e.Delta);
            }
        }
    }

    private void ApplyTemporaryWheelZoom(int wheelDelta)
    {
        var mon = MonitorDpiHelper.GetMonitorAtPhysicalPoint(_anchorPoint.X, _anchorPoint.Y);
        double workW = mon.WorkArea.Width / mon.DpiScale;
        double maxZoomW = Math.Max(480, workW * 0.88);
        MaxWidth = maxZoomW;

        var (nextFont, nextWidth) = ResponsiveTypography.ComputeWheelZoomStep(
            _sessionFontSize,
            Width,
            wheelDelta,
            MinWidth,
            maxZoomW);

        _isTemporaryWheelZoomed = true;
        _sessionFontSize = nextFont;
        _manuallyResizedWidth = true;
        Width = nextWidth;

        ApplyResponsiveTypography();
        RepositionAfterContentUpdate();
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor))
                return true;

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                : (node is ContentElement ce ? ContentOperations.GetParent(ce) : LogicalTreeHelper.GetParent(node));
        }
        return false;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;
            var nested = FindVisualChild<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    private void AdjustBaseFontSize(double step)
    {
        _isTemporaryWheelZoomed = false;
        _settings.Current.PopupFontSize = Math.Clamp(
            Math.Round(_settings.Current.PopupFontSize + step, 1),
            11.0,
            26.0);
        _sessionFontSize = _settings.Current.PopupFontSize;
        ApplyResponsiveTypography();
        _settings.Save(_settings.Current);
    }

    private async void TxtSourcePreview_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                int caret = TxtSourcePreview.CaretIndex;
                TxtSourcePreview.Text = TxtSourcePreview.Text.Insert(caret, Environment.NewLine);
                TxtSourcePreview.CaretIndex = caret + Environment.NewLine.Length;
                return;
            }

            _currentSourceText = TxtSourcePreview.Text.Trim();
            if (string.IsNullOrWhiteSpace(_currentSourceText))
            {
                _activeCts?.Cancel();
                _activeLayer2Cts?.Cancel();
                ClearAllJapaneseAssistPanels();
                _lastCleanResultText = string.Empty;
                _lastResultSuccess = false;
                _lastCleanLayer2Text = string.Empty;
                _lastLayer2Success = false;
                TxtLoading.Visibility = Visibility.Collapsed;
                TxtLoadingLayer2.Visibility = Visibility.Collapsed;
                TxtResult.Text = LocalizationService.Get(_isWriteMode ? "popup.placeholder.rewrite" : "popup.placeholder.translate");
                TxtResultLayer2.Text = string.Empty;
                GlossaryItemsControl.ItemsSource = null;
                GlossaryStripBorder.Visibility = Visibility.Collapsed;
                BtnOpenApiSettings.Visibility = Visibility.Collapsed;
                RenderResultBody();
                return;
            }

            if (_isWriteMode)
            {
                await ExecuteRewriteAsync();
            }
            else
            {
                if (!_manualTargetLangOverride)
                {
                    _currentTargetLang = LanguageDetector.ResolveTargetLanguage(
                        _currentSourceText,
                        _settings.Current.PrimaryTargetLanguage,
                        _settings.Current.SecondaryTargetLanguage);
                    SetTargetLangCombo(_currentTargetLang);
                }
                if (!_manualLayer2LangOverride)
                {
                    _currentLayer2TargetLang = LanguageDetector.ResolveSecondTargetLanguage(
                        _currentSourceText,
                        _currentTargetLang,
                        _settings.Current.SecondLayerTargetLanguage);
                    SetLayer2TargetLangCombo(_currentLayer2TargetLang);
                }
                await ExecuteTranslationAsync();
            }
        }
    }

    private async void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            HidePopup();
            return;
        }

        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;

        if (!ctrl && alt && key == Key.P)
        {
            e.Handled = true;
            BtnPin_Click(this, new RoutedEventArgs());
            return;
        }

        if (ctrl && alt)
        {
            if (IsSecondLayerActive && key == Key.C)
            {
                e.Handled = true;
                await CopyTextWithFeedbackAsync(BtnCopyLayer2, GetLayer2CopyableText(), "⧉");
                return;
            }

            if (IsSecondLayerActive && key == Key.Enter)
            {
                e.Handled = true;
                await ReplaceWithTextAsync(GetLayer2CopyableText());
                return;
            }
        }

        if (ctrl && !alt)
        {
            if (key == Key.Enter)
            {
                e.Handled = true;
                await ReplaceWithTextAsync(GetLayer1CopyableText());
                return;
            }

            if (shift && key == Key.C)
            {
                e.Handled = true;
                await CopyTextWithFeedbackAsync(BtnCopy, GetLayer1CopyableText(), "⧉");
                return;
            }

            if (key == Key.D1) { e.Handled = true; await SwitchEngineAsync("Google"); return; }
            if (key == Key.D2) { e.Handled = true; await SwitchEngineAsync("Bing"); return; }
            if (key == Key.D3) { e.Handled = true; await SwitchEngineAsync("AI"); return; }
            if (key == Key.D4) { e.Handled = true; await SwitchEngineAsync("Write"); return; }

            if (key is Key.OemPlus or Key.Add)
            {
                e.Handled = true;
                AdjustBaseFontSize(1.0);
            }
            else if (key is Key.OemMinus or Key.Subtract)
            {
                e.Handled = true;
                AdjustBaseFontSize(-1.0);
            }
            else if (key is Key.D0 or Key.NumPad0)
            {
                e.Handled = true;
                _isTemporaryWheelZoomed = false;
                _settings.Current.PopupFontSize = ResponsiveTypography.DefaultBaseFontSize;
                _sessionFontSize = ResponsiveTypography.DefaultBaseFontSize;
                ApplyResponsiveTypography();
                _settings.Save(_settings.Current);
            }
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (!_isPinned && IsVisible)
            HidePopup();
    }

    public void HidePopup()
    {
        _activeCts?.Cancel();
        _activeLayer2Cts?.Cancel();
        ClearAllJapaneseAssistPanels();
        _isPinned = false;
        BtnPin.Opacity = 0.45;
        BtnPin.Background = System.Windows.Media.Brushes.Transparent;
        if (IsVisible) Hide();
        PopupHidden?.Invoke(this, EventArgs.Empty);
    }
}
