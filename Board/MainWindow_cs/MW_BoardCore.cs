#nullable disable warnings

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;
using iNKORE.UI.WPF.Modern.Controls;
using iNKORE.UI.WPF.Modern;

namespace InkCanvasForPDF.Board
{
    /// <summary>BoardView 共享字段与基础处理器（移植自 ICA MainWindow.xaml.cs / MW_FloatBarIcons.cs，
    /// 浮动栏 / PPT 引用按画板独立运行适配）。</summary>
    public partial class BoardView
    {
        #region 共享字段（ICA 定义位置）

        public static Settings Settings = new Settings();          // ICA MainWindow.xaml.cs:167
        public bool isLoaded = false;                              // ICA MainWindow.xaml.cs:169
        public int currentMode = 0;                                // ICA MW_FloatBarIcons.cs:1029
        public bool forceEraser = false;                           // ICA MW_FloatBarIcons.cs:971
        public bool isDisplayingOrHidingBlackboard = false;        // ICA MW_FloatBarIcons.cs:312
        public bool isStopInkReplay = true;                        // ICA MW_FloatBarIcons.cs
        /// <summary>接触面积阈值：手掌擦除关闭或笔尖模式关闭时用手指档，笔尖模式开启时用笔尖档
        /// （值来自共享 AppSettings：nibModeBoundsWidth=10 / fingerModeBoundsWidth=30，与 PDF 批注侧一致）。</summary>
        public int BoundsWidth
        {
            get
            {
                var s = Vm?.Settings;
                if (s == null || !s.IsPalmEraseEnabled) return s?.FingerModeBoundsWidth ?? 175;
                return s.IsNibModeEnabled ? s.NibModeBoundsWidth : s.FingerModeBoundsWidth;
            }
        }
        public bool isHidingSubPanelsWhenInking = false;           // ICA MW_Timer.cs:17
        private int _drawingShapeMode = 0;
        /// <summary>当前形状绘制模式（0=非形状）。setter 统一驱动图形面板选中态高亮
        /// （照抄 PDF 由 VM ShapeDrawMode PropertyChanged 驱动的做法，11 处置 0 点零改动自动复位）。
        /// 注意：字段初始化早于 InitializeComponent，setter 内有空引用守卫。</summary>
        public int drawingShapeMode
        {
            get => _drawingShapeMode;
            set
            {
                _drawingShapeMode = value;
                UpdateBoardShapeItemHighlight(value);
            }
        }
        public bool isLongPressSelected = false;                   // ICA MW_ShapeDrawing.cs:37
        private DrawingAttributes drawingAttributes;               // ICA MainWindow.xaml.cs:101
        /// <summary>多触摸模式固定 EditingMode=None 时的递归守卫（设置会触发 EditingModeChanged）。</summary>
        private bool _multiTouchModeGuard;

        /// <summary>画板工具条底色。必须用控件级查找：Light-Board.xaml 只合并进 BoardView 的
        /// UserControl.Resources，Application 级没有该字典，用 Application.Current.FindResource 必抛
        /// ResourceReferenceKeyNotFoundException（历史踩坑）。兜底白色与 Light-Board 定义视觉等价。</summary>
        private Brush BoardBarBackgroundBrush =>
            TryFindResource("BoardBarBackground") as Brush ?? Brushes.White;

        #endregion

        #region 初始化（ICA ctor / loadPenCanvas / Window_Loaded 的画板部分）

