using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QDeepTranslate.Native;
using QDeepTranslate.Services.Ocr;
using Drawing = System.Drawing;

namespace QDeepTranslate.UI;

public sealed record OcrSnipOutcome(
    bool Cancelled,
    Drawing.Bitmap? CroppedBitmap,
    string Mode,
    PhysicalPoint AnchorPoint);

public partial class OcrSnipOverlayWindow : Window
{
    private readonly MonitorDescriptor _monitor;
    private readonly Drawing.Bitmap _physicalScreenshot;
    private readonly Action<string> _onModeChanged;
    private readonly Action<OcrSnipOverlayWindow, Drawing.Rectangle, PhysicalPoint> _onSnipCompleted;
    private readonly Action _onCancelled;

    private bool _isDragging;
    private System.Windows.Point _startDip;

    public OcrSnipOverlayWindow(
        MonitorDescriptor monitor,
        Drawing.Bitmap physicalScreenshot,
        string initialMode,
        bool showToolbar,
        Action<string> onModeChanged,
        Action<OcrSnipOverlayWindow, Drawing.Rectangle, PhysicalPoint> onSnipCompleted,
        Action onCancelled)
    {
        InitializeComponent();
        _monitor = monitor;
        _physicalScreenshot = physicalScreenshot;
        _onModeChanged = onModeChanged;
        _onSnipCompleted = onSnipCompleted;
        _onCancelled = onCancelled;

        ScreenshotImage.Source = ScreenCaptureService.BitmapToWpfImage(physicalScreenshot);
        ModeToolbar.Visibility = showToolbar ? Visibility.Visible : Visibility.Collapsed;
        HighlightModeButton(initialMode);
    }

    public void ShowOnMonitor()
    {
        Left = _monitor.Bounds.Left;
        Top = _monitor.Bounds.Top;
        Show();
        MonitorDpiHelper.PositionWindowOnPhysicalBounds(this, _monitor.Bounds);
        if (ModeToolbar.Visibility == Visibility.Visible)
            Activate();
    }

    public void HighlightModeButton(string mode)
    {
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235));
        var idleBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59));
        var fg = System.Windows.Media.Brushes.White;

        foreach (var btn in new[] { BtnWinAuto, BtnWinEn, BtnWinJa, BtnAiVision })
        {
            bool active = string.Equals(btn.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : idleBg;
            btn.Foreground = fg;
            btn.BorderThickness = new Thickness(0);
        }
    }

    private void ModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string mode)
            _onModeChanged(mode);
    }

    private void OverlayCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _startDip = e.GetPosition(OverlayCanvas);
        OverlayCanvas.CaptureMouse();

        Canvas.SetLeft(SelectionBox, _startDip.X);
        Canvas.SetTop(SelectionBox, _startDip.Y);
        SelectionBox.Width = 0;
        SelectionBox.Height = 0;
        SelectionBox.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
    }

    private void OverlayCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;
        var current = e.GetPosition(OverlayCanvas);

        double x = Math.Min(_startDip.X, current.X);
        double y = Math.Min(_startDip.Y, current.Y);
        double w = Math.Abs(current.X - _startDip.X);
        double h = Math.Abs(current.Y - _startDip.Y);

        Canvas.SetLeft(SelectionBox, x);
        Canvas.SetTop(SelectionBox, y);
        SelectionBox.Width = w;
        SelectionBox.Height = h;

        var dpi = VisualTreeHelper.GetDpi(this);
        int pxW = (int)Math.Round(w * dpi.DpiScaleX);
        int pxH = (int)Math.Round(h * dpi.DpiScaleY);
        TxtSize.Text = $"{pxW} × {pxH} px";

        Canvas.SetLeft(SizeBadge, x);
        Canvas.SetTop(SizeBadge, Math.Max(4, y - 24));
    }

    private void OverlayCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        OverlayCanvas.ReleaseMouseCapture();

        var endDip = e.GetPosition(OverlayCanvas);
        double xDip = Math.Min(_startDip.X, endDip.X);
        double yDip = Math.Min(_startDip.Y, endDip.Y);
        double wDip = Math.Abs(endDip.X - _startDip.X);
        double hDip = Math.Abs(endDip.Y - _startDip.Y);

        var dpi = VisualTreeHelper.GetDpi(this);
        int pxX = (int)Math.Round(xDip * dpi.DpiScaleX);
        int pxY = (int)Math.Round(yDip * dpi.DpiScaleY);
        int pxW = (int)Math.Round(wDip * dpi.DpiScaleX);
        int pxH = (int)Math.Round(hDip * dpi.DpiScaleY);

        if (pxW < 8 || pxH < 8)
        {
            _onCancelled();
            return;
        }

        var cropRect = new Drawing.Rectangle(pxX, pxY, pxW, pxH);
        var anchor = new PhysicalPoint(_monitor.Bounds.Left + pxX + pxW, _monitor.Bounds.Top + pxY + pxH);
        _onSnipCompleted(this, cropRect, anchor);
    }

    public Drawing.Bitmap CropFromMonitor(Drawing.Rectangle rect) =>
        ScreenCaptureService.CropPhysical(_physicalScreenshot, rect);

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            _onCancelled();
    }

    private void OverlayCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _onCancelled();
    }

    protected override void OnClosed(EventArgs e)
    {
        _onCancelled();
        _physicalScreenshot.Dispose();
        base.OnClosed(e);
    }
}

