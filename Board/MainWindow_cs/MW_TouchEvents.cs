#nullable disable warnings

using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Point = System.Windows.Point;

namespace InkCanvasForPDF.Board
{
    public partial class BoardView
    {
        #region Multi-Touch

        bool isInMultiTouchMode = false;
        private void BorderMultiTouchMode_MouseUp(object sender, MouseButtonEventArgs e)
        {
            EndAllMultiEraser();   // 切换多指书写模式：结束多触摸手动橡皮设备
            if (isInMultiTouchMode)
            {
                isInMultiTouchMode = false;   // 先复位：避免下面 EditingMode=Ink 被多触摸逻辑强制成 None
                inkCanvas.StylusDown -= MainWindow_StylusDown;
                inkCanvas.StylusMove -= MainWindow_StylusMove;
                inkCanvas.StylusUp -= MainWindow_StylusUp;
                inkCanvas.TouchDown -= MainWindow_TouchDown;
                inkCanvas.TouchDown += Main_Grid_TouchDown;
                // 退出多触摸：橡皮模式下恢复实际橡皮编辑模式（多触摸时曾被压成 None），其余恢复 Ink
                inkCanvas.EditingMode = forceEraser && drawingShapeMode == 0
                    ? Settings.Canvas.EraserModeSetting == 2
                        ? InkCanvasEditingMode.EraseByStroke
                        : Settings.Canvas.EraserModeSetting == 1
                            ? InkCanvasEditingMode.EraseByPoint
                            : InkCanvasEditingMode.None
                    : InkCanvasEditingMode.Ink;
                ClearTransientInkVisuals();
            }
            else
            {
                inkCanvas.StylusDown += MainWindow_StylusDown;
                inkCanvas.StylusMove += MainWindow_StylusMove;
                inkCanvas.StylusUp += MainWindow_StylusUp;
                inkCanvas.TouchDown += MainWindow_TouchDown;
                inkCanvas.TouchDown -= Main_Grid_TouchDown;
                ClearTransientInkVisuals();
                isInMultiTouchMode = true;
                if (!forceEraser)
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;   // 先给工具态，再由下面压到单一收墨管线（None）
                ApplyMultiTouchEditingMode();
            }
            RefreshTimePressureArmed();   // 多触摸模式启停影响时间笔锋武装状态（多触摸走自制自绘路径，不启用时间笔锋）
        }

