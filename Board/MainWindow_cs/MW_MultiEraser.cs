using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Board
{
    /// <summary>画板·多指橡皮（多触摸模式 + 橡皮工具）：画布 EditingMode 固定 None，由本引擎按设备接管输入；
    /// 三种橡皮模式各自手动擦除：智能擦 = 每设备独立 SmartEraserSession（16ms 定时器推进），
    /// 面积擦 = EraserStrokes.EraseAreaSegment，墨迹擦 = EraserStrokes.EraseStrokeSegment；
    /// 每设备一个 EraserBoardVisual，全部设备抬起后统一落账一条撤销历史。</summary>
    public partial class BoardView
    {
        private const int BoardMouseMultiEraserDeviceId = int.MinValue;

        private sealed class BoardMultiEraserDevice
        {
            public int DeviceId;
            public int Mode;                 // 0=智能擦、1=面积擦、2=墨迹擦
            public Point LastPoint;
            public double WidthScreenDip;    // 屏幕 DIP 宽度（画板无整层缩放，即画布坐标宽）
            public SmartEraserSession? Smart;
            public EraserBoardVisual? Visual;
        }

        private readonly Dictionary<int, BoardMultiEraserDevice> _multiEraserDevices = new();
        private DispatcherTimer? _multiEraserTimer;

        /// <summary>多触摸模式 + 橡皮工具的手动多设备擦除生效条件。</summary>
        private bool IsMultiTouchManualEraser =>
            isInMultiTouchMode && forceEraser && drawingShapeMode == 0 && isLoaded;

        /// <summary>开始某设备（触摸/手写笔/鼠标）的手动擦除会话并立即擦一下。</summary>
        private void StartMultiEraserDevice(int deviceId, Point point, bool isPalm, double palmWidthDip = 0)
        {
            if (!IsMultiTouchManualEraser || _eraseGestureBatchGuard)
                return;
            EndMultiEraserDevice(deviceId);   // 同设备号残留（上次抬指丢失）：先清
            int mode = isPalm ? 1 : Math.Clamp(Settings.Canvas.EraserModeSetting, 0, 2);
            double widthDip = isPalm ? Math.Max(1.0, palmWidthDip) : Math.Max(1.0, EraserDiameter);
            var dev = new BoardMultiEraserDevice
            {
                DeviceId = deviceId,
                Mode = mode,
                LastPoint = point,
                WidthScreenDip = widthDip,
            };
            if (mode == 0 && !isPalm)
            {
                int sensitivity = Math.Clamp(Settings.Canvas.EraserSensitivitySetting, 0, 2);
                var session = new SmartEraserSession(inkCanvas, 1.0);
                dev.Smart = session;
                dev.WidthScreenDip = session.Start(point, SmartEraserClock.NowSeconds, widthDip, sensitivity);
            }
            else if (mode == 2)
            {
                EraserStrokes.EraseStrokeSegment(inkCanvas, point, point);
            }
            else
            {
                EraserStrokes.EraseAreaSegment(inkCanvas, point, point, widthDip);
            }
            if (EraserVisualLayer != null)
            {
                var visual = new EraserBoardVisual();
                EraserVisualLayer.Children.Add(visual);
                visual.Update(point, dev.WidthScreenDip);
                dev.Visual = visual;
            }
            _multiEraserDevices[deviceId] = dev;
            if (dev.Smart != null)
            {
                EnsureMultiEraserTimer();
                _multiEraserTimer!.Start();
            }
            ConsoleLog.Write("多指橡皮", $"画板开始: 设备={deviceId}, 模式={mode}, 宽={dev.WidthScreenDip:0.#}, 在擦数={_multiEraserDevices.Count}");
        }

        private void MoveMultiEraserDevice(int deviceId, Point point)
        {
            if (!_multiEraserDevices.TryGetValue(deviceId, out var dev) || _eraseGestureBatchGuard)
                return;
            if (dev.Mode == 0 && dev.Smart != null)
            {
                dev.WidthScreenDip = dev.Smart.Move(point, SmartEraserClock.NowSeconds);
            }
            else if (dev.Mode == 2)
            {
                EraserStrokes.EraseStrokeSegment(inkCanvas, dev.LastPoint, point);
            }
            else
            {
                EraserStrokes.EraseAreaSegment(inkCanvas, dev.LastPoint, point, dev.WidthScreenDip);
            }
            dev.LastPoint = point;
            dev.Visual?.Update(point, dev.WidthScreenDip);
        }

        private void EndMultiEraserDevice(int deviceId)
        {
            if (!_multiEraserDevices.Remove(deviceId, out var dev))
                return;
            dev.Smart?.End();
            if (dev.Visual != null)
            {
                dev.Visual.Hide();
                EraserVisualLayer?.Children.Remove(dev.Visual);
            }
            if (_multiEraserDevices.Count == 0)
            {
                _multiEraserTimer?.Stop();
                FlushEraseBatch();   // 全部设备抬起：整批擦除落账为一条撤销历史
            }
            ConsoleLog.Write("多指橡皮", $"画板结束: 设备={deviceId}, 在擦数={_multiEraserDevices.Count}");
        }

        /// <summary>结束全部多指橡皮设备（切工具/切模式/切多触摸/切文档/卸载时调用）。</summary>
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
                    EraserVisualLayer?.Children.Remove(dev.Visual);
                }
            }
            _multiEraserTimer?.Stop();
            FlushEraseBatch();
            ConsoleLog.Write("多指橡皮", "画板全部结束");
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
            foreach (var dev in _multiEraserDevices.Values)
            {
                if (dev.Smart == null)
                    continue;
                anySmart = true;
                dev.WidthScreenDip = dev.Smart.Advance(now);
                dev.Visual?.Update(dev.LastPoint, dev.WidthScreenDip);
            }
            if (!anySmart)
                _multiEraserTimer?.Stop();
        }
    }
}
