using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;

namespace InkCanvasForPDF;

/// <summary>PDF 批注·多指橡皮（多指书写模式 + 橡皮工具）：画布 EditingMode 已摘绑置 None，
/// 由本引擎按设备（触摸/手写笔/鼠标）接管输入，三种橡皮模式各自手动擦除：
/// 智能擦 = 每设备独立 SmartEraserSession（16ms 定时器推进）；面积擦 = EraserStrokes.EraseAreaSegment；
/// 墨迹擦 = EraserStrokes.EraseStrokeSegment；每设备一个画布黑板擦视觉，全部设备抬起后统一落账一条撤销历史。</summary>
public partial class MainWindow
{
    private const int MouseMultiEraserDeviceId = int.MinValue;

    private sealed class MultiEraserDevice
    {
        public int DeviceId;
        public InkCanvas Canvas = null!;
        public int Mode;                 // 0=智能擦、1=面积擦、2=墨迹擦
        public Point LastPoint;
        public double WidthScreenDip;    // 屏幕 DIP 宽度（手掌=接触面积洞；其它=当前橡皮尺寸/智能擦当前直径）
        public SmartEraserSession? Smart;
        public EraserBoardVisual? Visual;
    }

    private readonly Dictionary<int, MultiEraserDevice> _multiEraserDevices = new();
    private DispatcherTimer? _multiEraserTimer;

    /// <summary>多指书写模式下的橡皮手动擦除生效条件：多指书写开 + 橡皮工具 + 非形状手绘 + 无选区遮罩。</summary>
    private bool IsMultiFingerManualEraser =>
        _viewModel.InkTool.IsMultiFingerInk
        && _viewModel.InkTool.ActiveTool == InkToolMode.Eraser
        && _viewModel.InkTool.ShapeDrawMode == 0
        && !IsAnySelectionCoverVisible;

    /// <summary>开始某设备（触摸/手写笔/鼠标）的手动擦除会话并立即擦一下（手掌=面积擦、手掌洞）。</summary>
    private void StartMultiEraserDevice(int deviceId, InkCanvas canvas, Point pagePoint, bool isPalm, double palmWidthDip = 0)
    {
        if (!IsMultiFingerManualEraser || _inkGestureSuppressed)
            return;
        EndMultiEraserDevice(deviceId);   // 同设备号残留（上次抬指丢失）：先清
        int mode = isPalm ? 1 : Math.Clamp(_viewModel.InkTool.EraserMode, 0, 2);
        double widthDip = isPalm ? Math.Max(1.0, palmWidthDip) : Math.Max(1.0, _viewModel.InkTool.EraserSize);
        double scale = Math.Max(0.01, _viewModel.DisplayScale);
        var dev = new MultiEraserDevice
        {
            DeviceId = deviceId,
            Canvas = canvas,
            Mode = mode,
            LastPoint = pagePoint,
            WidthScreenDip = widthDip,
        };
        if (mode == 0 && !isPalm)
        {
            int sensitivity = Math.Clamp(_viewModel.Settings.EraserSensitivitySetting, 0, 2);
            var session = new SmartEraserSession(canvas, _viewModel.DisplayScale);
            dev.Smart = session;
            dev.WidthScreenDip = session.Start(pagePoint, SmartEraserClock.NowSeconds, widthDip, sensitivity);
        }
        else if (mode == 2)
        {
            EraserStrokes.EraseStrokeSegment(canvas, pagePoint, pagePoint);
        }
        else
        {
            EraserStrokes.EraseAreaSegment(canvas, pagePoint, pagePoint, widthDip / scale);
        }
        if (canvas.Parent is Panel host)
        {
            var visual = new EraserBoardVisual();
            host.Children.Add(visual);
            visual.Update(pagePoint, dev.WidthScreenDip / scale);
            dev.Visual = visual;
        }
        _multiEraserDevices[deviceId] = dev;
        if (dev.Smart != null)
        {
            EnsureMultiEraserTimer();
            _multiEraserTimer!.Start();
        }
        ConsoleLog.Write("多指橡皮", $"开始: 设备={deviceId}, 模式={mode}, 宽={dev.WidthScreenDip:0.#}, 在擦数={_multiEraserDevices.Count}");
    }