        private void MainWindow_TouchDown(object sender, TouchEventArgs e)
        {
            if (inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint
                || inkCanvas.EditingMode == InkCanvasEditingMode.EraseByStroke
                || inkCanvas.EditingMode == InkCanvasEditingMode.Select) return;

            if (!isHidingSubPanelsWhenInking)
            {
                isHidingSubPanelsWhenInking = true;
                HideSubPanels(); // 书写时自动隐藏二级菜单
            }

            double boundWidth = GetTouchBoundWidth(e);   // 特殊屏倍数/四边红外与主判定同源

            // 手掌擦除开关门控（仅书写模式）：关闭时大接触不再自动切面积擦，多指各自停墨
            if (IsPalmTouchBoardWidth(boundWidth))
            {
                bool eraserTool = forceEraser && drawingShapeMode == 0;   // 选择工具已在方法开头早退
                if (boardInkType == 3 && !eraserTool)
                {
                    // 激光模式：手掌不落墨、不擦除，只丢弃该设备可能已建立的激光会话
                    inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);
                    return;
                }
                // 橡皮模式也触发手掌擦（面积擦，手掌洞）：不再 return，统一走下面的手动分支
                // 手掌不是书写设备：丢弃它可能已建立的时间笔锋会话，防止手掌既擦又写
                inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);
                // 尺寸 = 触点接触面积 ÷3（判定仍按触点宽度阈值）；光标与洞同源
                double footprint = PalmEraseMetrics.GetTouchFootprintSize(e);
                _palmEraseWidth = footprint;
                _boardPalmWidths[e.TouchDevice.Id] = footprint;   // 按设备独立记录（多手掌各自尺寸）
                Point palmDown = e.GetTouchPoint(inkCanvas).Position;
                inkCanvas.EraserShape = new RectangleStylusShape(footprint, InkCircleCursor.EraserBoardHeight(footprint));
                ConsoleLog.Write("画板手掌擦", $"落掌: 宽={boundWidth:0.#}, 阈值={BoundsWidth}, 多触摸={isInMultiTouchMode}, 洞宽={footprint:0.#}");
                if (isInMultiTouchMode)
                {
                    // 多触摸自绘模式 EditingMode 固定 None：切 EraseByPoint 会被模式守卫/后续落指复位打断 →
                    // 改为手动擦（同 PDF 自绘模式）：直接 StrokeCollection.Erase 沿线段插值，不动 EditingMode
                    _boardPalmManualLastPoint[e.TouchDevice.Id] = palmDown;
                    _boardPalmErasing = true;
                    EraseBoardPalmSegment(palmDown, palmDown, footprint);   // 落掌立即擦一下（按下即擦，不等移动）
                    ApplyEraserCursor();
                    ShowPalmEraserVisual(e.TouchDevice.Id, palmDown);
                }
                else
                {
                    _boardPalmNativeDevices.Add(e.TouchDevice.Id);
                    TouchDownPointsList[e.TouchDevice.Id] = InkCanvasEditingMode.EraseByPoint;
                    inkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;
                    ApplyEraserCursor();   // 已处于 EraseByPoint 时 EditingModeChanged 不触发，显式刷新光标
                    ShowPalmEraserVisual(e.TouchDevice.Id, palmDown);
                }
            }
            else
            {
                TouchDownPointsList[e.TouchDevice.Id] = InkCanvasEditingMode.None;
                if (isInMultiTouchMode || !_boardPalmErasing)
                    inkCanvas.EditingMode = InkCanvasEditingMode.None;
            }
        }

        private void MainWindow_StylusDown(object sender, StylusDownEventArgs e)
        {
            if (inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint
                || inkCanvas.EditingMode == InkCanvasEditingMode.EraseByStroke
                || inkCanvas.EditingMode == InkCanvasEditingMode.Select) return;

            TouchDownPointsList[e.StylusDevice.Id] = InkCanvasEditingMode.None;
        }

        private async void MainWindow_StylusUp(object sender, StylusEventArgs e)
        {
            try
            {
                if (e.StylusDevice.TabletDevice.Type == TabletDeviceType.Stylus)
                {
                    // 数位板 TabletDeviceType.Stylus
                }
                else if (PauseCommittedDevices.Contains(e.StylusDevice.Id) && !StrokeVisualList.ContainsKey(e.StylusDevice.Id))
                {
                    // 停顿强制识别已提前提交该笔画且停顿后无续画：跳过重复入 Strokes，仅走下方公共清理
                }
                else if (isInMultiTouchMode)
                {
                    // 多触摸画笔模式：全部设备由时间笔锋控制器自绘并在抬笔处理里提交，禁走 ICA 预览兜底
                }
                else
                {
                    // 触摸屏 TabletDeviceType.Touch
                    // 时间笔锋叠加层已接管该设备（多触摸自绘）：控制器在抬笔处理里自行提交，
                    // 这里不再把 StrokeVisual 重复入集合（Move 阶段已跳过绘制，通常也没有 StrokeVisual）。
                    if (!inkCanvas.Controller.HasSession(e.StylusDevice.Id)
                        && StrokeVisualList.TryGetValue(e.StylusDevice.Id, out var touchVisual)
                        && touchVisual.Stroke != null)
                    {
                        inkCanvas.Strokes.Add(touchVisual.Stroke);
                        await Task.Delay(5); // 避免渲染墨迹完成前预览墨迹被删除导致墨迹闪烁
                        if (GetVisualCanvas(e.StylusDevice.Id) is { } visualCanvas)
                            inkCanvas.Children.Remove(visualCanvas);
                        inkCanvas_StrokeCollected(inkCanvas, new InkCanvasStrokeCollectedEventArgs(touchVisual.Stroke));
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(ex.ToString(), LogHelper.LogType.Error);
            }
            try
            {
                PauseCommittedDevices.Remove(e.StylusDevice.Id);
                StrokeVisualList.Remove(e.StylusDevice.Id);
                // 只清本设备：原“任一字典为空就全清”的判定会在多指书写时把其他手指的预览/状态一起清掉（丢墨）
                if (VisualCanvasList.Remove(e.StylusDevice.Id, out var staleCanvas))
                    inkCanvas.Children.Remove(staleCanvas);
                TouchDownPointsList.Remove(e.StylusDevice.Id);
                if (dec.Count == 0)
                {
                    ClearTransientInkVisuals();
                    StrokeVisualList.Clear();
                    VisualCanvasList.Clear();
                    TouchDownPointsList.Clear();
                }
            }
            catch { }
        }

        private void MainWindow_StylusMove(object sender, StylusEventArgs e)
        {
            try
            {
                if (GetTouchDownPointsList(e.StylusDevice.Id) != InkCanvasEditingMode.None) return;
                // 多触摸画笔模式：全部设备由叠加层负责自绘，禁止 ICA StrokeVisual 预览（湿墨双份、丢墨/等宽）
                if (isInMultiTouchMode) return;
                // 激光笔：只走叠加层，禁止 ICA StrokeVisual 预览（否则非主设备会出现干墨预览）
                if (boardInkType == 3) return;
                // 叠加层已在绘制该设备（时间笔锋 / 硬笔屏蔽 / 多触摸自绘）：跳过 StrokeVisual，避免双份湿墨
                if (inkCanvas.Controller.HasSession(e.StylusDevice.Id)) return;
                try
                {
                    if (e.StylusDevice.StylusButtons[1].StylusButtonState == StylusButtonState.Down) return;
                }
                catch { }
                var strokeVisual = GetStrokeVisual(e.StylusDevice.Id);
                var stylusPointCollection = e.GetStylusPoints(this);
                foreach (var stylusPoint in stylusPointCollection)
                {
                    strokeVisual.Add(new StylusPoint(stylusPoint.X, stylusPoint.Y, stylusPoint.PressureFactor));
                }
                strokeVisual.Redraw();
            }
            catch { }
        }

        private StrokeVisual GetStrokeVisual(int id)
        {
            if (StrokeVisualList.TryGetValue(id, out var visual))
            {
                return visual;
            }

            var strokeVisual = new StrokeVisual(inkCanvas.DefaultDrawingAttributes.Clone());
            StrokeVisualList[id] = strokeVisual;
            StrokeVisualList[id] = strokeVisual;
            var visualCanvas = new VisualCanvas(strokeVisual);
            VisualCanvasList[id] = visualCanvas;
            inkCanvas.Children.Add(visualCanvas);

            return strokeVisual;
        }

        private VisualCanvas? GetVisualCanvas(int id)
        {
            if (VisualCanvasList.TryGetValue(id, out var visualCanvas))
            {
                return visualCanvas;
            }
            return null;
        }

        private InkCanvasEditingMode GetTouchDownPointsList(int id)
        {
            if (TouchDownPointsList.TryGetValue(id, out var inkCanvasEditingMode))
            {
                return inkCanvasEditingMode;
            }
            return inkCanvas.EditingMode;
        }

        private Dictionary<int, InkCanvasEditingMode> TouchDownPointsList { get; } = new Dictionary<int, InkCanvasEditingMode>();
        private Dictionary<int, StrokeVisual> StrokeVisualList { get; } = new Dictionary<int, StrokeVisual>();
        private Dictionary<int, VisualCanvas> VisualCanvasList { get; } = new Dictionary<int, VisualCanvas>();

        #endregion



        Point iniP = new Point(0, 0);
        private bool forcePointEraser = true;

        private void Main_Grid_TouchDown(object sender, TouchEventArgs e)
        {
            if (!isHidingSubPanelsWhenInking)
            {
                isHidingSubPanelsWhenInking = true;
                HideSubPanels(); // 书写时自动隐藏二级菜单
            }

            if (NeedUpdateIniP())
            {
                iniP = e.GetTouchPoint(inkCanvas).Position;
            }
            if (drawingShapeMode == 9 && isFirstTouchCuboid == false)
            {
                MouseTouchMove(iniP);
            }
            inkCanvas.Opacity = 1;
            double boundsWidth = GetTouchBoundWidth(e);

            // 手掌擦除（仅书写模式，受橡皮菜单开关门控）：接触面积超阈值 → 面积擦，
            // 尺寸 = 触点接触面积 √(W×H)（判定仍按触点宽度阈值）
            bool palmErase = IsPalmTouchBoardWidth(boundsWidth);
            if (palmErase)
            {
                if (boardInkType == 3)
                {
                    // 激光模式：手掌不落墨、不擦除，只丢弃该设备可能已建立的激光会话
                    inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);
                    return;
                }
                isLastTouchEraser = true;
                // 手掌不是书写设备：丢弃它可能已建立的时间笔锋会话，防止手掌湿墨被叠加层画出来
                inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);
                bool eraserTool = forceEraser && drawingShapeMode == 0
                    && inkCanvas.EditingMode != InkCanvasEditingMode.Select;
                if (boardInkType == 3 && !eraserTool)
                {
                    // 激光模式：手掌不落墨、不擦除，只丢弃该设备可能已建立的激光会话
                    inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);
                    return;
                }
                if (forceEraser && drawingShapeMode == 0 && !eraserTool)
                    return;   // 选择工具不介入手掌擦
                // 橡皮模式也可触发手掌擦（面积擦，手掌洞）：不再 return；橡皮模式不参与 PPT 翻页手势
                if (!eraserTool
                    && boundsWidth <= BoundsWidth * 2.5
                    && BtnPPTSlideShowEnd.Visibility == Visibility.Visible && inkCanvas.Strokes.Count == 0
                    && Settings.PowerPointSettings.IsEnableFingerGestureSlideShowControl)
                {
                    isLastTouchEraser = false;   // PPT 翻页手势（不是擦除，照 ICA 保留）
                    inkCanvas.EditingMode = InkCanvasEditingMode.GestureOnly;
                    inkCanvas.Opacity = 0.1;
                }
                else
                {
                    double footprint = PalmEraseMetrics.GetTouchFootprintSize(e);
                    _palmEraseWidth = footprint;   // 光标与洞同源
                    _boardPalmWidths[e.TouchDevice.Id] = footprint;   // 按设备独立记录（多手掌各自尺寸）
                    inkCanvas.EraserShape = new RectangleStylusShape(footprint, InkCircleCursor.EraserBoardHeight(footprint));
                    if (isInMultiTouchMode || eraserTool)
                    {
                        // 多触摸模式 / 橡皮模式：不切到 EraseByPoint，走手动面积擦（手掌洞，不影响当前橡皮模式）
                        Point palmDown = e.GetTouchPoint(inkCanvas).Position;
                        _boardPalmManualLastPoint[e.TouchDevice.Id] = palmDown;
                        _boardPalmErasing = true;
                        // 非多触摸橡皮的原生橡皮模式（EraseByPoint/EraseByStroke）：手掌落指时原生橡皮同样会命中该触摸
                        // （墨迹擦整笔误删、面积擦只用小洞），临时切 None 屏蔽原生处理，结束由 EndBoardPalmErase 恢复
                        if (eraserTool && !isInMultiTouchMode && inkCanvas.EditingMode != InkCanvasEditingMode.None)
                        {
                            inkCanvas.EditingMode = InkCanvasEditingMode.None;
                            _boardPalmNativeDevices.Add(e.TouchDevice.Id);
                        }
                        EraseBoardPalmSegment(palmDown, palmDown, footprint);
                        ConsoleLog.Write("画板手掌擦", $"手动落掌: 宽={boundsWidth:0.#}, 阈值={BoundsWidth}, 洞宽={footprint:0.#}");
                        ApplyEraserCursor();
                        ShowPalmEraserVisual(e.TouchDevice.Id, palmDown);
                    }
                    else
                    {
                        inkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;   // 手掌擦除 = 仅面积擦
                        _boardPalmNativeDevices.Add(e.TouchDevice.Id);
                        ConsoleLog.Write("画板手掌擦", $"原生落掌: 宽={boundsWidth:0.#}, 阈值={BoundsWidth}, 洞宽={footprint:0.#}");
                        ApplyEraserCursor();
                        ShowPalmEraserVisual(e.TouchDevice.Id, e.GetTouchPoint(inkCanvas).Position);
                    }
                }
            }
            else
            {
                isLastTouchEraser = false;
                inkCanvas.EraserShape = forcePointEraser
                    ? new RectangleStylusShape(EraserDiameter, InkCircleCursor.EraserBoardHeight(EraserDiameter))
                    : new EllipseStylusShape(5, 5);
                if (forceEraser) return;
                if (dec.Count >= 2) return;   // 双指手势：Preview 已切 None，不得恢复 Ink（否则第二指开始画墨）
                if (boardInkType != 3)        // 激光模式固定 None（叠加层自绘）
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            }
        }

        /// <summary>触点接触宽度（ICA MW_TouchEvents L281-289）：转发到共享 PalmEraseMetrics，避免与 PDF 侧两份漂移。</summary>
        public double GetTouchBoundWidth(TouchEventArgs e) => PalmEraseMetrics.GetTouchBoundWidth(e);

        /// <summary>手掌判定（宽度已按 GetTouchBoundWidth 计算）：橡皮菜单「手掌擦除」开关开 + 特殊屏允许擦 + 超阈值。</summary>
        private bool IsPalmTouchBoardWidth(double boundWidth)
            => Vm?.Settings.IsPalmEraseEnabled == true
               && PalmEraseMetrics.IsTouchEraseAllowed()   // 启用特殊屏幕且触摸倍数为 0 时禁用橡皮
               && boundWidth > BoundsWidth;

        private bool IsPalmTouchBoard(TouchEventArgs e) => IsPalmTouchBoardWidth(GetTouchBoundWidth(e));

        // 多触摸自绘模式下的手掌手动擦除（不切 EditingMode，避免打断书写指的自绘会话）：设备 → 上一擦除点
        private readonly Dictionary<int, Point> _boardPalmManualLastPoint = new Dictionary<int, Point>();
        private readonly HashSet<int> _boardPalmNativeDevices = new HashSet<int>();   // 原生手掌擦进行中的设备
        private bool _boardPalmErasing;   // 有手掌正在擦除（期间其它落指不得把模式切走）
        private readonly Dictionary<int, double> _boardPalmWidths = new Dictionary<int, double>();   // 手掌设备 → 洞宽（多手掌各自独立）

        /// <summary>沿 a→b 按擦除洞尺寸插值取点，交给 StrokeCollection.Erase 做面积擦（与 PDF ErasePalmSegment 同款）。
        /// 插值步长取洞宽的 1/3，保证快速拖动不留缝。</summary>
        private void EraseBoardPalmSegment(Point a, Point b, double size)
            => EraserStrokes.EraseAreaSegment(inkCanvas, a, b, size);

        /// <summary>结束某设备的手掌擦除（幂等）：手动/原生两路统一出口；全部手掌抬起后复位洞宽/光标。</summary>
        private void EndBoardPalmErase(int deviceId)
        {
            bool ended = false;
            if (_boardPalmManualLastPoint.Remove(deviceId))
                ended = true;
            if (_boardPalmNativeDevices.Remove(deviceId))
            {
                ended = true;
                // 原生手掌擦结束（非多触摸模式）：恢复书写/橡皮编辑模式，避免临时模式残留
                if (!isInMultiTouchMode && drawingShapeMode == 0)
                {
                    if (!forceEraser && inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint)
                        inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    else if (forceEraser && inkCanvas.EditingMode == InkCanvasEditingMode.None)
                        inkCanvas.EditingMode = Settings.Canvas.EraserModeSetting == 2
                            ? InkCanvasEditingMode.EraseByStroke
                            : Settings.Canvas.EraserModeSetting == 1
                                ? InkCanvasEditingMode.EraseByPoint
                                : InkCanvasEditingMode.None;
                }
            }
            _boardPalmWidths.Remove(deviceId);
            if (!ended)
                return;
            HidePalmEraserVisual(deviceId);
            if (_boardPalmManualLastPoint.Count == 0 && _boardPalmNativeDevices.Count == 0)
            {
                _boardPalmErasing = false;
                _boardPalmWidths.Clear();
                if (_palmEraseWidth > 0)
                {
                    _palmEraseWidth = 0;
                    ApplyEraserCursor();
                }
            }
        }

        //记录触摸设备ID
        private List<int> dec = new List<int>();
        //中心点
        System.Windows.Point centerPoint;
        InkCanvasEditingMode lastInkCanvasEditingMode = InkCanvasEditingMode.Ink;
        bool isSingleFingerDragMode = false;
        bool _eraseGestureBatchGuard;   // 双指手势防擦守卫：橡皮批处理只累积不提交，结束时统一回滚
        private const long StrokeKeepMinAgeMs = 100;   // 同 PDF 侧规则：最早点 ≥100ms 才保留
        private long _boardFirstTouchDownMs;           // 第一指落笔时刻（Environment.TickCount64，0=无）
        private bool _gestureDiscardPending;           // 本手势要丢弃被中断的那一截（等收笔时删）
        private bool _gestureKeepErase;                // 本次双指手势是否保留已擦内容（橡皮 ≥100ms）
        private bool _gestureInkFrozen;                // 双指手势停墨保留中：时间笔锋武装必须保持（否则 AbortStroke 清掉湿墨）
        private InkTraceCollector? _inkTrace;          // 在绘点采集（停墨保留重建用）

        /// <summary>双指手势成立时回滚橡皮批处理（CodeInput 门，不入撤销历史）：橡皮 + 双指缩放不留擦除痕迹。</summary>
        private void RevertEraseBatchForGesture()
        {
            if (ReplacedStroke == null && AddedStroke == null)
                return;
            ConsoleLog.Write("橡皮", $"双指手势回滚: 原笔画={ReplacedStroke?.Count ?? 0}, 片段={AddedStroke?.Count ?? 0}");
            var savedCommitType = _currentCommitType;
            _currentCommitType = CommitReason.CodeInput;
            try
            {
                // 逐笔成员校验后再动集合：横扫会把上一轮拆出的片段再次擦掉（已不在集合），
                // 直接 Remove(AddedStroke) 会对死片段抛 ArgumentException（PDF 侧 error.log 实测同款）
                if (AddedStroke is { Count: > 0 })
                {
                    var alive = new StrokeCollection();
                    foreach (var s in AddedStroke)
                        if (inkCanvas.Strokes.Contains(s)) alive.Add(s);
                    if (alive.Count > 0)
                        inkCanvas.Strokes.Remove(alive);
                }
                if (ReplacedStroke is { Count: > 0 })
                {
                    var missing = new StrokeCollection();
                    foreach (var s in ReplacedStroke)
                        if (!inkCanvas.Strokes.Contains(s)) missing.Add(s);
                    if (missing.Count > 0)
                        inkCanvas.Strokes.Add(missing);
                }
            }
            finally
            {
                _currentCommitType = savedCommitType;
                AddedStroke = null;
                ReplacedStroke = null;
            }
        }

        /// <summary>双指手势期间彻底禁止擦除（同 PDF 侧）：命中测试器在落笔时锁定形状，中途换 0.01 无效；
        /// 抬一指时 PreviewTouchUp 会把 EditingMode 恢复成擦除模式，剩下那根手指会重新擦 —— 只能逐次命中 Cancel。
        /// 守卫 _eraseGestureBatchGuard 从第二指落下一直保持到全部抬指，正好覆盖整个手势。</summary>
        private void inkCanvas_StrokeErasing(object sender, InkCanvasStrokeErasingEventArgs e)
        {
            if (_eraseGestureBatchGuard)
                e.Cancel = true;
        }

        /// <summary>刷新三条画板工具栏在 inkCanvas 坐标系下的遮挡矩形（UI 线程布局变化时调用）；
        /// 落点在此区域内不播湿墨/不落干墨（防点击工具栏按钮时画布落墨），按钮本身点击不受影响。</summary>
        private void UpdateBoardBarInputBlockRects()
        {
            var rects = new List<Rect>(3);
            foreach (var vb in new[] { ViewboxBlackboardLeftSide, ViewboxBlackboardCenterSide, ViewboxBlackboardRightSide })
            {
                if (vb.Visibility != Visibility.Visible || vb.ActualWidth < 1 || vb.ActualHeight < 1)
                    continue;
                try
                {
                    rects.Add(vb.TransformToVisual(inkCanvas)
                                .TransformBounds(new Rect(0, 0, vb.ActualWidth, vb.ActualHeight)));
                }
                catch { }   // 视觉未挂接/变换不可用：忽略该条
            }
            inkCanvas.Controller.SetInputBlockRects(rects.Count == 0 ? null : rects.ToArray());
        }

        /// <summary>笔/触摸提升 Stylus 到达画布时：落点在工具栏遮挡区内则拦截（不进入画布书写）。</summary>
        private void inkCanvas_PreviewStylusDown(object sender, StylusDownEventArgs e)
        {
            Point pos = e.GetPosition(inkCanvas);
            if (inkCanvas.Controller.IsPointBlocked(pos.X, pos.Y))
            {
                e.Handled = true;   // 落点在画板工具栏上：只禁止起笔
                return;
            }
            // 起笔后在画布上保持 Stylus 捕获：笔/触摸提升的输入经过墨迹栏/弹出面板区域时仍路由到画布，不断开墨迹收集
            try { inkCanvas.CaptureStylus(); } catch { }
        }

        private void inkCanvas_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            Point touchPos = e.GetTouchPoint(inkCanvas).Position;
            if (inkCanvas.Controller.IsPointBlocked(touchPos.X, touchPos.Y))
            {
                e.Handled = true;   // 落点在画板工具栏上：本事件已路由到画布，拦截不再进入书写/手势
                return;
            }
            // 触摸起笔后在画布上保持 Touch 捕获：手指经过墨迹栏/弹出面板区域时仍路由到画布，不断开墨迹收集
            try { inkCanvas.CaptureTouch(e.TouchDevice); } catch { }
            // 手掌不计入双指手势集合（对齐 PDF）：否则手掌落屏会误触发停墨/丢弃在写笔画或模式覆盖
            if (IsPalmTouchBoard(e))
            {
                if (boardInkType == 3)
                    inkCanvas.Controller.AbortStroke(e.TouchDevice.Id);   // 激光模式：手掌不落墨不擦除
                return;
            }
            dec.Add(e.TouchDevice.Id);
            if (dec.Count == 1)
                _boardFirstTouchDownMs = Environment.TickCount64;   // 第一指落笔时刻 = 在绘笔画最早点时刻
            //设备1个的时候，记录中心点
            if (dec.Count == 1)
            {
                TouchPoint touchPoint = e.GetTouchPoint(inkCanvas);
                centerPoint = touchPoint.Position;
            }
            //设备两个及两个以上，将画笔功能关闭
            if (dec.Count > 1 || isSingleFingerDragMode || !Settings.Gesture.IsEnableTwoFingerGesture)
            {
                if (isInMultiTouchMode || !Settings.Gesture.IsEnableTwoFingerGesture) return;
                if (boardInkType == 3)
                {
                    // 激光笔：双指手势直接丢弃在绘激光（无干墨可冻结/重建），已有激光层继续正常淡出
                    inkCanvas.Controller.AbortStroke();
                    return;
                }
                // 停墨保留规则（纯时间）：第一指已写够 100ms → 保留这一截（画板本就不删被中断笔画）；
                // 太新（手指刚落下就上第二指）→ 等收笔时把这一截丢弃，不留残墨
                if (dec.Count >= 2)
                {
                    _gestureDiscardPending = _boardFirstTouchDownMs != 0
                        && Environment.TickCount64 - _boardFirstTouchDownMs < StrokeKeepMinAgeMs;
                    if (_gestureDiscardPending)
                    {
                        ConsoleLog.Write("画板双指手势", $"中断笔画过短丢弃: 存在={Environment.TickCount64 - _boardFirstTouchDownMs}ms");
                        _gestureInkFrozen = false;
                        inkCanvas.Controller.AbortStrokeKeepPrimary();   // 太短：丢湿墨，主设备身份保留给仍在按的第一指
                    }
                    else
                    {
                        // 保留：停收点但保样本与湿墨；_gestureInkFrozen 必须在切 None 之前置位（武装刷新靠它保持）
                        _gestureInkFrozen = true;
                        inkCanvas.Controller.FreezeCollectAll();
                    }
                }
                if (inkCanvas.EditingMode != InkCanvasEditingMode.None && inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                {
                    lastInkCanvasEditingMode = inkCanvas.EditingMode;
                    inkCanvas.EditingMode = InkCanvasEditingMode.None;
                }
                // 保留：切 None 后湿墨已被 WPF 丢弃（原生命中管线）+ 抬笔不会提交，用采集点重建这一笔
                if (_gestureInkFrozen && inkCanvas.EditingMode == InkCanvasEditingMode.None
                    && _inkTrace is { } trace && trace.TryTake(out var kept))
                {
                    var stroke = new Stroke(new StylusPointCollection(kept))
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    inkCanvas.Strokes.Add(stroke);
                    inkCanvas_StrokeCollected(inkCanvas, new InkCanvasStrokeCollectedEventArgs(stroke));
                    inkCanvas.Controller.AbortStrokeKeepPrimary();   // 干墨已重建：清叠加层湿墨，主设备身份保留给仍在按的第一指
                    ConsoleLog.Write("画板双指手势", $"停墨保留重建: 点数={kept.Count}");
                }
                if (dec.Count >= 2 && forceEraser)
                {
                    EndSmartEraser();   // 双指手势成立：停止智能擦继续擦（已擦批处理由下方保留/回滚结算）
                    ResetEraserVisualState();
                    _eraseGestureBatchGuard = true;
                    // 橡皮：≥100ms 的擦除落账保留；<100ms 仍回滚（双指缩放不留痕）
                    long age = _boardFirstTouchDownMs == 0 ? -1 : Environment.TickCount64 - _boardFirstTouchDownMs;
                    _gestureKeepErase = age >= StrokeKeepMinAgeMs;
                    int replacedCount = ReplacedStroke?.Count ?? 0;
                    int addedCount = AddedStroke?.Count ?? 0;
                    if (_gestureKeepErase)
                        FlushEraseBatch();              // 已擦部分提交为一条擦除历史（保留）
                    else
                        RevertEraseBatchForGesture();   // 原行为：不留痕
                    ConsoleLog.Write("画板双指手势", $"橡皮: 保留={_gestureKeepErase}, 首指距今={age}ms, 原笔={replacedCount}, 片段={addedCount}");
                }
            }
        }

        private void inkCanvas_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            EndBoardPalmErase(e.TouchDevice.Id);   // 手掌擦除结束（主出口：Preview 隧道先于 TouchUp）
            //手势完成后切回之前的状态（多触摸模式固定 None 由 ApplyMultiTouchEditingMode 管理，不在此恢复）
            if (dec.Count > 1)
            {
                if (!isInMultiTouchMode && boardInkType != 3 && inkCanvas.EditingMode == InkCanvasEditingMode.None)
                {
                    inkCanvas.EditingMode = lastInkCanvasEditingMode;
                }
            }
            dec.Remove(e.TouchDevice.Id);
            inkCanvas.Opacity = 1;
            if (dec.Count == 0)
                _gestureInkFrozen = false;   // 手势结束：武装交回正常门控（下方恢复 EditingMode 会重新武装）
            if (dec.Count == 0 && _eraseGestureBatchGuard)
            {
                _eraseGestureBatchGuard = false;
                RevertEraseBatchForGesture();   // 保留擦除时累加器已被 Flush 清空 → 空操作；否则兜底回滚
                if (_gestureKeepErase)
                    ConsoleLog.Write("画板双指手势", "橡皮手势结束: 保留=True");
                _gestureKeepErase = false;
                inkCanvas.EraserShape = forcePointEraser
                    ? new RectangleStylusShape(EraserDiameter, InkCircleCursor.EraserBoardHeight(EraserDiameter))
                    : new EllipseStylusShape(5, 5);   // 恢复真实橡皮形状（同 Main_Grid_TouchDown 公式）
            }
            // 延迟清标记：被中断的那一笔在本 Preview 之后才由 InkCanvas 输入管线提交，
            // 立即清会让"丢弃"守卫漏删（同 PDF 侧 Background 手法）
            if (dec.Count == 0)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (dec.Count == 0)   // 期间已开始新一笔则不清，避免误杀
                    {
                        _gestureDiscardPending = false;
                        _boardFirstTouchDownMs = 0;
                    }
                }));
            }
        }
        private void inkCanvas_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
        {
            e.Mode = ManipulationModes.All;
        }

        private void inkCanvas_ManipulationInertiaStarting(object sender, ManipulationInertiaStartingEventArgs e)
        {

        }

        private void Main_Grid_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
        {
            if (e.Manipulators.Count() == 0)
            {
                if (forceEraser) return;
                if (boardInkType == 3) return;   // 激光模式保持 None（叠加层自绘）
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            }
        }

        private void Main_Grid_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            if (isInMultiTouchMode || !Settings.Gesture.IsEnableTwoFingerGesture) return;
            if ((dec.Count >= 2 && (Settings.PowerPointSettings.IsEnableTwoFingerGestureInPresentationMode || BtnPPTSlideShowEnd.Visibility != Visibility.Visible)) || isSingleFingerDragMode)
            {
                ManipulationDelta md = e.DeltaManipulation;
                Vector trans = md.Translation;  // 获得位移矢量
                double rotate = md.Rotation;    // 获得旋转角度
                Vector scale = md.Scale;        // 获得缩放倍数

                Matrix m = new Matrix();

                if (Settings.Gesture.IsEnableTwoFingerTranslate)
                    m.Translate(trans.X, trans.Y);  // 移动

                if (Settings.Gesture.IsEnableTwoFingerGestureTranslateOrRotation && e.Source is FrameworkElement fe)
                {
                    // 缩放/旋转中心 = 当前手势原点（两指质心，inkCanvas 坐标）：戳哪里缩哪里
                    Point center = e.ManipulationOrigin;
                    center = m.Transform(center);  // 转换为矩阵缩放和旋转的中心点

                    if (Settings.Gesture.IsEnableTwoFingerRotation)
                        m.RotateAt(rotate, center.X, center.Y);  // 旋转
                    if (Settings.Gesture.IsEnableTwoFingerZoom)
                        m.ScaleAt(scale.X, scale.Y, center.X, center.Y);  // 缩放
                }

                StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                if (strokes.Count != 0)
                {
                    foreach (Stroke stroke in strokes)
                    {
                        stroke.Transform(m, false);

                        foreach (Circle circle in circles)
                        {
                            if (stroke == circle.Stroke)
                            {
                                circle.R = GetDistance(circle.Stroke.StylusPoints[0].ToPoint(), circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].ToPoint()) / 2;
                                circle.Centroid = new Point((circle.Stroke.StylusPoints[0].X + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].X) / 2,
                                                            (circle.Stroke.StylusPoints[0].Y + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].Y) / 2);
                                break;
                            }
                        }

                        if (Settings.Gesture.IsEnableTwoFingerZoom)
                        {
                            try
                            {
                                stroke.DrawingAttributes.Width *= scale.X;
                                stroke.DrawingAttributes.Height *= scale.Y;
                            }
                            catch { }
                        }
                    }
                }
                else
                {
                    if (Settings.Gesture.IsEnableTwoFingerZoom)
                    {
                        foreach (Stroke stroke in inkCanvas.Strokes)
                        {
                            stroke.Transform(m, false);
                            try
                            {
                                stroke.DrawingAttributes.Width *= scale.X;
                                stroke.DrawingAttributes.Height *= scale.Y;
                            }
                            catch { }
                        };
                    }
                    else
                    {
                        foreach (Stroke stroke in inkCanvas.Strokes)
                        {
                            stroke.Transform(m, false);
                        };
                    }

                    foreach (Circle circle in circles)
                    {
                        circle.R = GetDistance(circle.Stroke.StylusPoints[0].ToPoint(), circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].ToPoint()) / 2;
                        circle.Centroid = new Point(
                            (circle.Stroke.StylusPoints[0].X + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].X) / 2,
                            (circle.Stroke.StylusPoints[0].Y + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].Y) / 2
                        );
                    }
                }
            }
        }
    }
}
