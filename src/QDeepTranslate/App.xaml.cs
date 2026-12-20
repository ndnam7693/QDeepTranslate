using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using QDeepTranslate.Native;
using QDeepTranslate.Services;
using QDeepTranslate.Services.Ocr;
using QDeepTranslate.UI;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;

namespace QDeepTranslate;

public partial class App : Wpf.Application
{
    private Mutex? _singleInstanceMutex;
    private Forms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _trayDrawingIcon;

    private SettingsService? _settings;
    private GlossaryService? _glossary;
    private TranslationOrchestrator? _orchestrator;
    private WindowsOcrService? _windowsOcr;
    private ClipboardCaptureService? _clipboard;
    private GlobalHookService? _hooks;

    private FloatingIconWindow? _floatingIcon;
    private TranslationPopupWindow? _popup;
    private SettingsWindow? _settingsWindow;
    private Forms.ToolStripMenuItem? _quickTranslateMenuItem;
    private Forms.ToolStripMenuItem? _mouseIconToggleItem;
    private Forms.ToolStripMenuItem? _secondLayerToggleItem;
    private Forms.ToolStripMenuItem? _ocrMenuItem;
    private Forms.ToolStripMenuItem? _writeMenuItem;
    private Forms.ToolStripMenuItem? _settingsMenuItem;
    private Forms.ToolStripMenuItem? _aboutMenuItem;
    private Forms.ToolStripMenuItem? _exitMenuItem;
    private CancellationTokenSource? _visionOcrCts;
    private bool _ocrActive;
    private bool _suppressTrayToggleEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--self-check", StringComparison.OrdinalIgnoreCase)))
        {
            int code = RunSelfCheck();
            Shutdown(code);
            return;
        }

        int qcIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--render-qc", StringComparison.OrdinalIgnoreCase));
        if (qcIdx >= 0)
        {
            string outDir = qcIdx + 1 < e.Args.Length && !e.Args[qcIdx + 1].StartsWith("--")
                ? e.Args[qcIdx + 1]
                : Path.Combine(AppContext.BaseDirectory, "qc_renders");
            double dpi = 300;
            int dpiIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--dpi", StringComparison.OrdinalIgnoreCase));
            if (dpiIdx >= 0 && dpiIdx + 1 < e.Args.Length && double.TryParse(e.Args[dpiIdx + 1], out double parsedDpi))
                dpi = parsedDpi;

            int code = UiQcRenderer.RenderAll(outDir, dpi);
            Shutdown(code);
            return;
        }

        _settings = new SettingsService();
        LocalizationService.ApplyLanguage(_settings.Current.UiLanguage);

