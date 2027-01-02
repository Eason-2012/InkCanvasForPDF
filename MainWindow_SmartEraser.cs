using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;

namespace InkCanvasForPDF;

/// <summary>PDF 批注·智能擦（速度橡皮）：接管智能擦模式下的鼠标/手写笔/触摸输入，
/// 按当前速度动态直径手动调用 StrokeCollection.Erase（原生 EraseByPoint 落笔锁定 EraserShape 无法变速）。</summary>
public partial class MainWindow
{
    private SmartEraserSession? _smartEraserSession;
    private InkCanvas? _smartEraserCanvas;
    private int? _smartEraserTouchId;
    private bool _smartEraserPointerIsTouch;
    private double _smartEraserScreenDiameter;      // 0=未在智能擦；>0 时光标覆盖直径（屏幕 DIP）
    private long _smartEraserCursorTick;
    private double _smartEraserCursorShownWidth;
    private DispatcherTimer? _smartEraserTimer;

    private MouseEventHandler? _pageSmartMouseMoveHandler;
    private StylusEventHandler? _pageSmartStylusMoveHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchDownHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchMoveHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchUpHandler;

    private bool IsSmartEraserActive
        => _viewModel.InkTool.ActiveTool == InkToolMode.Eraser && _viewModel.InkTool.EraserMode == 0;

    private void InitSmartEraserHandlers()
    {
        _pageSmartMouseMoveHandler = PageCanvas_SmartMouseMove;
        _pageSmartStylusMoveHandler = PageCanvas_SmartStylusMove;
        _pageSmartTouchDownHandler = PageCanvas_SmartTouchDown;
        _pageSmartTouchMoveHandler = PageCanvas_SmartTouchMove;
        _pageSmartTouchUpHandler = PageCanvas_SmartTouchUp;
    }

