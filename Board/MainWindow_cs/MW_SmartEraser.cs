using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Board
{
    /// <summary>画板·橡皮（速度橡皮与画布矢量视觉）：智能擦接管输入手动变速擦除；
    /// 面积擦/智能擦使用空白光标 Cursors.None + EraserBoardVisual 显示黑板擦（不再重建位图光标）。</summary>
    public partial class BoardView
    {
        private enum BoardEraserPointerKind
        {
            None,
            Mouse,
            Pen,
            Touch
        }

        private SmartEraserSession? _smartEraserSession;
        private int? _smartEraserTouchId;
        private bool _smartEraserPointerIsTouch;
        private double _smartEraserDiameterDip;
        private DispatcherTimer? _smartEraserTimer;

        private EraserBoardVisual? _eraserVisual;
        private Point _eraserVisualPoint;
        private BoardEraserPointerKind _eraserPointerKind;
        private int? _eraserVisualTouchId;
        private readonly System.Collections.Generic.Dictionary<int, Point> _boardPalmVisualPoints = new();
        private bool _eraserVisualReturning;                 // 智能擦松手后平滑缩回基础粗细
        private double _eraserVisualReturnDiameterDip;
        private double _eraserVisualReturnLastTime;
        private double _eraserVisualReturnStartTime;
        private const double EraserReturnTauSeconds = 0.12;
        private const double EraserReturnStopToleranceDip = 0.5;
        private const double EraserReturnMaxSeconds = 1.5;

        private bool IsSmartEraserMode
            => forceEraser && drawingShapeMode == 0 && isLoaded
               && Settings.Canvas.EraserModeSetting == 0
               && !IsMultiTouchManualEraser;   // 多触摸 + 橡皮由多设备手动引擎接管

        /// <summary>面积擦(1)/智能擦(0)显示画布视觉（含多触摸 + 橡皮的鼠标悬停）；墨迹擦(2)、手掌擦除、双指手势守卫不显示。</summary>
        private bool IsEraserVisualActive
            => forceEraser && drawingShapeMode == 0 && isLoaded
               && Settings.Canvas.EraserModeSetting != 2
               && _palmEraseWidth <= 0
               && !_eraseGestureBatchGuard;

        private void InitSmartEraserInput()
        {
            inkCanvas.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(SmartEraser_MouseDown), true);
            inkCanvas.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler(SmartEraser_MouseMove), true);
            inkCanvas.AddHandler(UIElement.PreviewMouseUpEvent, new MouseButtonEventHandler(SmartEraser_MouseUp), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusDownEvent, new StylusDownEventHandler(SmartEraser_StylusDown), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusMoveEvent, new StylusEventHandler(SmartEraser_StylusMove), true);
            inkCanvas.AddHandler(UIElement.PreviewStylusUpEvent, new StylusEventHandler(SmartEraser_StylusUp), true);
            inkCanvas.AddHandler(UIElement.StylusInAirMoveEvent, new StylusEventHandler(SmartEraser_StylusInAir), true);
            inkCanvas.AddHandler(UIElement.StylusOutOfRangeEvent, new StylusEventHandler(SmartEraser_StylusOutOfRange), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchDown), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchMove), true);
            inkCanvas.AddHandler(UIElement.PreviewTouchUpEvent, new EventHandler<TouchEventArgs>(SmartEraser_TouchUp), true);
            inkCanvas.MouseLeave += SmartEraser_MouseLeave;

            if (EraserVisualLayer != null)
            {
                _eraserVisual = new EraserBoardVisual();
                EraserVisualLayer.Children.Add(_eraserVisual);
            }
            Unloaded += (_, _) =>
            {
                EndSmartEraser();
                EndAllMultiEraser();
                ResetEraserVisualState();
            };
        }

        internal void HideEraserVisual()
        {
            CancelEraserVisualReturn();
            _eraserVisual?.Hide();
            if (_smartEraserSession == null)
                _smartEraserTimer?.Stop();
        }

        private void ResetEraserVisualState()
        {
            EndAllMultiEraser();   // 多指手动橡皮设备/视觉一并清理（幂等）
            CancelEraserVisualReturn();
            _eraserVisual?.Hide();
            _eraserPointerKind = BoardEraserPointerKind.None;
            _eraserVisualTouchId = null;
            _boardPalmVisualPoints.Clear();
            if (_smartEraserSession == null)
                _smartEraserTimer?.Stop();
        }

        private void CancelEraserVisualReturn()
        {
            _eraserVisualReturning = false;
            _eraserVisualReturnDiameterDip = 0;
        }

        /// <summary>智能擦松手：保留释放瞬间直径，开始平滑缩回基础粗细（由 16ms 定时器推进）。</summary>
        private void BeginEraserVisualReturn(double releaseDiameterDip)
        {
            CancelEraserVisualReturn();
            double baseDip = Math.Max(1.0, EraserDiameter);
            if (!double.IsFinite(releaseDiameterDip) || releaseDiameterDip <= 0
                || Math.Abs(releaseDiameterDip - baseDip) <= EraserReturnStopToleranceDip)
                return;
            _eraserVisualReturning = true;
            _eraserVisualReturnDiameterDip = releaseDiameterDip;
            double now = SmartEraserClock.NowSeconds;
            _eraserVisualReturnLastTime = now;
            _eraserVisualReturnStartTime = now;
        }

        /// <summary>推进松手缩回动画；返回 true=仍在回弹（定时器保持运行），false=已结束/无需回弹。</summary>
        private bool AdvanceEraserVisualReturn()
        {
            if (!_eraserVisualReturning)
                return false;
            if (_eraserVisual == null || !IsEraserVisualActive)
            {
                CancelEraserVisualReturn();
                _eraserVisual?.Hide();
                return false;
            }
            double now = SmartEraserClock.NowSeconds;
            double dt = Math.Clamp(now - _eraserVisualReturnLastTime, 0.0, 0.05);
            _eraserVisualReturnLastTime = now;
            double baseDip = Math.Max(1.0, EraserDiameter);
            double cur = Math.Max(0.5, _eraserVisualReturnDiameterDip);
            if (dt > 0)
            {
                double factor = 1.0 - Math.Exp(-dt / EraserReturnTauSeconds);
                cur = Math.Exp(Math.Log(cur) + (Math.Log(baseDip) - Math.Log(cur)) * factor);
            }
            _eraserVisualReturnDiameterDip = cur;
            RefreshEraserVisual();
            if (Math.Abs(cur - baseDip) <= EraserReturnStopToleranceDip
                || now - _eraserVisualReturnStartTime >= EraserReturnMaxSeconds)
            {
                CancelEraserVisualReturn();
                RefreshEraserVisual();
                return false;
            }
            return true;
        }

        /// <summary>手掌擦除视觉：记录手掌设备位置并显示（手掌属于面积擦，空白光标 + 画布视觉）。
        /// 多手掌并存时各自使用自己接触面积算出的洞宽。</summary>
        private void ShowPalmEraserVisual(int deviceId, Point point)
        {
            double width = _boardPalmWidths.TryGetValue(deviceId, out var w) ? w : _palmEraseWidth;
            if (width <= 0 || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                return;
            _boardPalmVisualPoints[deviceId] = point;
            _eraserPointerKind = BoardEraserPointerKind.Touch;
            _eraserVisualTouchId = null;
            CancelEraserVisualReturn();
            ShowEraserVisual(point, width);
        }

        private void HidePalmEraserVisual(int deviceId)
        {
            _boardPalmVisualPoints.Remove(deviceId);
            if (_boardPalmVisualPoints.Count > 0 && _palmEraseWidth > 0)
            {
                Point last = default;
                int lastId = 0;
                bool has = false;
                foreach (var kv in _boardPalmVisualPoints)
                {
                    last = kv.Value;
                    lastId = kv.Key;
                    has = true;
                }
                if (has)
                {
                    double lastWidth = _boardPalmWidths.TryGetValue(lastId, out var w) && w > 0 ? w : _palmEraseWidth;
                    ShowEraserVisual(last, lastWidth);
                    return;
                }
            }
            if (_eraserPointerKind == BoardEraserPointerKind.Touch)
            {
                _eraserPointerKind = BoardEraserPointerKind.None;
                _eraserVisual?.Hide();
            }
        }

        /// <summary>显示/更新画板黑板擦视觉（point 为画布坐标，diameterDip 为 DIP 宽度）。</summary>
        private void ShowEraserVisual(Point point, double? diameterDipOverride = null)
        {
            if (_eraserVisual == null || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                return;
            double diameter;
            if (diameterDipOverride.HasValue)
                diameter = diameterDipOverride.Value;
            else if (_smartEraserSession != null && _smartEraserDiameterDip > 0)
                diameter = _smartEraserDiameterDip;
            else if (_eraserVisualReturning && _eraserVisualReturnDiameterDip > 0)
                diameter = _eraserVisualReturnDiameterDip;
            else
                diameter = EraserDiameter;
            if (!double.IsFinite(diameter) || diameter <= 0)
                return;
            _eraserVisualPoint = point;
            _eraserVisual.Update(point, diameter);
        }

        private void RefreshEraserVisual()
        {
            if (_eraserVisual == null)
                return;
            if (!IsEraserVisualActive)
            {
                CancelEraserVisualReturn();
                _eraserVisual.Hide();
                return;
            }
            ShowEraserVisual(_eraserVisualPoint);
        }

        /// <summary>开始一次智能擦会话（point 为画布坐标）。</summary>
        private void StartSmartEraser(Point point, BoardEraserPointerKind pointerKind)
        {
            if (!IsSmartEraserMode || _eraseGestureBatchGuard || _boardPalmErasing)
                return;
            EndSmartEraser();
            CancelEraserVisualReturn();
            _eraserPointerKind = pointerKind;
            bool isTouch = pointerKind == BoardEraserPointerKind.Touch;
            double baseDip = Math.Max(1.0, EraserDiameter);
            int sensitivity = Math.Clamp(Settings.Canvas.EraserSensitivitySetting, 0, 2);
            var session = new SmartEraserSession(inkCanvas, 1.0);
            double diameter = session.Start(point, SmartEraserClock.NowSeconds, baseDip, sensitivity);
            _smartEraserSession = session;
            _smartEraserPointerIsTouch = isTouch;
            _smartEraserTouchId = null;
            _smartEraserDiameterDip = diameter;
            ShowEraserVisual(point, diameter);
            EnsureSmartEraserTimer();
            _smartEraserTimer!.Start();
            ConsoleLog.Write("智能擦", $"开始: 基础={baseDip:0.#}, 初始={diameter:0.#}, 灵敏度={sensitivity}, 触摸={isTouch}");
        }

        private void MoveSmartEraser(Point point)
        {
            if (_smartEraserSession == null || _eraseGestureBatchGuard)
                return;
            double diameter = _smartEraserSession.Move(point, SmartEraserClock.NowSeconds);
            _smartEraserDiameterDip = diameter;
            ShowEraserVisual(point, diameter);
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
            _smartEraserDiameterDip = diameter;
            RefreshEraserVisual();   // 只改变换矩阵，不重建位图
        }

        /// <summary>结束当前智能擦会话（幂等）：释放捕获；鼠标/笔松手后保留当前直径并平滑缩回基础粗细，触摸隐藏。</summary>
        private void EndSmartEraser()
        {
            if (_smartEraserSession == null)
                return;
            var session = _smartEraserSession;
            var pointerKind = _eraserPointerKind;
            double releaseDiameter = _smartEraserDiameterDip > 0 ? _smartEraserDiameterDip : session.DiameterDip;
            _smartEraserSession = null;
            _smartEraserTouchId = null;
            _smartEraserPointerIsTouch = false;
            _smartEraserDiameterDip = 0;
            session.End();
            try
            {
                if (session.Canvas.IsMouseCaptured)
                    session.Canvas.ReleaseMouseCapture();
                if (session.Canvas.IsStylusCaptured)
                    session.Canvas.ReleaseStylusCapture();
            }
            catch { }
            if (pointerKind == BoardEraserPointerKind.Touch)
            {
                CancelEraserVisualReturn();
                _eraserPointerKind = BoardEraserPointerKind.None;
                _eraserVisualTouchId = null;
                _eraserVisual?.Hide();
                _smartEraserTimer?.Stop();
            }
            else if (pointerKind is BoardEraserPointerKind.Mouse or BoardEraserPointerKind.Pen)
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
                _eraserVisual?.Hide();
                _smartEraserTimer?.Stop();
            }
            ConsoleLog.Write("智能擦", "结束");
        }

        private void EndSmartEraserTouchIfMatch(int deviceId)
        {
            if (_smartEraserSession != null && _smartEraserPointerIsTouch && _smartEraserTouchId == deviceId)
            {
                EndSmartEraser();
                FlushEraseBatch();
            }
            if (_eraserVisualTouchId == deviceId)
            {
                _eraserVisualTouchId = null;
                if (_eraserPointerKind == BoardEraserPointerKind.Touch)
                {
                    _eraserPointerKind = BoardEraserPointerKind.None;
                    _eraserVisual?.Hide();
                }
            }
        }

        private static bool IsPenStylus(StylusEventArgs e)
            => e.StylusDevice != null && e.StylusDevice.TabletDevice?.Type != TabletDeviceType.Touch;

        private void SmartEraser_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!isLoaded || _eraseGestureBatchGuard
                || e.ChangedButton != MouseButton.Left || e.StylusDevice != null)
                return;
            // 多触摸 + 橡皮：鼠标设备手动擦除会话（可与手掌擦并存，放在 _palmEraseWidth 检查之前）
            if (IsMultiTouchManualEraser)
            {
                // 隐藏悬停单视觉并清指针来源：按下期间由多设备引擎的独立视觉显示
                HideEraserVisual();
                _eraserPointerKind = BoardEraserPointerKind.None;
                _eraserVisualTouchId = null;
                if (!_multiEraserDevices.ContainsKey(BoardMouseMultiEraserDeviceId))
                {
                    StartMultiEraserDevice(BoardMouseMultiEraserDeviceId, e.GetPosition(inkCanvas), false);
                    if (_multiEraserDevices.ContainsKey(BoardMouseMultiEraserDeviceId))
                        inkCanvas.CaptureMouse();
                }
                return;
            }
            if (_palmEraseWidth > 0)
                return;
            if (!IsSmartEraserMode)
            {
                if (IsEraserVisualActive && _smartEraserSession == null)
                {
                    _eraserPointerKind = BoardEraserPointerKind.Mouse;
                    ShowEraserVisual(e.GetPosition(inkCanvas));
                }
                return;
            }
            if (_smartEraserSession != null)
                return;
            StartSmartEraser(e.GetPosition(inkCanvas), BoardEraserPointerKind.Mouse);
            if (_smartEraserSession != null)
                inkCanvas.CaptureMouse();
        }

        private void SmartEraser_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.StylusDevice != null)
                return;
            if (_multiEraserDevices.ContainsKey(BoardMouseMultiEraserDeviceId))
            {
                MoveMultiEraserDevice(BoardMouseMultiEraserDeviceId, e.GetPosition(inkCanvas));
                return;
            }
            if (_palmEraseWidth > 0)
                return;
            if (_smartEraserSession != null)
            {
                if (_smartEraserPointerIsTouch)
                    return;
                MoveSmartEraser(e.GetPosition(inkCanvas));
                return;
            }
            if (!IsEraserVisualActive)
            {
                if (_eraserPointerKind == BoardEraserPointerKind.Mouse)
                {
                    _eraserPointerKind = BoardEraserPointerKind.None;
                    HideEraserVisual();
                }
                return;
            }
            if (_eraserPointerKind is BoardEraserPointerKind.Pen or BoardEraserPointerKind.Touch)
                return;
            _eraserPointerKind = BoardEraserPointerKind.Mouse;
            ShowEraserVisual(e.GetPosition(inkCanvas));
        }

        private void SmartEraser_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.StylusDevice != null)
                return;
            if (_multiEraserDevices.ContainsKey(BoardMouseMultiEraserDeviceId))
            {
                EndMultiEraserDevice(BoardMouseMultiEraserDeviceId);
                try { if (inkCanvas.IsMouseCaptured) inkCanvas.ReleaseMouseCapture(); } catch { }
                if (IsEraserVisualActive)
                {
                    _eraserPointerKind = BoardEraserPointerKind.Mouse;
                    ShowEraserVisual(e.GetPosition(inkCanvas));   // 松开后仍悬停：恢复基础粗细悬停视觉
                }
                return;
            }
            if (_smartEraserSession == null || _smartEraserPointerIsTouch)
                return;
            EndSmartEraser();
            FlushEraseBatch();
        }

        private void SmartEraser_MouseLeave(object sender, MouseEventArgs e)
        {
            if (e.StylusDevice != null || _palmEraseWidth > 0)
                return;
            if (_eraserPointerKind != BoardEraserPointerKind.Mouse || _smartEraserSession != null)
                return;
            _eraserPointerKind = BoardEraserPointerKind.None;
            HideEraserVisual();
        }

        private void SmartEraser_StylusDown(object sender, StylusDownEventArgs e)
        {
            if (!isLoaded || _eraseGestureBatchGuard || !IsPenStylus(e))
                return;
            StylusDevice? sd = e.StylusDevice;
            if (sd == null)
                return;
            Point pt = e.GetPosition(inkCanvas);
            // 多触摸 + 橡皮：手写笔设备的手动擦除会话（放在 _palmEraseWidth 检查之前，可与手掌擦并存）
            if (IsMultiTouchManualEraser)
            {
                HideEraserVisual();
                _eraserPointerKind = BoardEraserPointerKind.None;
                _eraserVisualTouchId = null;
                if (!_multiEraserDevices.ContainsKey(sd.Id))
                {
                    StartMultiEraserDevice(sd.Id, pt, false);
                    if (_multiEraserDevices.ContainsKey(sd.Id))
                    {
                        try { inkCanvas.CaptureStylus(); } catch { }
                    }
                }
                return;
            }
            if (_palmEraseWidth > 0)
                return;
            if (IsSmartEraserMode)
            {
                if (_smartEraserSession != null)
                    return;
                StartSmartEraser(pt, BoardEraserPointerKind.Pen);
                if (_smartEraserSession != null)
                {
                    try { inkCanvas.CaptureStylus(); } catch { }
                }
            }
            else if (IsEraserVisualActive && _smartEraserSession == null)
            {
                _eraserPointerKind = BoardEraserPointerKind.Pen;
                ShowEraserVisual(pt);
            }
        }

        private void SmartEraser_StylusMove(object? sender, StylusEventArgs e)
        {
            if (!IsPenStylus(e))
                return;
            StylusDevice? sd = e.StylusDevice;
            if (sd == null)
                return;
            Point pt = e.GetPosition(inkCanvas);
            if (_multiEraserDevices.ContainsKey(sd.Id))
            {
                MoveMultiEraserDevice(sd.Id, pt);
                return;
            }
            if (_palmEraseWidth > 0)
                return;
            if (_smartEraserSession != null)
            {
                if (_smartEraserPointerIsTouch)
                    return;
                _eraserPointerKind = BoardEraserPointerKind.Pen;
                MoveSmartEraser(pt);
                return;
            }
            if (IsEraserVisualActive)
            {
                _eraserPointerKind = BoardEraserPointerKind.Pen;
                ShowEraserVisual(pt);
            }
        }

        private void SmartEraser_StylusUp(object? sender, StylusEventArgs e)
        {
            if (!IsPenStylus(e))
                return;
            StylusDevice? sd = e.StylusDevice;
            if (sd == null)
                return;
            if (_multiEraserDevices.ContainsKey(sd.Id))
            {
                EndMultiEraserDevice(sd.Id);
                try { if (inkCanvas.IsStylusCaptured) inkCanvas.ReleaseStylusCapture(); } catch { }
                if (IsEraserVisualActive)
                {
                    _eraserPointerKind = BoardEraserPointerKind.Pen;
                    ShowEraserVisual(e.GetPosition(inkCanvas));   // 抬笔后若仍在悬停范围：恢复基础粗细悬停视觉
                }
                return;
            }
            if (_palmEraseWidth > 0 || _smartEraserSession == null || _smartEraserPointerIsTouch)
                return;
            EndSmartEraser();
            FlushEraseBatch();
        }

        private void SmartEraser_StylusInAir(object? sender, StylusEventArgs e)
        {
            if (!IsPenStylus(e) || _palmEraseWidth > 0)
                return;
            if (!IsEraserVisualActive)
            {
                if (_eraserPointerKind == BoardEraserPointerKind.Pen && _smartEraserSession == null)
                {
                    _eraserPointerKind = BoardEraserPointerKind.None;
                    HideEraserVisual();
                }
                return;
            }
            if (_smartEraserSession != null)
                return;
            _eraserPointerKind = BoardEraserPointerKind.Pen;
            ShowEraserVisual(e.GetPosition(inkCanvas));
        }

        private void SmartEraser_StylusOutOfRange(object? sender, StylusEventArgs e)
        {
            if (!IsPenStylus(e) || _smartEraserSession != null || _palmEraseWidth > 0)
                return;
            if (_eraserPointerKind != BoardEraserPointerKind.Pen)
                return;
            _eraserPointerKind = BoardEraserPointerKind.None;
            HideEraserVisual();
        }

        private void SmartEraser_TouchDown(object? sender, TouchEventArgs e)
        {
            if (!isLoaded || _eraseGestureBatchGuard || e.TouchDevice == null)
                return;
            Point pt = e.GetTouchPoint(inkCanvas).Position;
            // 多触摸 + 橡皮：多设备手动擦除引擎接管（多指同时擦，不看 dec.Count/_smartEraserSession）
            if (IsMultiTouchManualEraser)
            {
                if (IsPalmTouchBoard(e))
                    return;   // 手掌走手掌手动面积擦路径
                HideEraserVisual();
                _eraserPointerKind = BoardEraserPointerKind.None;
                _eraserVisualTouchId = null;
                if (!_multiEraserDevices.ContainsKey(e.TouchDevice.Id))
                    StartMultiEraserDevice(e.TouchDevice.Id, pt, false);
                return;
            }
            if (_boardPalmErasing || !IsEraserVisualActive || _smartEraserSession != null || dec.Count != 1)
                return;
            if (Settings.Canvas.EraserModeSetting == 0)
            {
                StartSmartEraser(pt, BoardEraserPointerKind.Touch);
                if (_smartEraserSession != null)
                {
                    _smartEraserTouchId = e.TouchDevice.Id;
                    _eraserVisualTouchId = e.TouchDevice.Id;
                }
            }
            else if (Settings.Canvas.EraserModeSetting == 1)
            {
                if (_eraserPointerKind == BoardEraserPointerKind.Touch && _eraserVisualTouchId != null)
                    return;
                _eraserPointerKind = BoardEraserPointerKind.Touch;
                _eraserVisualTouchId = e.TouchDevice.Id;
                ShowEraserVisual(pt);
            }
        }

        private void SmartEraser_TouchMove(object? sender, TouchEventArgs e)
        {
            if (e.TouchDevice == null)
                return;
            int touchId = e.TouchDevice.Id;
            if (_palmEraseWidth > 0
                && (_boardPalmManualLastPoint.ContainsKey(touchId) || _boardPalmNativeDevices.Contains(touchId)))
            {
                ShowPalmEraserVisual(touchId, e.GetTouchPoint(inkCanvas).Position);
                return;
            }
            if (_multiEraserDevices.ContainsKey(touchId))
            {
                MoveMultiEraserDevice(touchId, e.GetTouchPoint(inkCanvas).Position);
                return;
            }
            if (_eraserVisualTouchId != touchId)
                return;
            if (!IsEraserVisualActive)
            {
                HideEraserVisual();
                return;
            }
            Point pt = e.GetTouchPoint(inkCanvas).Position;
            if (_smartEraserSession != null && _smartEraserPointerIsTouch)
                MoveSmartEraser(pt);
            else if (Settings.Canvas.EraserModeSetting == 1)
                ShowEraserVisual(pt);
        }

        private void SmartEraser_TouchUp(object? sender, TouchEventArgs e)
        {
            if (e.TouchDevice == null)
                return;
            if (_multiEraserDevices.ContainsKey(e.TouchDevice.Id))
            {
                EndMultiEraserDevice(e.TouchDevice.Id);
                return;
            }
            EndSmartEraserTouchIfMatch(e.TouchDevice.Id);
        }
    }
}