        _singleInstanceMutex = new Mutex(true, @"Local\QDeepTranslate_SingleInstance_v1", out bool isNew);
        if (!isNew)
        {
            Wpf.MessageBox.Show(LocalizationService.Get("app.already_running"), Models.AppInfo.AppName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        _glossary = new GlossaryService(preferredFileName: _settings.Current.GlossaryFileName);
        _orchestrator = new TranslationOrchestrator(_settings, _glossary);
        _windowsOcr = new WindowsOcrService();
        _clipboard = new ClipboardCaptureService();

        _floatingIcon = new FloatingIconWindow();
        _floatingIcon.IconClicked += async (_, pt) => await HandleFloatingIconClickedAsync(pt);

        _popup = new TranslationPopupWindow(_orchestrator, _settings, _clipboard);
        _popup.OpenApiSettingsRequested += (_, _) => OpenSettings(initialTab: 1);
        _popup.ExitAppRequested += (_, _) => ExitApplication();
        _popup.PopupHidden += (_, _) => _visionOcrCts?.Cancel();

        _hooks = new GlobalHookService(Dispatcher, _settings.Current);
        _hooks.DoubleTapTriggered += async (_, _) => await HandleDoubleTapAsync();
        _hooks.TranslateHotkeyTriggered += async (_, _) => await HandleTranslateHotkeyAsync();
        _hooks.ReplaceHotkeyTriggered += async (_, _) => await HandleReplaceHotkeyAsync();
        _hooks.OcrHotkeyTriggered += async (_, _) => await HandleOcrAsync();
        _hooks.RewriteHotkeyTriggered += async (_, _) => await HandleRewriteHotkeyAsync();
        _hooks.MouseTextSelected += (_, pt) => HandleMouseSelected(pt);
        _hooks.MouseActivityOutside += (_, pt) =>
        {
            if (_floatingIcon != null && _floatingIcon.IsVisible && !_floatingIcon.ContainsPhysicalPoint(pt))
                _floatingIcon.HideIcon();
        };

        _settings.SettingsChanged += (_, updated) =>
        {
            _hooks?.UpdateSettings(updated);
            LocalizationService.ApplyLanguage(updated.UiLanguage);
            _suppressTrayToggleEvent = true;
            if (_mouseIconToggleItem != null)
                _mouseIconToggleItem.Checked = updated.EnableMouseSelectionIcon;
            if (_secondLayerToggleItem != null)
                _secondLayerToggleItem.Checked = updated.EnableSecondTranslationLayer;
            _suppressTrayToggleEvent = false;
            RefreshTrayLocalization();
            _popup?.RefreshFromSettings();
            if (_trayIcon != null)
                _trayIcon.Text = $"{Models.AppInfo.AppName} ({updated.DoubleTapHotkey})";
        };

        LocalizationService.LanguageChanged += (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.Invoke(RefreshTrayLocalization);
        };

        InitializeTrayIcon();
        _hooks.Start();

        _ = CheckForUpdatesSilentlyAsync();
    }

    private int RunSelfCheck()
    {
        try
        {
            var settings = new SettingsService();
            LocalizationService.ApplyLanguage(settings.Current.UiLanguage);
            using var glossary = new GlossaryService(preferredFileName: settings.Current.GlossaryFileName, watchForChanges: false);
            var ocr = new WindowsOcrService();
            var ocrLangs = ocr.GetAvailableLanguages();
            var monitors = MonitorDpiHelper.EnumerateMonitors();

            var summary =
                $"QDeepTranslate Self-Check OK\n" +
                $"PrimaryTrigger={settings.Current.DoubleTapHotkey} (Enabled={settings.Current.EnableDoubleCtrlC})\n" +
                $"RewriteHotkey={settings.Current.RewriteHotkey}\n" +
                $"GlossaryPath={glossary.ActiveFilePath} (Count={glossary.Count})\n" +
                $"WindowsOcrLangs={string.Join(",", ocrLangs)}\n" +
                $"Monitors={monitors.Count} ({string.Join("; ", monitors.Select(m => $"{m.Bounds.Width}x{m.Bounds.Height}@{m.DpiScale:0.##}x"))})";

            Console.WriteLine(summary);
            File.WriteAllText(Path.Combine(AppDataPaths.ResolveUserDataDirectory(), "_self_check.log"), summary);
            return glossary.Count > 0 && monitors.Count > 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Self-Check FAILED: {ex}");
            return 1;
        }
    }

    private void InitializeTrayIcon()
    {
        _trayDrawingIcon = CreateVectorTrayIcon();
        var menu = new Forms.ContextMenuStrip();

        _quickTranslateMenuItem = new Forms.ToolStripMenuItem();
        _quickTranslateMenuItem.Click += async (_, _) => await OpenManualTranslateAsync();

        _ocrMenuItem = new Forms.ToolStripMenuItem();
        _ocrMenuItem.Click += async (_, _) => await HandleOcrAsync();

        _writeMenuItem = new Forms.ToolStripMenuItem();
        _writeMenuItem.Click += async (_, _) => await HandleRewriteHotkeyAsync();

        _mouseIconToggleItem = new Forms.ToolStripMenuItem
        {
            Checked = _settings!.Current.EnableMouseSelectionIcon,
            CheckOnClick = true
        };
        _mouseIconToggleItem.CheckedChanged += (_, _) =>
        {
            if (_settings == null || _suppressTrayToggleEvent) return;
            _settings.Current.EnableMouseSelectionIcon = _mouseIconToggleItem.Checked;
            _settings.Save(_settings.Current);
        };

        _secondLayerToggleItem = new Forms.ToolStripMenuItem
        {
            Checked = _settings.Current.EnableSecondTranslationLayer,
            CheckOnClick = true
        };
        _secondLayerToggleItem.CheckedChanged += (_, _) =>
        {
            if (_settings == null || _suppressTrayToggleEvent) return;
            _settings.Current.EnableSecondTranslationLayer = _secondLayerToggleItem.Checked;
            _settings.Save(_settings.Current);
        };

        _settingsMenuItem = new Forms.ToolStripMenuItem();
        _settingsMenuItem.Click += (_, _) => OpenSettings();

        _aboutMenuItem = new Forms.ToolStripMenuItem();
        _aboutMenuItem.Click += (_, _) => OpenSettings(initialTab: 4);

        _exitMenuItem = new Forms.ToolStripMenuItem();
        _exitMenuItem.Click += (_, _) => ExitApplication();

        menu.Items.Add(_quickTranslateMenuItem);
        menu.Items.Add(_ocrMenuItem);
        menu.Items.Add(_writeMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_mouseIconToggleItem);
        menu.Items.Add(_secondLayerToggleItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_settingsMenuItem);
        menu.Items.Add(_aboutMenuItem);
        menu.Items.Add(_exitMenuItem);

        RefreshTrayLocalization();

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayDrawingIcon,
            Text = $"QDeepTranslate ({_settings.Current.DoubleTapHotkey})",
            Visible = true,
            ContextMenuStrip = menu
        };

        _trayIcon.DoubleClick += async (_, _) => await OpenManualTranslateAsync();
    }

    private void RefreshTrayLocalization()
    {
        if (_settings == null) return;

        if (_quickTranslateMenuItem != null)
            _quickTranslateMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.quick_translate"));
        if (_ocrMenuItem != null)
            _ocrMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Format("tray.ocr", _settings.Current.OcrHotkey));
        if (_writeMenuItem != null)
            _writeMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Format("tray.write", _settings.Current.RewriteHotkey));
        if (_mouseIconToggleItem != null)
            _mouseIconToggleItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.mouse_icon"));
        if (_secondLayerToggleItem != null)
            _secondLayerToggleItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.second_layer"));
        if (_settingsMenuItem != null)
            _settingsMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.settings"));
        if (_aboutMenuItem != null)
            _aboutMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.about"));
        if (_exitMenuItem != null)
            _exitMenuItem.Text = LocalizationService.EscapeWinFormsMnemonic(LocalizationService.Get("tray.exit"));
    }

    private void HandleMouseSelected(PhysicalPoint pt)
    {
        if (_ocrActive || _settings == null || _floatingIcon == null) return;
        if (_popup != null && _popup.IsVisible) return;

        bool dark = string.Equals(_settings.Current.Theme, "Dark", StringComparison.OrdinalIgnoreCase);
        _floatingIcon.ShowNearPoint(pt, _settings.Current.MouseIconAutoHideMs, dark);
    }

    private async Task HandleFloatingIconClickedAsync(PhysicalPoint anchorPt)
    {
        if (_clipboard == null || _popup == null) return;
        string? text = await _clipboard.CaptureSelectionAsync();
        if (string.IsNullOrWhiteSpace(text)) return;
        await _popup.ShowAndTranslateAsync(text, anchorPt);
    }

    private async Task HandleDoubleTapAsync()
    {
        if (_clipboard == null || _popup == null || _floatingIcon == null) return;
        _floatingIcon.HideIcon();

        var pt = MonitorDpiHelper.GetCursorPhysicalPosition();
        string? text = await _clipboard.ReadCurrentClipboardTextAsync(initialWaitMs: 35);
        if (string.IsNullOrWhiteSpace(text)) return;

        await _popup.ShowAndTranslateAsync(text, pt);
    }

    private async Task HandleTranslateHotkeyAsync()
    {
        if (_clipboard == null || _popup == null || _floatingIcon == null) return;
        _floatingIcon.HideIcon();

        var pt = MonitorDpiHelper.GetCursorPhysicalPosition();
        string? text = await _clipboard.CaptureSelectionAsync();
        if (string.IsNullOrWhiteSpace(text)) return;

        await _popup.ShowAndTranslateAsync(text, pt);
    }

    private async Task HandleRewriteHotkeyAsync()
    {
        if (_clipboard == null || _popup == null || _floatingIcon == null) return;
        _floatingIcon.HideIcon();

        var pt = MonitorDpiHelper.GetCursorPhysicalPosition();
        string? text = await _clipboard.CaptureSelectionAsync();
        await _popup.ShowAndRewriteAsync(text ?? string.Empty, pt, focusInput: string.IsNullOrWhiteSpace(text));
    }

    private async Task HandleReplaceHotkeyAsync()
    {
        if (_clipboard == null || _orchestrator == null || _floatingIcon == null) return;
        _floatingIcon.HideIcon();

        string? text = await _clipboard.CaptureSelectionAsync();
        if (string.IsNullOrWhiteSpace(text)) return;

        var res = await _orchestrator.TranslateAsync(text);
        if (res.Success && !string.IsNullOrWhiteSpace(res.TranslatedText))
        {
            await _clipboard.ReplaceSelectionAsync(res.TranslatedText);
        }
        else if (_popup != null)
        {
            var pt = MonitorDpiHelper.GetCursorPhysicalPosition();
            _popup.ShowPrecomputedResult(text, res, pt);
        }
    }

    private async Task HandleOcrAsync()
    {
        if (_ocrActive || _settings == null || _windowsOcr == null || _orchestrator == null || _popup == null)
            return;

        _ocrActive = true;
        _floatingIcon?.HideIcon();

        try
        {
            string defaultMode = _settings.Current.DefaultOcrMode == "AiVision"
                ? "AiVision"
                : _settings.Current.WindowsOcrLanguage switch
                {
                    "en-US" => "WinEn",
                    "ja" => "WinJa",
                    _ => "WinAuto"
                };

            var outcome = await OcrSnipCoordinator.CaptureAndSelectAsync(defaultMode);
            if (outcome.Cancelled || outcome.CroppedBitmap == null)
                return;

            using var bmp = outcome.CroppedBitmap;

            if (outcome.Mode == "AiVision")
            {
                await RunAiVisionOcrAsync(bmp, outcome.AnchorPoint);
                return;
            }

            string ocrLang = outcome.Mode switch
            {
                "WinEn" => "en-US",
                "WinJa" => "ja",
                _ => "auto"
            };

            var ocrRes = await _windowsOcr.RecognizeAsync(bmp, ocrLang);

            // Smart auto-upgrade: when WinAuto hits garbled Vietnamese/mixed text and AI is configured, use AI Vision OCR
            if (outcome.Mode == "WinAuto" &&
                _orchestrator.AiEngine.IsConfigured() &&
                (!ocrRes.Success || string.IsNullOrWhiteSpace(ocrRes.Text) || WindowsOcrService.LooksLikeGarbledVietnamese(ocrRes.Text)))
            {
                await RunAiVisionOcrAsync(bmp, outcome.AnchorPoint);
                return;
            }

            if (!ocrRes.Success || string.IsNullOrWhiteSpace(ocrRes.Text))
            {
                string msg = ocrRes.ErrorMessage ?? LocalizationService.Get("ocr.empty_result");
                _popup.ShowPrecomputedResult(
                    "[OCR]",
                    new Models.TranslationResult { Success = false, ErrorMessage = msg, EngineUsed = "OCR" },
                    outcome.AnchorPoint);
                return;
            }

            await _popup.ShowAndTranslateAsync(ocrRes.Text, outcome.AnchorPoint);
        }
        finally
        {
            _ocrActive = false;
        }
    }

    private async Task RunAiVisionOcrAsync(Drawing.Bitmap bmp, PhysicalPoint anchorPoint)
    {
        if (_orchestrator == null || _popup == null) return;
        _visionOcrCts?.Cancel();
        _visionOcrCts?.Dispose();
        _visionOcrCts = new CancellationTokenSource();
        var ct = _visionOcrCts.Token;

        byte[] pngBytes = ScreenCaptureService.BitmapToPngBytes(bmp);
        _popup.ShowLoadingState("[AI Vision OCR]", LocalizationService.Get("ocr.vision_loading"), anchorPoint);

        try
        {
            var aiResult = await _orchestrator.TranslateImageWithAiAsync(pngBytes, ct: ct);
            if (!ct.IsCancellationRequested)
                _popup.ShowPrecomputedResult(aiResult.ExtractedSourceText ?? "[AI Vision OCR]", aiResult, anchorPoint);
        }
        catch (OperationCanceledException)
        {
            // Popup was closed mid-OCR; do not reopen
        }
    }

    private async Task OpenManualTranslateAsync()
    {
        if (_popup == null) return;
        var pt = MonitorDpiHelper.GetCursorPhysicalPosition();
        await _popup.ShowAndTranslateAsync(string.Empty, pt, focusInput: true);
    }

    private void OpenSettings(int? initialTab = null)
    {
        if (_settings == null || _glossary == null || _windowsOcr == null) return;

        if (_settingsWindow != null && _settingsWindow.IsVisible)
        {
            if (initialTab.HasValue) _settingsWindow.SelectTab(initialTab.Value);
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings, _glossary, _windowsOcr);
        if (_hooks != null) _hooks.SuspendHotkeys = true;
        _settingsWindow.ExitForUpdateRequested += (_, _) => ExitApplication();
        _settingsWindow.Closed += (_, _) =>
        {
            if (_hooks != null) _hooks.SuspendHotkeys = false;
            _settingsWindow = null;
        };
        if (initialTab.HasValue) _settingsWindow.SelectTab(initialTab.Value);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private async Task CheckForUpdatesSilentlyAsync()
    {
        if (_settings == null || !_settings.Current.AutoCheckUpdates) return;
        string repo = UpdateService.ResolveEffectiveRepo(_settings.Current.UpdateGitHubRepo);
        if (string.IsNullOrWhiteSpace(repo)) return;

        try
        {
            await Task.Delay(5000);
            var res = await UpdateService.CheckForUpdatesAsync(repo);
            if (res.Success && res.HasUpdate)
            {
                _trayIcon?.ShowBalloonTip(
                    4000,
                    LocalizationService.Get("app.update_balloon_title"),
                    LocalizationService.Format("app.update_balloon_body", res.LatestVersion),
                    Forms.ToolTipIcon.Info);
            }
        }
        catch { }
    }

    private void ExitApplication()
    {
        _hooks?.Dispose();
        _glossary?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _trayDrawingIcon?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }

    private static Drawing.Icon CreateVectorTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Drawing.Color.Transparent);

        using var bgBrush = new SolidBrush(Drawing.Color.FromArgb(37, 99, 235));
        using var path = new GraphicsPath();
        int r = 7;
        path.AddArc(1, 1, r * 2, r * 2, 180, 90);
        path.AddArc(30 - r * 2, 1, r * 2, r * 2, 270, 90);
        path.AddArc(30 - r * 2, 30 - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(1, 30 - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        g.FillPath(bgBrush, path);

        using var pen = new Pen(Drawing.Color.White, 3.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawEllipse(pen, 8, 7, 14, 14);
        g.DrawLine(pen, 19, 18, 24, 24);

        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