    private void AttachSmartEraserHandlers(InkCanvas canvas)
    {
        if (_pageSmartMouseMoveHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewMouseMoveEvent, _pageSmartMouseMoveHandler);
            canvas.AddHandler(UIElement.PreviewMouseMoveEvent, _pageSmartMouseMoveHandler, true);
        }
        if (_pageSmartStylusMoveHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewStylusMoveEvent, _pageSmartStylusMoveHandler);
            canvas.AddHandler(UIElement.PreviewStylusMoveEvent, _pageSmartStylusMoveHandler, true);
        }
        if (_pageSmartTouchDownHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewTouchDownEvent, _pageSmartTouchDownHandler);
            canvas.AddHandler(UIElement.PreviewTouchDownEvent, _pageSmartTouchDownHandler, true);
        }
        if (_pageSmartTouchMoveHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewTouchMoveEvent, _pageSmartTouchMoveHandler);
            canvas.AddHandler(UIElement.PreviewTouchMoveEvent, _pageSmartTouchMoveHandler, true);
        }
        if (_pageSmartTouchUpHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewTouchUpEvent, _pageSmartTouchUpHandler);
            canvas.AddHandler(UIElement.PreviewTouchUpEvent, _pageSmartTouchUpHandler, true);
        }
    }

    private void DetachSmartEraserHandlers(InkCanvas canvas)
    {
        if (_pageSmartMouseMoveHandler != null)
            canvas.RemoveHandler(UIElement.PreviewMouseMoveEvent, _pageSmartMouseMoveHandler);
        if (_pageSmartStylusMoveHandler != null)
            canvas.RemoveHandler(UIElement.PreviewStylusMoveEvent, _pageSmartStylusMoveHandler);
        if (_pageSmartTouchDownHandler != null)
            canvas.RemoveHandler(UIElement.PreviewTouchDownEvent, _pageSmartTouchDownHandler);
        if (_pageSmartTouchMoveHandler != null)
            canvas.RemoveHandler(UIElement.PreviewTouchMoveEvent, _pageSmartTouchMoveHandler);
        if (_pageSmartTouchUpHandler != null)
            canvas.RemoveHandler(UIElement.PreviewTouchUpEvent, _pageSmartTouchUpHandler);
    }

    /// <summary>开始一次智能擦会话（x/y 为画布坐标）。</summary>
    private void StartSmartEraser(InkCanvas canvas, Point point, bool isTouch)
    {
        if (!IsSmartEraserActive || _inkGestureSuppressed || _palmEraseCanvases.Contains(canvas))
            return;
        EndSmartEraser();
        double baseDip = Math.Max(1.0, _viewModel.InkTool.EraserSize);
        int sensitivity = Math.Clamp(_viewModel.Settings.EraserSensitivitySetting, 0, 2);
        var session = new SmartEraserSession(canvas, _viewModel.DisplayScale);
        double now = SmartEraserClock.NowSeconds;
        double diameter = session.Start(point, now, baseDip, sensitivity);
        _smartEraserSession = session;
        _smartEraserCanvas = canvas;
        _smartEraserPointerIsTouch = isTouch;
        _smartEraserTouchId = null;
        _smartEraserScreenDiameter = diameter;
        _smartEraserCursorShownWidth = diameter;
        _smartEraserCursorTick = Environment.TickCount64;
        UpdateInkCursor();
        EnsureSmartEraserTimer();
        _smartEraserTimer!.Start();
        ConsoleLog.Write("智能擦", $"开始: 基础={baseDip:0.#}, 初始={diameter:0.#}, 灵敏度={sensitivity}, 触摸={isTouch}");
    }

    private void MoveSmartEraser(InkCanvas canvas, Point point)
    {
        if (_smartEraserSession == null || !ReferenceEquals(_smartEraserCanvas, canvas) || _inkGestureSuppressed)
            return;
        double diameter = _smartEraserSession.Move(point, SmartEraserClock.NowSeconds);
        UpdateSmartEraserCursor(diameter);
    }

    private void UpdateSmartEraserCursor(double diameterDip)
    {
        _smartEraserScreenDiameter = diameterDip;
        long now = Environment.TickCount64;
        if (Math.Abs(diameterDip - _smartEraserCursorShownWidth) < 1.0)
            return;
        if (now - _smartEraserCursorTick < 33)
            return;
        _smartEraserCursorTick = now;
        _smartEraserCursorShownWidth = diameterDip;
        UpdateInkCursor();
    }

    private void EnsureSmartEraserTimer()
    {
        if (_smartEraserTimer != null)
            return;
        _smartEraserTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _smartEraserTimer.Tick += SmartEraserTimer_Tick;
    }

    private void SmartEraserTimer_Tick(object? sender, EventArgs e)
    {
        if (_smartEraserSession == null)
        {
            _smartEraserTimer?.Stop();
            return;
        }
        double diameter = _smartEraserSession.Advance(SmartEraserClock.NowSeconds);
        UpdateSmartEraserCursor(diameter);
    }

    /// <summary>结束当前智能擦会话（幂等）：停止定时器、释放捕获、恢复基础光标。</summary>
    private void EndSmartEraser()
    {
        if (_smartEraserSession == null)
            return;
        var session = _smartEraserSession;
        _smartEraserSession = null;
        _smartEraserCanvas = null;
        _smartEraserTouchId = null;
        _smartEraserPointerIsTouch = false;
        _smartEraserScreenDiameter = 0;
        _smartEraserCursorShownWidth = 0;
        _smartEraserTimer?.Stop();
        session.End();
        try
        {
            if (session.Canvas.IsMouseCaptured)
                session.Canvas.ReleaseMouseCapture();
            if (session.Canvas.IsStylusCaptured)
                session.Canvas.ReleaseStylusCapture();
        }
        catch { }
        UpdateInkCursor();
        ConsoleLog.Write("智能擦", "结束");
    }

    /// <summary>触摸抬起兜底：设备号匹配时结束会话并提交擦除批次。</summary>
    internal void EndSmartEraserTouchIfMatch(int deviceId)
    {
        if (_smartEraserSession != null && _smartEraserPointerIsTouch && _smartEraserTouchId == deviceId)
        {
            EndSmartEraser();
            ScheduleEraserBatchFlush();
        }
    }

    private void PageCanvas_SmartMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not InkCanvas canvas || _smartEraserSession == null)
            return;
        if (_smartEraserPointerIsTouch || !ReferenceEquals(_smartEraserCanvas, canvas) || e.StylusDevice != null)
            return;
        MoveSmartEraser(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_SmartStylusMove(object? sender, StylusEventArgs e)
    {
        if (sender is not InkCanvas canvas || _smartEraserSession == null)
            return;
        if (_smartEraserPointerIsTouch || !ReferenceEquals(_smartEraserCanvas, canvas))
            return;
        if (e.StylusDevice == null || e.StylusDevice.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        MoveSmartEraser(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_SmartTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas)
            return;
        if (!IsSmartEraserActive || _inkGestureSuppressed || _palmEraseCanvases.Contains(canvas))
            return;
        if (_smartEraserSession != null || _pdfActiveTouchIds.Count > 1)
            return;
        if (e.TouchDevice == null)
            return;
        Point pt = e.GetTouchPoint(canvas).Position;
        StartSmartEraser(canvas, pt, isTouch: true);
        if (_smartEraserSession != null)
            _smartEraserTouchId = e.TouchDevice.Id;
    }

    private void PageCanvas_SmartTouchMove(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas || _smartEraserSession == null)
            return;
        if (!_smartEraserPointerIsTouch || !ReferenceEquals(_smartEraserCanvas, canvas) || _inkGestureSuppressed)
            return;
        if (_smartEraserTouchId != e.TouchDevice?.Id)
            return;
        MoveSmartEraser(canvas, e.GetTouchPoint(canvas).Position);
    }

    private void PageCanvas_SmartTouchUp(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas || _smartEraserSession == null)
            return;
        if (!_smartEraserPointerIsTouch || !ReferenceEquals(_smartEraserCanvas, canvas))
            return;
        if (_smartEraserTouchId != e.TouchDevice?.Id)
            return;
        EndSmartEraser();
        ScheduleEraserBatchFlush();
    }
}
