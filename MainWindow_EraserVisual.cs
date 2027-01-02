using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;

namespace InkCanvasForPDF;

/// <summary>PDF 批注·橡皮视觉对象（替代 GDI 位图光标）：每页画布挂一个 EraserBoardVisual，
/// 面积擦/智能擦模式下画布使用空白光标 Cursors.None，视觉对象按指针位置与当前擦除直径做 MatrixTransform 更新。
/// 墨迹擦、手掌擦除仍走原有光标逻辑，不在本部分类处理。</summary>
public partial class MainWindow
{
    internal enum EraserPointerKind
    {
        None,
        Mouse,
        Pen,
        Touch
    }

    private readonly Dictionary<InkCanvas, EraserBoardVisual> _eraserVisuals = new();
    private InkCanvas? _eraserVisualCanvas;
    private Point _eraserVisualPoint;
    private EraserPointerKind _eraserVisualPointerKind;
    private int? _eraserVisualTouchId;
    private readonly Dictionary<int, (InkCanvas Canvas, Point Point, double Width)> _palmVisualDevices = new();
    private bool _eraserVisualReturning;                 // 智能擦松手后平滑缩回基础粗细
    private double _eraserVisualReturnDiameterDip;
    private double _eraserVisualReturnLastTime;
    private double _eraserVisualReturnStartTime;
    private const double EraserReturnTauSeconds = 0.12;
    private const double EraserReturnStopToleranceDip = 0.5;
    private const double EraserReturnMaxSeconds = 1.5;
    private MouseEventHandler? _pageEraserVisualMouseMoveHandler;
    private MouseEventHandler? _pageEraserVisualMouseLeaveHandler;
    private StylusEventHandler? _pageEraserVisualStylusInAirHandler;
    private StylusEventHandler? _pageEraserVisualStylusOutOfRangeHandler;

    /// <summary>面积擦(1)/智能擦(0)工具下显示 Canvas 视觉；墨迹擦(2)、手掌擦除、多指手动橡皮、手势抑制不显示。</summary>
    private bool IsEraserVisualActive =>
        _viewModel.InkTool.ActiveTool == InkToolMode.Eraser
        && _viewModel.InkTool.ShapeDrawMode == 0
        && _viewModel.InkTool.EraserMode != 2
        && _palmEraseCanvases.Count == 0
        && !IsMultiFingerManualEraser
        && !_inkGestureSuppressed;

    private void InitEraserVisualHandlers()
    {
        _pageEraserVisualMouseMoveHandler = PageCanvas_EraserVisualMouseMove;
        _pageEraserVisualMouseLeaveHandler = PageCanvas_EraserVisualMouseLeave;
        _pageEraserVisualStylusInAirHandler = PageCanvas_EraserVisualStylusInAir;
        _pageEraserVisualStylusOutOfRangeHandler = PageCanvas_EraserVisualStylusOutOfRange;
    }

    private void CreateEraserVisualForCanvas(InkCanvas canvas)
    {
        if (_eraserVisuals.ContainsKey(canvas))
            return;
        if (canvas.Parent is not Panel host)
            return;
        var visual = new EraserBoardVisual();
        host.Children.Add(visual);
        _eraserVisuals[canvas] = visual;
    }

    private void RemoveEraserVisualForCanvas(InkCanvas canvas)
    {
        if (!_eraserVisuals.Remove(canvas, out var visual))
            return;
        if (visual.Parent is Panel host)
            host.Children.Remove(visual);
        if (ReferenceEquals(_eraserVisualCanvas, canvas))
            _eraserVisualCanvas = null;
    }

    private void AttachEraserVisualHandlers(InkCanvas canvas)
    {
        if (_pageEraserVisualMouseMoveHandler != null)
        {
            canvas.RemoveHandler(UIElement.PreviewMouseMoveEvent, _pageEraserVisualMouseMoveHandler);
            canvas.AddHandler(UIElement.PreviewMouseMoveEvent, _pageEraserVisualMouseMoveHandler, true);
        }
        if (_pageEraserVisualMouseLeaveHandler != null)
        {
            canvas.MouseLeave -= _pageEraserVisualMouseLeaveHandler;
            canvas.MouseLeave += _pageEraserVisualMouseLeaveHandler;
        }
        if (_pageEraserVisualStylusInAirHandler != null)
        {
            canvas.RemoveHandler(UIElement.StylusInAirMoveEvent, _pageEraserVisualStylusInAirHandler);
            canvas.AddHandler(UIElement.StylusInAirMoveEvent, _pageEraserVisualStylusInAirHandler, true);
        }
        if (_pageEraserVisualStylusOutOfRangeHandler != null)
        {
            canvas.RemoveHandler(UIElement.StylusOutOfRangeEvent, _pageEraserVisualStylusOutOfRangeHandler);
            canvas.AddHandler(UIElement.StylusOutOfRangeEvent, _pageEraserVisualStylusOutOfRangeHandler, true);
        }
    }