        private void InitBoardCore()
        {
            timeMachine.OnRedoStateChanged += TimeMachine_OnRedoStateChanged;
            timeMachine.OnUndoStateChanged += TimeMachine_OnUndoStateChanged;
            inkCanvas.Strokes.StrokesChanged += StrokesOnStrokesChanged;

            // 形状面板固定状态不持久化：默认不置顶（Pin 切换仅本次会话有效，glyph 由 XAML 默认 E77A）

            // 时间笔锋：生长叠加层挂 Main_Grid（插在 inkCanvas 之后 = 干墨之上、工具条之下），
            // 不放 inkCanvas.Children——"点击清屏"会 inkCanvas.Children.Clear()（MW_BoardCompat BtnClear_Click）
            Main_Grid.Children.Insert(Math.Max(0, Main_Grid.Children.IndexOf(inkCanvas) + 1), inkCanvas.Controller.Overlay);
            // 时间笔锋自绘笔画提交（多触摸模式：触摸设备由叠加层绘制、由控制器自建 Stroke 入集合）
            inkCanvas.Controller.StrokeReady += (stroke, deviceId) =>
            {
                inkCanvas.Strokes.Add(stroke);
                inkCanvas_StrokeCollected(inkCanvas, new InkCanvasStrokeCollectedEventArgs(stroke));
            };
            // 激光笔淡出消失时入撤销栈（同一批一起消失的多笔合并一条；撤销重新显示、重做移除）
            inkCanvas.Controller.LaserStrokesVanished += snapshots =>
                timeMachine.CommitLaserStrokesVanishedHistory(snapshots);
            // 会话结束（含中断/补收笔）：清掉同设备可能残留的 ICA 预览视觉（挂在 Children 上，不参与命中，
            // 抬笔丢失时会变成擦不到、选不中的僵尸笔）
            inkCanvas.Controller.SessionEnded += deviceId =>
            {
                if (VisualCanvasList.Remove(deviceId, out var staleCanvas))
                    inkCanvas.Children.Remove(staleCanvas);
                StrokeVisualList.Remove(deviceId);
            };
            // 在绘点采集：双指停墨保留时用它重建被 WPF 丢弃的湿墨
            _inkTrace = new InkTraceCollector(inkCanvas);
            RefreshTimePressureArmed();
            // 画板工具栏遮挡区随布局/缩放/显示隐藏变化刷新（防触摸点击工具栏按钮时画布落墨）
            LayoutUpdated += (_, _) => UpdateBoardBarInputBlockRects();
        }

        /// <summary>把「时间笔锋是否可用」（样式=时间笔锋 + 画笔档位 + 非荧光笔 + 书写模式）与压感开关/长满时间
        /// 同步给控制器。多触摸模式下触碰设备由叠加层按设备自绘（时间笔锋同样生效），数位笔仍走原生命中管线。</summary>
        public void RefreshTimePressureArmed()
        {
            var c = inkCanvas.Controller;
            c.DisplayScale = 1.0;   // 画板墨迹面无整层缩放变换
            c.PressureEnabled = _pressureEnabled;
            c.GrowMs = TimePenGrowMs;
            c.HighlighterPressureEnabled = _highlighterPressureEnabled;
            c.ShortInkLengthPx = ShortInkLengthPx;
            // 书写模式 = 画笔工具 + 非形状手绘；橡皮/选择/形状一律视为非书写，时间笔锋整体不介入
            bool penMode = !forceEraser && drawingShapeMode == 0;
            bool inkMode = penMode && (isInMultiTouchMode
                                       || inkCanvas.EditingMode == InkCanvasEditingMode.Ink
                                       || _gestureInkFrozen);   // 双指手势停墨保留中：武装保持，湿墨不许被 AbortStroke 清掉
            bool laserMode = penMode && boardInkType == 3;
            bool armed = Settings.Canvas.InkStyle == 3
                         && boardInkType != 2
                         && boardInkType != 3
                         && inkMode;
            c.SetCollectArmed(armed);
            // 屏蔽模式（0/1 笔锋 + 硬笔）：屏蔽默认湿墨、叠加层等宽自绘（与时间笔锋互斥，依 InkStyle 分流）
            bool shield = Settings.Canvas.InkStyle is 0 or 1
                          && !_pressureEnabled
                          && boardInkType != 2
                          && boardInkType != 3
                          && inkMode;
            c.SetShieldArmed(shield);
            // 激光笔：只画叠加层、不提交干墨、抬手整条淡出；切出激光自动中止并清除全部激光层
            c.SetLaserArmed(laserMode);
            // 多触摸模式：全部设备（手指/数位笔/鼠标）交叠加层绘制并在抬笔自提交——画笔模式固定 EditingMode=None，
            // 原生命中管线已关闭，不存在双份湿墨。必须带 penMode：橡皮/选择/形状下不能采集，否则边擦边写。
            // 激光笔：多触摸模式下全设备自绘（多指同时画激光）；非多触摸仅主设备（第二指走手势）。
            c.SelfDrawAllDevices = isInMultiTouchMode && penMode;
            // 等宽：默认（开关关）荧光笔忽略硬件压力，开关开时荧光笔同权吃压；关闭笔锋(2)+硬笔同样走 WPF 渲染层开关（不再抬笔归一）；激光笔恒定无压感
            inkCanvas.DefaultDrawingAttributes.IgnorePressure =
                boardInkType == 3
                || (boardInkType == 2 && !_highlighterPressureEnabled)
                || (Settings.Canvas.InkStyle == 2 && !_pressureEnabled);
            c.SyncWetAttributes();   // 同步湿墨渲染配置/DA 快照（渲染线程不读画布对象）
            ApplyMultiTouchEditingMode();   // 激光笔强制 EditingMode=None（叠加层唯一收墨管线）
        }

