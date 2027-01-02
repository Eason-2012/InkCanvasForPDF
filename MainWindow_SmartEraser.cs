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
    private double _smartEraserScreenDiameter;      // 0=未在智能擦；>0 时视觉对象使用的当前直径（屏幕 DIP）
    private DispatcherTimer? _smartEraserTimer;

    private MouseEventHandler? _pageSmartMouseMoveHandler;
    private StylusEventHandler? _pageSmartStylusMoveHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchDownHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchMoveHandler;
    private EventHandler<TouchEventArgs>? _pageSmartTouchUpHandler;

    private bool IsSmartEraserActive
        => _viewModel.InkTool.ActiveTool == InkToolMode.Eraser && _viewModel.InkTool.EraserMode == 0
           && !IsMultiFingerManualEraser;   // 多指书写 + 橡皮由多设备手动引擎接管，不走单会话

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

    /// <summary>开始一次智能擦会话（point 为画布坐标）。</summary>
    private void StartSmartEraser(InkCanvas canvas, Point point, EraserPointerKind pointerKind)
    {
        if (!IsSmartEraserActive || _inkGestureSuppressed || _palmEraseCanvases.Contains(canvas))
            return;
        EndSmartEraser();
        CancelEraserVisualReturn();
        _eraserVisualPointerKind = pointerKind;
        bool isTouch = pointerKind == EraserPointerKind.Touch;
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
        ShowEraserVisual(canvas, point, diameter);
        EnsureSmartEraserTimer();
        _smartEraserTimer!.Start();
        ConsoleLog.Write("智能擦", $"开始: 基础={baseDip:0.#}, 初始={diameter:0.#}, 灵敏度={sensitivity}, 触摸={isTouch}");
    }

    private void MoveSmartEraser(InkCanvas canvas, Point point)
    {
        if (_smartEraserSession == null || !ReferenceEquals(_smartEraserCanvas, canvas) || _inkGestureSuppressed)
            return;
        double diameter = _smartEraserSession.Move(point, SmartEraserClock.NowSeconds);
        _smartEraserScreenDiameter = diameter;
        ShowEraserVisual(canvas, point, diameter);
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
            if (AdvanceEraserVisualReturn())
                return;   // 松手缩回动画进行中，保持定时器
            _smartEraserTimer?.Stop();
            return;
        }
        double diameter = _smartEraserSession.Advance(SmartEraserClock.NowSeconds);
        _smartEraserScreenDiameter = diameter;
        RefreshEraserVisual();   // 仅刷新当前视觉对象的变换矩阵，不重建位图
    }

    /// <summary>结束当前智能擦会话（幂等）：释放捕获；鼠标/笔松手后保留当前直径并平滑缩回基础粗细，触摸隐藏。</summary>
    private void EndSmartEraser()
    {
        if (_smartEraserSession == null)
            return;
        var session = _smartEraserSession;
        var pointerKind = _eraserVisualPointerKind;
        double releaseDiameter = _smartEraserScreenDiameter > 0 ? _smartEraserScreenDiameter : session.DiameterDip;
        _smartEraserSession = null;
        _smartEraserCanvas = null;
        _smartEraserTouchId = null;
        _smartEraserPointerIsTouch = false;
        _smartEraserScreenDiameter = 0;
        session.End();
        try
        {
            if (session.Canvas.IsMouseCaptured)
                session.Canvas.ReleaseMouseCapture();
            if (session.Canvas.IsStylusCaptured)
                session.Canvas.ReleaseStylusCapture();
        }
        catch { }
        if (pointerKind == EraserPointerKind.Touch)
        {
            CancelEraserVisualReturn();
            _eraserVisualPointerKind = EraserPointerKind.None;
            _eraserVisualTouchId = null;
            HideEraserVisual();
            _smartEraserTimer?.Stop();
        }
        else if (pointerKind is EraserPointerKind.Mouse or EraserPointerKind.Pen)
        {
            BeginEraserVisualReturn(releaseDiameter);
            if (_eraserVisualReturning)
            {
                EnsureSmartEraserTimer();
                _smartEraserTimer!.Start();
            }
            else
            {
                _smartEraserTimer?.Stop();
            }
            RefreshEraserVisual();   // 回弹中显示过渡直径；已到基础则直接显示基础
        }
        else
        {
            CancelEraserVisualReturn();
            HideEraserVisual();
            _smartEraserTimer?.Stop();
        }
        ConsoleLog.Write("智能擦", "结束");
    }

    /// <summary>触摸抬起兜底：设备号匹配时结束会话/隐藏视觉并提交擦除批次。</summary>
    internal void EndSmartEraserTouchIfMatch(int deviceId)
    {
        if (_smartEraserSession != null && _smartEraserPointerIsTouch && _smartEraserTouchId == deviceId)
        {
            EndSmartEraser();
            ScheduleEraserBatchFlush();
        }
        if (_eraserVisualTouchId == deviceId)
        {
            _eraserVisualTouchId = null;
            if (_eraserVisualPointerKind == EraserPointerKind.Touch && _palmVisualDevices.Count == 0)
            {
                _eraserVisualPointerKind = EraserPointerKind.None;
                CancelEraserVisualReturn();
                HideEraserVisual();
            }
        }
    }

    private void PageCanvas_SmartMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not InkCanvas canvas)
            return;
        // 多指书写 + 橡皮：鼠标设备的手动擦除会话
        if (_multiEraserDevices.TryGetValue(MouseMultiEraserDeviceId, out var mouseDev))
        {
            if (e.StylusDevice == null && ReferenceEquals(mouseDev.Canvas, canvas))
                MoveMultiEraserDevice(MouseMultiEraserDeviceId, e.GetPosition(canvas));
            return;
        }
        if (_smartEraserSession == null)
            return;
        if (_smartEraserPointerIsTouch || !ReferenceEquals(_smartEraserCanvas, canvas) || e.StylusDevice != null)
            return;
        MoveSmartEraser(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_SmartStylusMove(object? sender, StylusEventArgs e)
    {
        if (sender is not InkCanvas canvas)
            return;
        if (e.StylusDevice == null || e.StylusDevice.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        Point pos = e.GetPosition(canvas);
        // 多指书写 + 橡皮：手写笔设备的手动擦除会话（可与手掌擦并存，放在手掌 guard 之前）
        if (_multiEraserDevices.ContainsKey(e.StylusDevice.Id))
        {
            MoveMultiEraserDevice(e.StylusDevice.Id, pos);
            return;
        }
        if (_palmEraseCanvases.Count > 0)
            return;
        if (_smartEraserSession != null && !_smartEraserPointerIsTouch
            && ReferenceEquals(_smartEraserCanvas, canvas))
        {
            _eraserVisualPointerKind = EraserPointerKind.Pen;
            MoveSmartEraser(canvas, pos);
            return;
        }
        if (IsEraserVisualActive && _smartEraserSession == null)
        {
            _eraserVisualPointerKind = EraserPointerKind.Pen;
            ShowEraserVisual(canvas, pos);
        }
    }

    private void PageCanvas_SmartTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas || e.TouchDevice == null)
            return;
        // 多指书写 + 橡皮：多设备手动擦除引擎接管（多指同时擦）
        if (IsMultiFingerManualEraser)
        {
            if (IsPalmTouch(e))
                return;   // 手掌走手掌手动面积擦路径
            HideEraserVisual();   // 隐藏悬停单视觉并清指针来源：按下期间由多设备引擎的独立视觉显示
            _eraserVisualPointerKind = EraserPointerKind.None;
            _eraserVisualTouchId = null;
            if (!_multiEraserDevices.ContainsKey(e.TouchDevice.Id))
                StartMultiEraserDevice(e.TouchDevice.Id, canvas, e.GetTouchPoint(canvas).Position, isPalm: false);
            return;
        }
        if (IsPalmTouch(e))
            return;   // 手掌走手掌擦路径，不启动智能擦单会话/触摸视觉
        if (!IsEraserVisualActive || _palmEraseCanvases.Contains(canvas))
            return;
        if (_smartEraserSession != null || _pdfActiveTouchIds.Count > 1)
            return;
        Point pt = e.GetTouchPoint(canvas).Position;
        if (_viewModel.InkTool.EraserMode == 0)
        {
            StartSmartEraser(canvas, pt, EraserPointerKind.Touch);
            if (_smartEraserSession != null)
            {
                _smartEraserTouchId = e.TouchDevice.Id;
                _eraserVisualTouchId = e.TouchDevice.Id;
            }
        }
        else
        {
            if (_eraserVisualPointerKind == EraserPointerKind.Touch && _eraserVisualTouchId != null)
                return;
            _eraserVisualPointerKind = EraserPointerKind.Touch;
            _eraserVisualTouchId = e.TouchDevice.Id;
            ShowEraserVisual(canvas, pt);
        }
    }

    private void PageCanvas_SmartTouchMove(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas || _eraserVisualPointerKind != EraserPointerKind.Touch)
            return;
        if (_eraserVisualTouchId != e.TouchDevice?.Id)
            return;
        if (!IsEraserVisualActive)
        {
            HideEraserVisual();
            return;
        }
        Point pt = e.GetTouchPoint(canvas).Position;
        if (_smartEraserSession != null && _smartEraserPointerIsTouch && ReferenceEquals(_smartEraserCanvas, canvas))
            MoveSmartEraser(canvas, pt);
        else if (_viewModel.InkTool.EraserMode == 1)
            ShowEraserVisual(canvas, pt);
    }

    private void PageCanvas_SmartTouchUp(object? sender, TouchEventArgs e)
    {
        if (e.TouchDevice == null)
            return;
        EndMultiEraserDevice(e.TouchDevice.Id);   // 多指书写 + 橡皮：兜底结束该设备（祖先隧道通常已处理，幂等）
        EndSmartEraserTouchIfMatch(e.TouchDevice.Id);
    }
}
