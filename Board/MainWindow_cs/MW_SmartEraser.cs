using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Board
{
    /// <summary>画板·智能擦（速度橡皮）：接管智能擦模式下的鼠标/手写笔/触摸输入，
    /// 按当前速度动态直径手动调用 StrokeCollection.Erase（原生 EraseByPoint 落笔锁定 EraserShape 无法变速）。</summary>
    public partial class BoardView
    {
        private SmartEraserSession? _smartEraserSession;
        private int? _smartEraserTouchId;
        private bool _smartEraserPointerIsTouch;
        private double _smartEraseWidth;              // 0=未在智能擦；>0 时光标覆盖宽度（DIP，供 ApplyEraserCursor 使用）
        private long _smartEraserCursorTick;
        private double _smartEraserCursorShownWidth;
        private DispatcherTimer? _smartEraserTimer;

        private bool IsSmartEraserMode
            => forceEraser && drawingShapeMode == 0 && isLoaded
               && Settings.Canvas.EraserModeSetting == 0;

        private void InitSmartEraserInput()
        {
            inkCanvas.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(SmartEraser_MouseDown), true);
            inkCanvas.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler(SmartEraser_MouseMove), true);
            inkCanvas.AddHandler(UIElement.PreviewMouseUpEvent, new MouseButtonEventHandler(SmartEraser_MouseUp), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusDownEvent, new StylusDownEventHandler(SmartEraser_StylusDown), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusMoveEvent, new StylusEventHandler(SmartEraser_StylusMove), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusUpEvent, new StylusEventHandler(SmartEraser_StylusUp), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchDown), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchMove), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchUpEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchUp), true);
            Unloaded += (_, _) => EndSmartEraser();
        }

        /// <summary>开始一次智能擦会话（point 为画布坐标）。</summary>
        private void StartSmartEraser(Point point, bool isTouch)
        {
            if (!IsSmartEraserMode || _eraseGestureBatchGuard || _boardPalmErasing)
                return;
            EndSmartEraser();
            double baseDip = Math.Max(1.0, EraserDiameter);
            int sensitivity = Math.Clamp(Settings.Canvas.EraserSensitivitySetting, 0, 2);
            var session = new SmartEraserSession(inkCanvas, 1.0);
            double diameter = session.Start(point, SmartEraserClock.NowSeconds, baseDip, sensitivity);
            _smartEraserSession = session;
            _smartEraserPointerIsTouch = isTouch;
            _smartEraserTouchId = null;
            _smartEraseWidth = diameter;
            _smartEraserCursorShownWidth = diameter;
            _smartEraserCursorTick = Environment.TickCount64;
            ApplyEraserCursor();
            EnsureSmartEraserTimer();
            _smartEraserTimer!.Start();
            ConsoleLog.Write("智能擦", $"开始: 基础={baseDip:0.#}, 初始={diameter:0.#}, 灵敏度={sensitivity}, 触摸={isTouch}");
        }

        private void MoveSmartEraser(Point point)
        {
            if (_smartEraserSession == null || _eraseGestureBatchGuard)
                return;
            double diameter = _smartEraserSession.Move(point, SmartEraserClock.NowSeconds);
            UpdateSmartEraserCursor(diameter);
        }

        private void UpdateSmartEraserCursor(double diameterDip)
        {
            _smartEraseWidth = diameterDip;
            long now = Environment.TickCount64;
            if (Math.Abs(diameterDip - _smartEraserCursorShownWidth) < 1.0)
                return;
            if (now - _smartEraserCursorTick < 33)
                return;
            _smartEraserCursorTick = now;
            _smartEraserCursorShownWidth = diameterDip;
            ApplyEraserCursor();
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
            _smartEraserTouchId = null;
            _smartEraserPointerIsTouch = false;
            _smartEraseWidth = 0;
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
            ApplyEraserCursor();
            ConsoleLog.Write("智能擦", "结束");
        }

        private static bool IsPenStylus(StylusEventArgs e)
            => e.StylusDevice != null && e.StylusDevice.TabletDevice?.Type != TabletDeviceType.Touch;

        private void SmartEraser_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsSmartEraserMode || _eraseGestureBatchGuard || _smartEraserSession != null)
                return;
            if (e.ChangedButton != MouseButton.Left || e.StylusDevice != null)
                return;
            StartSmartEraser(e.GetPosition(inkCanvas), isTouch: false);
            if (_smartEraserSession != null)
                inkCanvas.CaptureMouse();
        }

        private void SmartEraser_MouseMove(object sender, MouseEventArgs e)
        {
            if (_smartEraserSession == null || _smartEraserPointerIsTouch || e.StylusDevice != null)
                return;
            MoveSmartEraser(e.GetPosition(inkCanvas));
        }

        private void SmartEraser_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_smartEraserSession == null || _smartEraserPointerIsTouch || e.StylusDevice != null)
                return;
            EndSmartEraser();
            FlushEraseBatch();
        }

        private void SmartEraser_StylusDown(object sender, StylusDownEventArgs e)
        {
            if (!IsSmartEraserMode || _eraseGestureBatchGuard || !IsPenStylus(e))
                return;
            StartSmartEraser(e.GetPosition(inkCanvas), isTouch: false);
            if (_smartEraserSession != null)
            {
                try { inkCanvas.CaptureStylus(); } catch { }
            }
        }

        private void SmartEraser_StylusMove(object? sender, StylusEventArgs e)
        {
            if (_smartEraserSession == null || _smartEraserPointerIsTouch || !IsPenStylus(e))
                return;
            MoveSmartEraser(e.GetPosition(inkCanvas));
        }

        private void SmartEraser_StylusUp(object? sender, StylusEventArgs e)
        {
            if (_smartEraserSession == null || _smartEraserPointerIsTouch || !IsPenStylus(e))
                return;
            EndSmartEraser();
            FlushEraseBatch();
        }

        private void SmartEraser_TouchDown(object? sender, TouchEventArgs e)
        {
            if (!IsSmartEraserMode || _eraseGestureBatchGuard || _boardPalmErasing)
                return;
            if (dec.Count != 1 || _smartEraserSession != null || e.TouchDevice == null)
                return;
            StartSmartEraser(e.GetTouchPoint(inkCanvas).Position, isTouch: true);
            if (_smartEraserSession != null)
                _smartEraserTouchId = e.TouchDevice.Id;
        }

        private void SmartEraser_TouchMove(object? sender, TouchEventArgs e)
        {
            if (_smartEraserSession == null || !_smartEraserPointerIsTouch || _eraseGestureBatchGuard)
                return;
            if (_smartEraserTouchId != e.TouchDevice?.Id)
                return;
            MoveSmartEraser(e.GetTouchPoint(inkCanvas).Position);
        }

        private void SmartEraser_TouchUp(object? sender, TouchEventArgs e)
        {
            if (_smartEraserSession == null || !_smartEraserPointerIsTouch)
                return;
            if (_smartEraserTouchId != e.TouchDevice?.Id)
                return;
            EndSmartEraser();
            FlushEraseBatch();
        }
    }
}