        private void loadPenCanvas()
        {
            try
            {
                drawingAttributes = inkCanvas.DefaultDrawingAttributes;
                drawingAttributes.Color = Colors.Red;

                drawingAttributes.Height = 2.5;
                drawingAttributes.Width = 2.5;

                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            }
            catch { }
        }

        private void inkCanvas_EditingModeChanged(object sender, RoutedEventArgs e)
        {
            // 停顿强制识别提交在绘笔画时会瞬时切模式：内部切换不触发本处理器的副作用
            if (_pauseCommitSwitchingMode || _multiTouchModeGuard) return;
            // 用户手动切到非选择工具（画笔/橡皮/图形）：取消“插入媒体临时选择”自动还原
            if (_mediaInsertTempSelect && inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                _mediaInsertTempSelect = false;
            // 多触摸画笔模式：固定 None，让时间笔锋叠加层成为唯一收墨管线。
            // 否则每根手指 TouchDown 切模式都会让 InkCanvas 释放笔捕获 → LostStylusCapture 误杀活会话，
            // 湿墨丢失后退回等宽 StrokeVisual 预览（"落笔即最终粗细"、"只有一根有笔锋"、偶发丢一根）。
            ApplyMultiTouchEditingMode();
            // 画笔光标跟随主设置（PenCursorEnabled 由 MainWindow 注入；原读黑板本地 ICA Settings.Canvas.IsShowCursor 导致设置页开关无效）
            ApplyPenCursor();
            ApplyEraserCursor();   // 面积擦显示黑板擦光标，切出擦除时交还内置
            // 不再在进入 Ink 时翻转 forcePointEraser（原 ICA 遗留）：该字段只由 Pivot/VM 驱动，
            // 否则"切墨迹擦→切回笔→再点橡皮"会变成面积擦，与 Pivot/UI 及 PDF 侧不一致
            RefreshTimePressureArmed();   // 编辑模式切换影响时间笔锋武装状态（仅 Ink 模式启用）
        }

        /// <summary>多触摸画笔模式固定 EditingMode=None：原生命中管线完全关闭，全部设备由时间笔锋叠加层
        /// 自绘并在抬笔自提交（单一收墨管线）。多触摸 + 橡皮同样压成 None，由多指手动橡皮引擎接管
        /// （WPF 原生命中管线一次只处理一个设备，无法多指同时擦）。选择/形状工具不在此列，保持内建行为。</summary>
        private void ApplyMultiTouchEditingMode()
        {
            if (drawingShapeMode != 0)
                return;
            if (!isInMultiTouchMode)
            {
                if (boardInkType != 3 || forceEraser)
                    return;   // 非多触摸：仅激光笔固定 None；非多触摸橡皮保持原生命中管线
                if (inkCanvas.EditingMode != InkCanvasEditingMode.Ink)
                    return;
                _multiTouchModeGuard = true;
                try { inkCanvas.EditingMode = InkCanvasEditingMode.None; }
                finally { _multiTouchModeGuard = false; }
                return;
            }
            bool needSuppress = forceEraser
                ? inkCanvas.EditingMode is InkCanvasEditingMode.EraseByPoint or InkCanvasEditingMode.EraseByStroke or InkCanvasEditingMode.Ink
                : inkCanvas.EditingMode == InkCanvasEditingMode.Ink;
            if (!needSuppress)
                return;
            _multiTouchModeGuard = true;
            try { inkCanvas.EditingMode = InkCanvasEditingMode.None; }
            finally { _multiTouchModeGuard = false; }
        }

        private void LoadSettings(bool isFirst)
        {
            // 并入主设置：画板节 = Data\Settings.json 的 board 字段（与主设置共享同一实例）
            try
            {
                var s = SettingsService.Load().Board;
                Settings = s ?? new Settings();
            }
            catch { }
        }

        public static void SaveSettingsToFile()
        {
            try { SettingsService.Save(SettingsService.Load()); }
            catch { }
        }

        #endregion

        #region 撤销/重做（ICA MW_FloatBarIcons.cs:887-907）

        private void BtnUndo_Click(object sender, RoutedEventArgs e)
        {
            if (!InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))   // 选中笔画或图片都先收起选区（防撤销后手柄/工具栏悬空）
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                inkCanvas.Select(new StrokeCollection());
            }
            var item = timeMachine.Undo();
            ApplyHistoryToCanvas(item);
        }