    private void DetachEraserVisualHandlers(InkCanvas canvas)
    {
        if (_pageEraserVisualMouseMoveHandler != null)
            canvas.RemoveHandler(UIElement.PreviewMouseMoveEvent, _pageEraserVisualMouseMoveHandler);
        if (_pageEraserVisualMouseLeaveHandler != null)
            canvas.MouseLeave -= _pageEraserVisualMouseLeaveHandler;
        if (_pageEraserVisualStylusInAirHandler != null)
            canvas.RemoveHandler(UIElement.StylusInAirMoveEvent, _pageEraserVisualStylusInAirHandler);
        if (_pageEraserVisualStylusOutOfRangeHandler != null)
            canvas.RemoveHandler(UIElement.StylusOutOfRangeEvent, _pageEraserVisualStylusOutOfRangeHandler);
    }

    /// <summary>在指定页面画布上显示/更新黑板擦视觉（canvasPoint 为页面局部坐标，diameterDip 为屏幕 DIP）。</summary>
    private void ShowEraserVisual(InkCanvas canvas, Point canvasPoint, double? diameterDipOverride = null)
    {
        if (!_eraserVisuals.TryGetValue(canvas, out var visual))
            return;
        if (!double.IsFinite(canvasPoint.X) || !double.IsFinite(canvasPoint.Y))
            return;
        double diameterDip;
        if (diameterDipOverride.HasValue)
            diameterDip = diameterDipOverride.Value;
        else if (_smartEraserSession != null && _smartEraserScreenDiameter > 0)
            diameterDip = _smartEraserScreenDiameter;
        else if (_eraserVisualReturning && _eraserVisualReturnDiameterDip > 0)
            diameterDip = _eraserVisualReturnDiameterDip;
        else
            diameterDip = _viewModel.InkTool.EraserSize;
        double displayScale = Math.Max(0.01, _viewModel.DisplayScale);
        double widthInParent = diameterDip / displayScale;

        if (_eraserVisualCanvas != null && !ReferenceEquals(_eraserVisualCanvas, canvas)
            && _eraserVisuals.TryGetValue(_eraserVisualCanvas, out var oldVisual))
        {
            oldVisual.Hide();
        }
        _eraserVisualCanvas = canvas;
        _eraserVisualPoint = canvasPoint;
        visual.Update(canvasPoint, widthInParent);
    }

    /// <summary>仅刷新当前显示的视觉对象（指针位置不变、直径可能已变）。</summary>
    private void RefreshEraserVisual()
    {
        if (_eraserVisualCanvas == null)
            return;
        if (!IsEraserVisualActive)
        {
            HideEraserVisual();
            return;
        }
        ShowEraserVisual(_eraserVisualCanvas, _eraserVisualPoint);
    }

    private void HideEraserVisual()
    {
        CancelEraserVisualReturn();
        if (_eraserVisualCanvas != null && _eraserVisuals.TryGetValue(_eraserVisualCanvas, out var visual))
            visual.Hide();
        _eraserVisualCanvas = null;
        if (_smartEraserSession == null)
            _smartEraserTimer?.Stop();
    }