public static class OcrSnipCoordinator
{
    public static Task<OcrSnipOutcome> CaptureAndSelectAsync(string defaultMode)
    {
        var tcs = new TaskCompletionSource<OcrSnipOutcome>();
        string currentMode = defaultMode;
        var windows = new List<OcrSnipOverlayWindow>();
        bool finished = false;

        var cursor = MonitorDpiHelper.GetCursorPhysicalPosition();
        var monitors = MonitorDpiHelper.EnumerateMonitors();

        void CloseAll()
        {
            foreach (var w in windows)
            {
                try { w.Close(); } catch { }
            }
        }

        void OnModeChanged(string mode)
        {
            currentMode = mode;
            foreach (var w in windows)
                w.HighlightModeButton(mode);
        }

        void OnCancelled()
        {
            if (finished) return;
            finished = true;
            CloseAll();
            tcs.TrySetResult(new OcrSnipOutcome(true, null, currentMode, cursor));
        }

        void OnCompleted(OcrSnipOverlayWindow sourceWindow, Drawing.Rectangle rect, PhysicalPoint anchor)
        {
            if (finished) return;
            finished = true;
            var cropped = sourceWindow.CropFromMonitor(rect);
            CloseAll();
            tcs.TrySetResult(new OcrSnipOutcome(false, cropped, currentMode, anchor));
        }

        bool toolbarAssigned = false;
        foreach (var mon in monitors)
        {
            var bmp = ScreenCaptureService.CaptureMonitorPhysical(mon.Bounds);
            bool isToolbarHost = !toolbarAssigned &&
                cursor.X >= mon.Bounds.Left && cursor.X < mon.Bounds.Right &&
                cursor.Y >= mon.Bounds.Top && cursor.Y < mon.Bounds.Bottom;

            if (isToolbarHost) toolbarAssigned = true;

            var win = new OcrSnipOverlayWindow(
                mon,
                bmp,
                currentMode,
                showToolbar: isToolbarHost,
                OnModeChanged,
                OnCompleted,
                OnCancelled);
            windows.Add(win);
        }

        if (!toolbarAssigned && windows.Count > 0)
        {
            // Fallback show toolbar on first window if cursor fell outside enumerated bounds
            windows[0].ModeToolbar.Visibility = Visibility.Visible;
        }

        foreach (var win in windows)
            win.ShowOnMonitor();

        return tcs.Task;
    }
}