        private void BtnRedo_Click(object sender, RoutedEventArgs e)
        {
            if (!InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                inkCanvas.Select(new StrokeCollection());
            }
            var item = timeMachine.Redo();
            ApplyHistoryToCanvas(item);
        }

        #endregion

        #region 二级面板隐藏（ICA MW_FloatBarIcons.cs:146-239，仅保留画板元素）

        private void HideSubPanelsImmediately()
        {
            PopupFlyAnimator.FlyOut(BoardPenPalettePopup, BoardPenPalette);   // 滑出动画（150ms）后真正关闭
            PopupFlyAnimator.FlyOut(BoardEraserPalette, BoardEraserPaletteRoot);   // 橡皮菜单同理
        }

        private async void HideSubPanels(string mode = null, bool autoAlignCenter = false)
        {
            if (mode != null)
            {
                EndSmartEraser();   // 切工具：结束智能擦会话并恢复基础光标（触摸落笔触发的无参隐藏不结束会话）
                EndAllMultiEraser();   // 切工具：结束多触摸手动多指橡皮设备
                ResetEraserVisualState();
            }
            PopupFlyAnimator.FlyOut(BoardPenPalettePopup, BoardPenPalette);   // 对齐 PDF：弹层随 Popup 关闭（点色块/换工具即关，滑出动画幂等）
            PopupFlyAnimator.FlyOut(BoardEraserPalette, BoardEraserPaletteRoot);   // 橡皮菜单同为 Popup：切笔/书写即关
            PopupFlyAnimator.FlyOut(BoardGesturePopup, BoardTwoFingerGestureBorder);   // 手势面板同为 Popup：书写/切工具即关

            if (mode != null)
            {
                _boardToolMode = mode;
                ApplyBoardToolHighlight(mode);
            }

            await System.Threading.Tasks.Task.Delay(150);
            isHidingSubPanelsWhenInking = false;
        }

        /// <summary>最后一次工具高亮模式（供主题切换重刷反色；"clear"/"mouse" 表示无工具选中）。</summary>
        private string? _boardToolMode;

        /// <summary>画板工具按钮选中高亮：纯强调色实底 + 图标/文字反色（浅色主题白色、深色主题黑色）。
        /// 底色直接覆盖 Border.Background；反色经 Border.Resources 本地覆盖 BoardBarForeground，
        /// 命中其子树 DynamicResource（图标+文字），复位时移除即回主题前景。
        /// 由 HideSubPanels 与主题切换（ThemeChanged）共用，保证反色随主题即时刷新。</summary>
        private void ApplyBoardToolHighlight(string? mode)
        {
            if (mode == null) return;
            Brush normal = BoardBarBackgroundBrush;
            // 选中高亮：直接取 iNKORE 当前强调色（与 PDF 墨迹栏同源，随主题色设置生效）
            var accent = ThemeManager.Current.AccentColor
                         ?? (Color)ColorConverter.ConvertFromString("#005FB0");
            var checkedBrush = new SolidColorBrush(accent);
            // 图标/文字反色：浅色主题白色、深色主题黑色
            var invertedBrush = new SolidColorBrush(Services.ThemeService.IsDark ? Colors.Black : Colors.White);
            if (mode != "clear")
            {
                ResetBoardToolButton(BoardPen, normal);
                ResetBoardToolButton(BoardEraser, normal);
                ResetBoardToolButton(BoardSelect, normal);
                ResetBoardToolButton(BoardDrawShape, normal);
            }
            if (mode == "pen" || mode == "color")
                HighlightBoardToolButton(BoardPen, checkedBrush, invertedBrush);
            else if (mode == "eraser")   // 面积擦/墨迹擦共用同一橡皮按钮：两种模式都走此高亮
                HighlightBoardToolButton(BoardEraser, checkedBrush, invertedBrush);
            else if (mode == "select")
                HighlightBoardToolButton(BoardSelect, checkedBrush, invertedBrush);
            else if (mode == "shape")
                HighlightBoardToolButton(BoardDrawShape, checkedBrush, invertedBrush);
        }