    private void MoveMultiEraserDevice(int deviceId, Point pagePoint)
    {
        if (!_multiEraserDevices.TryGetValue(deviceId, out var dev) || _inkGestureSuppressed)
            return;
        double scale = Math.Max(0.01, _viewModel.DisplayScale);
        if (dev.Mode == 0 && dev.Smart != null)
        {
            dev.WidthScreenDip = dev.Smart.Move(pagePoint, SmartEraserClock.NowSeconds);
        }
        else if (dev.Mode == 2)
        {
            EraserStrokes.EraseStrokeSegment(dev.Canvas, dev.LastPoint, pagePoint);
        }
        else
        {
            EraserStrokes.EraseAreaSegment(dev.Canvas, dev.LastPoint, pagePoint, dev.WidthScreenDip / scale);
        }
        dev.LastPoint = pagePoint;
        dev.Visual?.Update(pagePoint, dev.WidthScreenDip / scale);
    }

    private void EndMultiEraserDevice(int deviceId)
    {
        if (!_multiEraserDevices.Remove(deviceId, out var dev))
            return;
        dev.Smart?.End();
        if (dev.Visual != null)
        {
            dev.Visual.Hide();
            if (dev.Visual.Parent is Panel host)
                host.Children.Remove(dev.Visual);
        }
        if (_multiEraserDevices.Count == 0)
        {
            _multiEraserTimer?.Stop();
            FlushEraserBatch();   // 全部设备抬起：整批擦除落账为一条撤销历史
        }
        ConsoleLog.Write("多指橡皮", $"结束: 设备={deviceId}, 在擦数={_multiEraserDevices.Count}");
    }

    /// <summary>结束全部多指橡皮设备（切工具/切模式/切文档/关多指书写时调用）。</summary>
    private void EndAllMultiEraser()
    {
        if (_multiEraserDevices.Count == 0)
            return;
        foreach (int id in new List<int>(_multiEraserDevices.Keys))
        {
            if (!_multiEraserDevices.Remove(id, out var dev))
                continue;
            dev.Smart?.End();
            if (dev.Visual != null)
            {
                dev.Visual.Hide();
                if (dev.Visual.Parent is Panel host)
                    host.Children.Remove(dev.Visual);
            }
        }
        _multiEraserTimer?.Stop();
        FlushEraserBatch();
        ConsoleLog.Write("多指橡皮", "全部结束");
    }

    /// <summary>结束某页面画布上的全部多指橡皮设备（页面卸载用）。</summary>
    private void EndMultiEraserForCanvas(InkCanvas canvas)
    {
        foreach (int id in new List<int>(_multiEraserDevices.Keys))
        {
            if (_multiEraserDevices.TryGetValue(id, out var dev) && ReferenceEquals(dev.Canvas, canvas))
                EndMultiEraserDevice(id);
        }
    }

    private void EnsureMultiEraserTimer()
    {
        if (_multiEraserTimer != null)
            return;
        _multiEraserTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _multiEraserTimer.Tick += MultiEraserTimer_Tick;
    }

    private void MultiEraserTimer_Tick(object? sender, EventArgs e)
    {
        bool anySmart = false;
        double now = SmartEraserClock.NowSeconds;
        double scale = Math.Max(0.01, _viewModel.DisplayScale);
        foreach (var dev in _multiEraserDevices.Values)
        {
            if (dev.Smart == null)
                continue;
            anySmart = true;
            dev.WidthScreenDip = dev.Smart.Advance(now);
            dev.Visual?.Update(dev.LastPoint, dev.WidthScreenDip / scale);
        }
        if (!anySmart)
            _multiEraserTimer?.Stop();
    }
}