    /// <summary>隐藏全部视觉并清除指针来源状态（切工具/切模式/手势/卸载时调用）。</summary>
    private void ResetEraserVisual()
    {
        CancelEraserVisualReturn();
        foreach (var visual in _eraserVisuals.Values)
            visual.Hide();
        _eraserVisualCanvas = null;
        _eraserVisualPointerKind = EraserPointerKind.None;
        _eraserVisualTouchId = null;
        _palmVisualDevices.Clear();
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
        double baseDip = Math.Max(1.0, _viewModel.InkTool.EraserSize);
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
        if (_eraserVisualCanvas == null || !IsEraserVisualActive)
        {
            CancelEraserVisualReturn();
            HideEraserVisual();
            return false;
        }
        double now = SmartEraserClock.NowSeconds;
        double dt = Math.Clamp(now - _eraserVisualReturnLastTime, 0.0, 0.05);
        _eraserVisualReturnLastTime = now;
        double baseDip = Math.Max(1.0, _viewModel.InkTool.EraserSize);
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
            RefreshEraserVisual();   // 收敛到基础粗细
            return false;
        }
        return true;
    }

    /// <summary>手掌擦除视觉：记录该手掌设备位置并显示（手掌属于面积擦，空白光标 + 画布视觉）。
    /// 多手掌并存时各自使用自己接触面积算出的洞宽。</summary>
    private void ShowPalmEraserVisual(int deviceId, InkCanvas canvas, Point canvasPoint)
    {
        double width = _palmEraseDeviceWidths.TryGetValue(deviceId, out var w) ? w : _palmEraseScreenSize;
        if (width <= 0 || !double.IsFinite(canvasPoint.X) || !double.IsFinite(canvasPoint.Y))
            return;
        _palmVisualDevices[deviceId] = (canvas, canvasPoint, width);
        _eraserVisualPointerKind = EraserPointerKind.Touch;
        _eraserVisualTouchId = null;
        CancelEraserVisualReturn();
        ShowEraserVisual(canvas, canvasPoint, width);
    }

    /// <summary>某手掌设备结束：若仍有其他手掌在擦则切到剩余设备最新位置，否则隐藏手掌视觉。</summary>
    private void HidePalmEraserVisual(int deviceId)
    {
        _palmVisualDevices.Remove(deviceId);
        if (_palmVisualDevices.Count > 0 && _palmEraseScreenSize > 0)
        {
            InkCanvas? lastCanvas = null;
            Point lastPoint = default;
            double lastWidth = 0;
            foreach (var kv in _palmVisualDevices)
            {
                lastCanvas = kv.Value.Canvas;
                lastPoint = kv.Value.Point;
                lastWidth = kv.Value.Width;
            }
            if (lastCanvas != null && lastWidth > 0)
            {
                ShowEraserVisual(lastCanvas, lastPoint, lastWidth);
                return;
            }
        }
        if (_eraserVisualPointerKind == EraserPointerKind.Touch)
        {
            _eraserVisualPointerKind = EraserPointerKind.None;
            _eraserVisualTouchId = null;
            HideEraserVisual();
        }
    }

    private void PageCanvas_EraserVisualMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not InkCanvas canvas || e.StylusDevice != null || _palmEraseCanvases.Count > 0)
            return;
        if (!IsEraserVisualActive)
        {
            if (_eraserVisualPointerKind == EraserPointerKind.Mouse)
            {
                _eraserVisualPointerKind = EraserPointerKind.None;
                HideEraserVisual();
            }
            return;
        }
        if (_smartEraserSession != null)
            return;   // 智能擦会话期间由会话输入处理器更新位置/直径
        if (_eraserVisualPointerKind is EraserPointerKind.Pen or EraserPointerKind.Touch)
            return;
        _eraserVisualPointerKind = EraserPointerKind.Mouse;
        ShowEraserVisual(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_EraserVisualMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not InkCanvas canvas)
            return;
        if (_eraserVisualPointerKind != EraserPointerKind.Mouse || _smartEraserSession != null)
            return;
        if (_eraserVisualCanvas != null && !ReferenceEquals(_eraserVisualCanvas, canvas))
            return;
        _eraserVisualPointerKind = EraserPointerKind.None;
        HideEraserVisual();
    }

    private void PageCanvas_EraserVisualStylusInAir(object? sender, StylusEventArgs e)
    {
        if (sender is not InkCanvas canvas || _palmEraseCanvases.Count > 0)
            return;
        if (e.StylusDevice == null || e.StylusDevice.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        if (!IsEraserVisualActive)
        {
            if (_eraserVisualPointerKind == EraserPointerKind.Pen)
            {
                _eraserVisualPointerKind = EraserPointerKind.None;
                HideEraserVisual();
            }
            return;
        }
        if (_smartEraserSession != null)
            return;
        _eraserVisualPointerKind = EraserPointerKind.Pen;
        ShowEraserVisual(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_EraserVisualStylusOutOfRange(object? sender, StylusEventArgs e)
    {
        if (e.StylusDevice == null || e.StylusDevice.TabletDevice?.Type == TabletDeviceType.Touch)
            return;
        if (_eraserVisualPointerKind != EraserPointerKind.Pen || _smartEraserSession != null)
            return;
        _eraserVisualPointerKind = EraserPointerKind.None;
        HideEraserVisual();
    }
}