        /// <summary>复位单个工具按钮：恢复栏体底色与主题前景（移除本地反色覆盖）。</summary>
        private static void ResetBoardToolButton(Border button, Brush normal)
        {
            button.Background = normal;
            button.Opacity = 1;
            button.Resources.Remove("BoardBarForeground");
        }

        /// <summary>高亮单个工具按钮：强调色实底 + 本地前景反色。</summary>
        private static void HighlightBoardToolButton(Border button, Brush background, Brush foreground)
        {
            button.Background = background;
            button.Opacity = 0.99;
            button.Resources["BoardBarForeground"] = foreground;
        }

        private void ResetToolIcons() => HideSubPanels("clear");

        #endregion

        #region 杂项（ICA MW_FloatBarIcons.cs:909-1027）

        private void Element_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!isLoaded) return;
            try
            {
                if (sender is Button button)
                {
                    ((UIElement)button.Content).Opacity = button.IsEnabled ? 1 : 0.5;
                }
                else if (sender is FontIcon fontIcon)
                {
                    fontIcon.Opacity = fontIcon.IsEnabled ? 1 : 0.5;
                }
            }
            catch { }
        }

        private void BtnFingerDragMode_Click(object sender, RoutedEventArgs e)
        {
            if (isSingleFingerDragMode)
            {
                isSingleFingerDragMode = false;
            }
            else
            {
                isSingleFingerDragMode = true;
            }
        }

        private void CancelSingleFingerDragMode()
        {
            GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;

            if (isSingleFingerDragMode)
            {
                BtnFingerDragMode_Click(null, null);
            }
            isLongPressSelected = false;
        }

        // 浮动栏专用（ICA CheckEnableTwoFingerGestureBtnVisibility）：画板常显，空实现
        private void CheckEnableTwoFingerGestureBtnVisibility(bool isVisible) { }

        /// <summary>手势提示变暗（ICA MW_FloatBarIcons.cs:40-59）：多指书写开启时整组半透明；
        /// 关闭时面板恢复，手势开关按钮按设置开关决定 1 / 0.5。操作画板本地元素（Board 前缀）。</summary>
        private void CheckEnableTwoFingerGestureBtnColorPrompt()
        {
            if (ToggleSwitchEnableMultiTouchMode.IsOn)
            {
                BoardTwoFingerGestureSimpleStackPanel.Opacity = 0.5;
                BoardEnableTwoFingerGestureBtn.Opacity = 0.5;
            }
            else
            {
                BoardTwoFingerGestureSimpleStackPanel.Opacity = 1;
                BoardEnableTwoFingerGestureBtn.Opacity = Settings.Gesture.IsEnableTwoFingerGesture ? 1 : 0.5;
            }
        }

        // ═══ 墨迹画布鼠标/触摸收尾（ICA MW_ShapeDrawing.cs L1470-1633 移植：形状逻辑已并入
        //     MW_ShapeDrawing.cs，此处 MouseUp 尾部承担 4 项必需职责，尤
        //     其"面积擦提交并复位"——缺失会导致第二次面积擦抛 ArgumentException（曾经的生产崩溃）。 ═══

        // ICA MW_ShapeDrawing.cs:1470-1477
        private void inkCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            isMouseDown = true;
            if (NeedUpdateIniP())
            {
                iniP = e.GetPosition(inkCanvas);
            }
            // 起笔后在画布上保持鼠标捕获：笔画经过墨迹栏/弹出面板区域时输入仍路由到本画布，不断开墨迹收集
            // （落点在墨迹栏上时事件到不了画布，天然保持"禁止在墨迹栏起笔"）。
            if (e.ChangedButton == MouseButton.Left && e.StylusDevice == null
                && drawingShapeMode == 0 && !_eraseGestureBatchGuard)
            {
                inkCanvas.CaptureMouse();
                try { inkCanvas.CaptureStylus(); } catch { }
            }
        }

        // ICA MW_ShapeDrawing.cs:1479-1485
        private void inkCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (isMouseDown)
            {
                MouseTouchMove(e.GetPosition(inkCanvas));
            }
        }

        private bool _boardShapeFinishPending;   // 触摸抬手的形状收尾已排队（见 PDF 同款修复：避免在触摸事件内同步泵弹窗）

        /// <summary>把形状收尾延后到输入路由结束之后（Background 低于 Input）：触摸事件内同步
        /// 泵 iuwm ContentDialog 会把触摸提升/捕获释放堵在当前栈 → 弹窗按钮长期点不动。</summary>
        private void ScheduleBoardShapeFinish(object sender)
        {
            if (_boardShapeFinishPending) return;
            _boardShapeFinishPending = true;
            isShapeFinishing = true;   // 延迟窗口内屏蔽预览帧（ShapeDrawing_MouseUp 的 finally 会复位）
            isMouseDown = false;       // 立即停掉形状预览
            inkCanvas.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() =>
                {
                    if (!_boardShapeFinishPending) return;
                    _boardShapeFinishPending = false;
                    inkCanvas_MouseUp(sender, null);
                }));
        }

        /// <summary>提交并复位擦除批处理（累加器非空时提交为一条撤销历史）。触摸抬笔与双指手势保留擦除共用。</summary>
        private void FlushEraseBatch()
        {
            if (ReplacedStroke == null && AddedStroke == null)
                return;
            timeMachine.CommitStrokeEraseHistory(ReplacedStroke, AddedStroke);
            AddedStroke = null;
            ReplacedStroke = null;
        }

        private void inkCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_boardShapeFinishPending) return;   // 触摸路径已排队，交给 Background 回调完成
            // 形状绘制抬笔定型（ICA MW_ShapeDrawing.cs:1487-1633 形状部分；isMouseDown 复位在此完成）
            ShapeDrawing_MouseUp();

            // 面积擦提交并复位（ICA L1590-1595）：累加器必须在此清空，否则下次擦除撞“重复的笔画”
            // 多指橡皮中途抬一指：还有其他设备在擦则不落账（由最后抬起的 EndMultiEraserDevice 统一 Flush）
            if (!_eraseGestureBatchGuard && _multiEraserDevices.Count == 0)
                FlushEraseBatch();

            // 选择/移动笔迹提交（ICA L1615-1623）
            if (StrokeManipulationHistory?.Count > 0)
            {
                timeMachine.CommitStrokeManipulationHistory(StrokeManipulationHistory);
                foreach (var item in StrokeManipulationHistory)
                {
                    StrokeInitialHistory[item.Key] = item.Value.Item2;
                }
                StrokeManipulationHistory = null;
            }

            // 改色/改粗细提交（ICA L1624-1632）
            if (DrawingAttributesHistory.Count > 0)
            {
                timeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
                DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
                foreach (var item in DrawingAttributesHistoryFlag)
                {
                    item.Value.Clear();
                }
            }
        }

        // ICA L1286-1293：触摸抬手 → 走鼠标抬手收尾（触摸擦除的提交入口）；全部手指抬起后复位形状等待标志
        private void Main_Grid_TouchUp(object sender, TouchEventArgs e)
        {
            EndBoardPalmErase(e.TouchDevice.Id);   // 手掌擦除结束兜底（幂等；主出口在 PreviewTouchUp）
            if (drawingShapeMode != 0)
                ScheduleBoardShapeFinish(sender);   // 形状收尾可能弹窗：延后到触摸路由结束之后
            else
                inkCanvas_MouseUp(sender, null);    // 擦除批处理必须同步提交，不能延迟
            if (dec.Count == 0)
            {
                isWaitUntilNextTouchDown = false;
                // 手掌抬起：洞宽归零，光标按当前模式恢复（洞尺寸在下一次落笔时重设）
                if (_palmEraseWidth > 0)
                {
                    _palmEraseWidth = 0;
                    _boardPalmVisualPoints.Clear();
                    if (_eraserPointerKind == BoardEraserPointerKind.Touch)
                    {
                        _eraserPointerKind = BoardEraserPointerKind.None;
                        _eraserVisual?.Hide();
                    }
                    ApplyEraserCursor();
                }
                // 多触摸画笔模式：手掌擦除等临时切到擦除模式后回到单一收墨管线（None），
                // 否则下一根手指会一边被叠加层画墨、一边触发内建擦除（边写边擦）。
                if (isInMultiTouchMode && !forceEraser && drawingShapeMode == 0
                    && inkCanvas.EditingMode != InkCanvasEditingMode.None
                    && inkCanvas.EditingMode != InkCanvasEditingMode.Ink
                    && inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                {
                    _multiTouchModeGuard = true;
                    try { inkCanvas.EditingMode = InkCanvasEditingMode.None; }
                    finally { _multiTouchModeGuard = false; }
                    // 守卫吞掉了 EditingModeChanged 的副作用，这里补跑一次光标/武装刷新
                    inkCanvas_EditingModeChanged(inkCanvas, null);
                }
                // 抬笔事件丢失兜底：所有触点已抬起，仍有未收笔会话则按最后一点补收笔（防僵尸笔/丢笔）
                inkCanvas.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        // 期间已开始下一笔（触点重新按下）就不补收笔，避免误杀新会话
                        if (dec.Count == 0)
                            inkCanvas.Controller.FinalizeOrphanSessions();
                    }));
            }
        }

        // ICA MW_ShapeDrawing.cs:471-500（触摸移动：形状分支 + 临时笔画预览）
        private void inkCanvas_TouchMove(object sender, TouchEventArgs e)
        {
            // 多触摸自绘模式手掌手动擦除：逐段擦除后直接返回（不参与形状预览/书写移动）
            if (_boardPalmManualLastPoint.TryGetValue(e.TouchDevice.Id, out Point palmLast))
            {
                Point cur = e.GetTouchPoint(inkCanvas).Position;
                double palmWidth = _boardPalmWidths.TryGetValue(e.TouchDevice.Id, out var pw) ? pw : _palmEraseWidth;
                EraseBoardPalmSegment(palmLast, cur, palmWidth);
                _boardPalmManualLastPoint[e.TouchDevice.Id] = cur;
                return;
            }
            if (isSingleFingerDragMode) return;
            if (drawingShapeMode != 0)
            {
                if (isLastTouchEraser)
                {
                    return;
                }
                if (isWaitUntilNextTouchDown) return;
                if (dec.Count > 1)
                {
                    isWaitUntilNextTouchDown = true;
                    try
                    {
                        inkCanvas.Strokes.Remove(lastTempStroke);
                        inkCanvas.Strokes.Remove(lastTempStrokeCollection);
                    }
                    catch { }
                    return;
                }
                if (inkCanvas.EditingMode != InkCanvasEditingMode.None)
                {
                    inkCanvas.EditingMode = InkCanvasEditingMode.None;
                }
            }
            MouseTouchMove(e.GetTouchPoint(inkCanvas).Position);
        }

        // ═══ 画板图标按钮杂项（ICA MW_FloatBarIcons.cs / MW_Settings.cs 移植）═══

        // ICA SymbolIconDelete_MouseUp:273-291（PPT 截图分支裁剪）；返回是否实际移除了笔画（供清空滑块决定切换模式/关菜单）
        private bool SymbolIconDelete_MouseUp(object sender, RoutedEventArgs e)
        {
            // 选中图片（可能同时选中笔画）：删除图片并把选中的笔画一并删掉；
            // 必须先于「无选中笔画但画布有笔画 → 清空全部」分支，否则会误清空整页笔画。
            var selectedImages = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
            if (selectedImages.Count > 0)
            {
                StrokeCollection selectedStrokes = inkCanvas.GetSelectedStrokes();
                foreach (var image in selectedImages)
                    inkCanvas.Children.Remove(image);
                if (selectedStrokes.Count > 0)
                {
                    var prevCommitType = _currentCommitType;
                    _currentCommitType = CommitReason.CodeInput;   // 抑制 Strokes.Remove 自动 Clear 提交，与图片合并为一条删除历史
                    try { inkCanvas.Strokes.Remove(selectedStrokes); }
                    finally { _currentCommitType = prevCommitType; }
                }
                timeMachine.CommitSelectionDeleteHistory(selectedStrokes, selectedImages);
                inkCanvas.Select(new StrokeCollection());
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                MarkBoardImagesDirty();
                return true;
            }
            if (inkCanvas.GetSelectedStrokes().Count > 0)
            {
                inkCanvas.Strokes.Remove(inkCanvas.GetSelectedStrokes());
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                return true;
            }
            else if (inkCanvas.Strokes.Count > 0)
            {
                if (Settings.Automation.IsAutoSaveStrokesAtClear && inkCanvas.Strokes.Count > Settings.Automation.MinimumAutomationStrokeNumber)
                {
                    SaveScreenshot(true);
                }
                BtnClear_Click(null, null);
                return true;
            }
            return false;
        }

        // ICA MW_Settings.cs ComboBoxTheme_SelectionChanged：画板主题下拉（亮暗色板切换）
        private void ComboBoxTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded) return;
            try
            {
                if (sender is ComboBox combo)
                {
                    Settings.Canvas.UsingWhiteboard = combo.SelectedIndex == 1;
                }
                CheckColorTheme(true);
            }
            catch { }
        }
        // NeedUpdateIniP 已随形状绘制移植移入 MW_ShapeDrawing.cs（ICA MW_ShapeDrawing.cs:1635-1642）

        #endregion

        #region 鼠标滚轮（平移/缩放，无视双指手势开关——鼠标操作无条件生效）

        /// <summary>滚轮：上下平移；Shift+滚轮：左右平移；Ctrl+滚轮：以指针为锚点缩放。
        /// 复用双指手势的笔画矩阵变换语义（直接 Transform 笔画 + 圆圈 + 笔迹粗细同步）。</summary>
        private void inkCanvas_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;
            var mods = Keyboard.Modifiers;
            var m = new Matrix();
            double scaleX = 1, scaleY = 1;
            if (mods == ModifierKeys.Control)
            {
                double factor = Math.Pow(1.1, e.Delta / 120.0);   // 与 PDF 缩放同档
                Point center = e.GetPosition(inkCanvas);           // 指针锚点
                m.ScaleAt(factor, factor, center.X, center.Y);
                scaleX = scaleY = factor;
            }
            else if (mods == ModifierKeys.Shift)
            {
                m.Translate(e.Delta, 0);   // 与横向滚动条语义一致（向下滑 = 向右看）
            }
            else
            {
                m.Translate(0, e.Delta);   // 与纵向滚动条语义一致（向上滚 = 内容下移）
            }
            ApplyMouseMatrixToStrokes(m, scaleX, scaleY);
        }

        /// <summary>把滚轮矩阵应用到笔画（照抄 Main_Grid_ManipulationDelta 的变换体）：
        /// 有选中笔画只变换选中，否则变换全部；缩放时同步 DrawingAttributes 宽高；圆圈 R/质心随变换刷新。</summary>
        private void ApplyMouseMatrixToStrokes(Matrix m, double scaleX, double scaleY)
        {
            StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
            bool zooming = scaleX != 1 || scaleY != 1;
            if (strokes.Count == 0)
                strokes = inkCanvas.Strokes;

            foreach (Stroke stroke in strokes)
            {
                stroke.Transform(m, false);
                if (zooming)
                {
                    try
                    {
                        stroke.DrawingAttributes.Width *= scaleX;
                        stroke.DrawingAttributes.Height *= scaleY;
                    }
                    catch { }
                }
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

        #endregion
    }
}
